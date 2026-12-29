importScripts("fill-runner.js");

const MENU_ID = "odradek-fill";
const BADGE_MS = 6000;
const busyTabs = new Set();

chrome.runtime.onInstalled.addListener(() => {
  chrome.sidePanel.setPanelBehavior({ openPanelOnActionClick: true });
  chrome.contextMenus.removeAll(() => chrome.contextMenus.create({
    id: MENU_ID,
    title: "Fill application with Odradek",
    contexts: ["page", "editable", "frame"],
    documentUrlPatterns: ["http://*/*", "https://*/*"],
  }));
});

chrome.runtime.onStartup.addListener(() => {
  chrome.sidePanel.setPanelBehavior({ openPanelOnActionClick: true });
});

function showToast(tabId, text, tone = "ok") {
  return chrome.scripting.executeScript({
    target: { tabId, frameIds: [0] },
    func: (message, kind) => globalThis.__odradekToast?.(message, kind),
    args: [text, tone],
  });
}

// For pages where nothing can be injected (chrome://, the Web Store): explain on the toolbar icon instead.
async function showBadge(tabId, message) {
  await chrome.action.setBadgeBackgroundColor({ tabId, color: "#e5484d" });
  await chrome.action.setBadgeText({ tabId, text: "!" });
  await chrome.action.setTitle({ tabId, title: `Odradek: ${message}` });
  setTimeout(() => {
    chrome.action.setBadgeText({ tabId, text: "" }).catch(() => {});
    chrome.action.setTitle({ tabId, title: "" }).catch(() => {});
  }, BADGE_MS);
}

async function runFromBackground(tab) {
  if (!tab?.id || busyTabs.has(tab.id)) return;
  busyTabs.add(tab.id);
  try {
    const { filled, skipped, frameNote, resumeNote } = await OdradekFill.fillTab(tab.id, {
      ready: async (backendUrl) => {
        await showToast(tab.id, "Fields filled. Waiting for the panel to attach the resume…");
        await OdradekFill.waitForPanel(backendUrl);
      },
    });
    const summary = filled.length || skipped.length || resumeNote
      ? `${filled.length} field(s) filled; ${skipped.length} left unchanged.${frameNote}${resumeNote} Review the page and submit it yourself.`
      : "No matching fields were found on this page.";
    await showToast(tab.id, summary);
  } catch (error) {
    const message = error?.message || "could not fill this page";
    await showToast(tab.id, `Could not fill this page: ${message}`, "error").catch(() => showBadge(tab.id, message).catch(() => {}));
  } finally {
    busyTabs.delete(tab.id);
  }
}

chrome.commands.onCommand.addListener(async (command, tab) => {
  if (command !== "fill-page") return;
  const target = tab || (await chrome.tabs.query({ active: true, lastFocusedWindow: true }))[0];
  await runFromBackground(target);
});

chrome.contextMenus.onClicked.addListener((info, tab) => {
  if (info.menuItemId === MENU_ID) runFromBackground(tab);
});

// ---- Odradek auto-apply: logins and profile for the background applications in the desktop app ---------------------
// The app asks for the cookies of one site at a time (only when an application hits its login page). Only the domains it
// asked for are read and sent, to the paired desktop app only; nothing else leaves the browser.
const APPLY_ALARM = "odradek-auto-apply";
const DEFAULT_APP_URL = "http://127.0.0.1:8765";
const PROFILE_KEYS = ["profile", "educations", "fields", "whitelist", "phoneFormats"];
let cookiePushTimer = null;

// Kept in session storage: the service worker sleeps between alarms and wakes up empty.
async function requestedDomains() {
  const { autoApplyDomains = [] } = await chrome.storage.session.get("autoApplyDomains");
  return autoApplyDomains;
}

async function appConnection() {
  const { backendUrl = DEFAULT_APP_URL, backendToken = "" } = await chrome.storage.local.get(["backendUrl", "backendToken"]);
  return backendToken ? { base: String(backendUrl || DEFAULT_APP_URL).replace(/\/+$/, ""), token: backendToken } : null;
}

async function appFetch(path, options = {}) {
  const connection = await appConnection();
  if (!connection) return null;
  const response = await fetch(`${connection.base}${path}`, {
    ...options,
    cache: "no-store",
    credentials: "omit",
    headers: { Authorization: `Bearer ${connection.token}`, ...(options.body ? { "Content-Type": "application/json" } : {}) },
  });
  return response.ok ? response.json() : null;
}

async function sendCookies(domain) {
  const cookies = await chrome.cookies.getAll({ domain });
  await appFetch("/api/auto-apply/cookies", {
    method: "POST",
    body: JSON.stringify({
      domain,
      cookies: cookies.map(({ name, value, domain: host, path, expirationDate, secure, httpOnly, sameSite }) => ({ name, value, domain: host, path, expirationDate, secure, httpOnly, sameSite })),
    }),
  });
}

async function pollCookieRequests() {
  try {
    const answer = await appFetch("/api/auto-apply/cookie-requests");
    const domains = Array.isArray(answer?.domains) ? answer.domains.filter((d) => typeof d === "string" && d.includes(".")) : [];
    await chrome.storage.session.set({ autoApplyDomains: domains });
    for (const domain of domains) await sendCookies(domain);
  } catch (_) {
    // The app is closed or not paired: try again on the next alarm.
  }
}

// A login in this browser on a requested site: send the new session right away, so the application resumes by itself.
chrome.cookies.onChanged.addListener(async ({ cookie, removed }) => {
  if (removed) return;
  const domains = await requestedDomains();
  if (!domains.length) return;
  const host = String(cookie.domain || "").replace(/^\./, "").toLowerCase();
  const domain = domains.find((d) => host === d || host.endsWith(`.${d}`));
  if (!domain) return;
  clearTimeout(cookiePushTimer);
  cookiePushTimer = setTimeout(() => sendCookies(domain).catch(() => {}), 3000);
});

async function syncProfile() {
  try {
    const stored = await chrome.storage.local.get(PROFILE_KEYS);
    if (!stored.profile) return;
    await appFetch("/api/autofill-profile", {
      method: "POST",
      body: JSON.stringify({
        profile: stored.profile,
        educations: OdradekFill.sortEducations(stored.educations || []),
        fields: OdradekFill.fieldDefinitionsFrom(stored.fields || []),
        whitelist: stored.whitelist || [],
        phoneFormats: stored.phoneFormats || {},
      }),
    });
  } catch (_) {
    // Synced again on the next change or browser start.
  }
}

chrome.storage.onChanged.addListener((changes, area) => {
  if (area !== "local") return;
  if (PROFILE_KEYS.some((key) => changes[key]) || changes.backendToken) syncProfile();
});

function scheduleAutoApply() {
  chrome.alarms.create(APPLY_ALARM, { periodInMinutes: 0.5 });
  pollCookieRequests();
  syncProfile();
}

chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name === APPLY_ALARM) pollCookieRequests();
});
chrome.runtime.onInstalled.addListener(scheduleAutoApply);
chrome.runtime.onStartup.addListener(scheduleAutoApply);
// The alarm can be gone without either event above (extension turned off and on, browser data cleared): without it the app
// asks for a session and nobody answers. Checked every time the worker wakes up.
chrome.alarms.get(APPLY_ALARM).then((alarm) => { if (!alarm) scheduleAutoApply(); });
