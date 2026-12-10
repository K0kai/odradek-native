// Odradek: numbers the clickable parts of a verification widget (inside its own frame) so a vision model can say what to click.
// mark() draws yellow numbered badges and returns the marks; unmark() removes the badges (the data-odr-mark ids stay for clicking).
(() => {
  if (window.__odrChallenge) return;
  const clean = (text) => String(text || "").replace(/\s+/g, " ").trim();
  const visible = (el) => {
    if (!el || !el.getClientRects().length) return false;
    const style = getComputedStyle(el);
    const box = el.getBoundingClientRect();
    return style.visibility !== "hidden" && style.display !== "none" && box.width >= 8 && box.height >= 8;
  };
  const roots = () => {
    const list = [document];
    for (let i = 0; i < list.length; i++) for (const el of list[i].querySelectorAll("*")) if (el.shadowRoot) list.push(el.shadowRoot);
    return list;
  };
  const SELECTOR = [
    "button", "input:not([type='hidden'])", "[role='button']", "[role='checkbox']", "[role='radio']", "[role='link']", "a[href]",
    "td[tabindex]", ".rc-imageselect-tile", ".task-image", ".task", ".challenge-answer", "[tabindex='0']", "canvas", "img[onclick]",
  ].join(",");
  let badges = [];

  function mark() {
    unmark();
    const seen = new Set();
    const marks = [];
    let n = 0;
    for (const root of roots()) {
      for (const el of root.querySelectorAll(SELECTOR)) {
        if (seen.has(el) || !visible(el)) continue;
        // A tile and the image inside it are one target: keep the outermost.
        if ([...seen].some((other) => other.contains(el))) continue;
        seen.add(el);
        const id = String(++n);
        el.setAttribute("data-odr-mark", id);
        const box = el.getBoundingClientRect();
        const kind = el.matches("input[type='text'], input:not([type]), textarea") ? "input"
          : el.matches("input[type='checkbox'], [role='checkbox']") ? "checkbox" : el.matches("canvas") ? "canvas" : "button";
        const label = clean(el.getAttribute("aria-label") || el.getAttribute("title") || el.value || el.innerText).slice(0, 80);
        marks.push({ id, kind, label, x: Math.round(box.left), y: Math.round(box.top), w: Math.round(box.width), h: Math.round(box.height) });
        const badge = document.createElement("div");
        badge.textContent = id;
        Object.assign(badge.style, {
          position: "fixed", left: `${Math.max(0, box.left)}px`, top: `${Math.max(0, box.top)}px`, zIndex: "2147483647",
          background: "#ffd400", color: "#000", font: "bold 13px/16px sans-serif", padding: "0 4px", border: "1px solid #000",
          borderRadius: "3px", pointerEvents: "none",
        });
        document.documentElement.appendChild(badge);
        badges.push(badge);
        if (n >= 40) break;
      }
    }
    const instruction = clean(document.body?.innerText).slice(0, 600);
    return { marks, instruction, width: window.innerWidth, height: window.innerHeight };
  }

  function unmark() {
    for (const badge of badges) badge.remove();
    badges = [];
  }

  window.__odrChallenge = { mark, unmark };
})();
