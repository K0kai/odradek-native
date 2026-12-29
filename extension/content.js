if (!globalThis.__JOB_AUTOFILL_CONTENT_READY__) {
globalThis.__JOB_AUTOFILL_CONTENT_READY__ = true;

// Order matters: the first matching rule wins, so put specific rules first.
const RULES = [
  // Calling code field (DDI). Must come before "phone" (its label usually says "phone country code") and "country".
  { key: "phoneCountryCode", re: /(country|calling|dial)[\s_-]*code|c[oó]digo[\s_-]*(do[\s_-]*)?pa[ií]s|\bddi\b|\bprefixo\b/i },
  // Birthday and education, before "city", "state" and "country". allowsKey() rejects the look-alikes.
  { key: "birthDate", re: /birth[\s_-]*(date|day|month|year)|date[\s_-]*of[\s_-]*birth|\bd\.?o\.?b\b|\bbday|nascimento|anivers[aá]rio/i },
  { key: "educationStatus", re: /(course|education|degree|enrollment)[\s_-]*status|status[\s_-]*do[\s_-]*curso|situa[cç][aã]o[\s_-]*(do[\s_-]*curso|acad[eê]mica)/i },
  { key: "educationSemester", re: /semest(er|re)/i },
  { key: "educationStart", re: /start[\s_-]*(date|month|year)|(data|ano|m[eê]s)[\s_-]*de[\s_-]*in[ií]cio/i },
  { key: "educationEnd", re: /end[\s_-]*(date|month|year)|graduation[\s_-]*(date|month|year)|(data|ano|m[eê]s)[\s_-]*de[\s_-]*(conclus[aã]o|formatura)|previs[aã]o[\s_-]*de[\s_-]*(conclus[aã]o|formatura)/i },
  { key: "educationDegree", re: /escolaridade|\bdegree\b|education[\s_-]*level|level[\s_-]*of[\s_-]*education/i },
  { key: "educationCourse", re: /field[\s_-]*of[\s_-]*study|area[\s_-]*of[\s_-]*study|nome[\s_-]*do[\s_-]*curso|\bcurso\b|[aá]rea[\s_-]*de[\s_-]*forma[cç][aã]o/i },
  { key: "educationInstitution", re: /universi(ty|dade)|faculdade|institui[cç][aã]o[\s_-]*de[\s_-]*ensino|\bschool\b|\bcollege\b/i },
  { key: "email",     re: /e-?mail/i },
  { key: "linkedin",  re: /linkedin/i },
  { key: "github",    re: /github/i },
  { key: "website",   re: /website|portfolio|personal.?site|homepage/i },
  { key: "phone",     re: /phone|mobile|\btel\b|celular|telefone/i },
  { key: "firstName", re: /first.?name|given.?name|fname|primeiro.?nome|^nome$/i },
  { key: "lastName",  re: /last.?name|family.?name|surname|lname|sobrenome/i },
  { key: "fullName",  re: /full.?name|your.?name|nome.?completo|^name$/i },
  // In Portuguese, require no letter before the word: "velocidade", "prestado", "principais" and "concepção" are not address fields.
  { key: "city",      re: /\bcity\b|(?<![a-zà-ÿ])cidade|address-level2/i },
  { key: "streetAddress", re: /street.?address|address.?line|logradouro|endereço|endereco/i },
  { key: "state",     re: /\bstate\b|province|(?<![a-zà-ÿ])estado|address-level1/i },
  { key: "country",   re: /country|(?<![a-zà-ÿ])pa[ií]s/i },
  { key: "zip",       re: /zip|postal|(?<![a-zà-ÿ])cep/i },
  { key: "currentCompany", re: /current.?company|current.?employer|empresa.?atual/i },
  { key: "cpf",       re: /\bcpf\b|tax.?id|national.?id/i },
  { key: "salaryExpectation", re: /salary|compensation|pretensão|pretensao|remuneração|remuneracao/i },
  { key: "contractType", re: /contract.?type|employment.?type|tipo.?de.?contrata/i },
];

const SKIP_TYPES = ["hidden", "password", "file", "checkbox", "radio", "submit", "button", "image"];
const NEVER_AUTOFILL_RE = /\b(consent|privacy|terms|agree|authorization|autoriz[oa]|concordo|privacidade|termos)\b/i;

// Optional host adapters handle unusual widgets; generic form detection remains the default.
const SITE_ADAPTERS = new Map();

function registerSiteAdapter(hostname, adapter) {
  SITE_ADAPTERS.set(String(hostname).toLowerCase(), adapter);
}

function adapterForPage() {
  const host = location.hostname.toLowerCase();
  return [...SITE_ADAPTERS.entries()]
    .sort(([a], [b]) => b.length - a.length)
    .find(([domain]) => host === domain || host.endsWith(`.${domain}`))?.[1] || null;
}

let rootCache = null;
function allRoots() {
  if (rootCache) return rootCache;
  const roots = [document];
  for (let index = 0; index < roots.length; index++) {
    for (const el of roots[index].querySelectorAll("*")) {
      if (el.shadowRoot) roots.push(el.shadowRoot);
    }
  }
  rootCache = roots;
  return rootCache;
}

function allElements(selector) {
  return allRoots().flatMap((root) => [...root.querySelectorAll(selector)]);
}

function byId(id) {
  for (const root of allRoots()) {
    const found = root.getElementById?.(id) || root.querySelector?.(`#${CSS.escape(id)}`);
    if (found) return found;
  }
  return null;
}

// A button inside the legend ("Apply with LinkedIn" next to "Personal Details") says nothing about the fields below it.
function legendText(legend) {
  let text = legend?.innerText || "";
  for (const control of legend?.querySelectorAll("button, a, [role='button']") || []) text = text.replace(control.innerText, " ");
  return text;
}

// Collect every text hint we can find about a field, including common component wrappers.
function hints(el) {
  const parts = [el.name, el.id, el.placeholder, el.getAttribute("aria-label"),
    el.getAttribute("aria-description"), el.getAttribute("data-field"),
    el.getAttribute("data-testid"), el.getAttribute("data-automation-id"), el.autocomplete];
  if (el.labels) parts.push(...[...el.labels].map((l) => l.innerText));
  for (const attr of ["aria-labelledby", "aria-describedby"]) {
    const ids = el.getAttribute(attr);
    if (ids) parts.push(...ids.split(/\s+/).map((id) => byId(id)?.innerText));
  }
  const fieldset = el.closest("fieldset");
  if (fieldset) parts.push(legendText(fieldset.querySelector("legend")));
  const group = el.closest("[role='group'], [role='radiogroup']");
  if (group) {
    parts.push(group.getAttribute("aria-label"));
    const labelled = group.getAttribute("aria-labelledby");
    if (labelled) parts.push(...labelled.split(/\s+/).map((id) => byId(id)?.innerText));
  }
  const wrapper = el.closest(".field, .form-field, .form-group, [data-field], [data-testid*='field']");
  const label = wrapper?.querySelector("label, [class*='label'], [data-testid*='label']");
  if (label && label !== el) parts.push(label.innerText);
  if (!hasLinkedLabel(el)) parts.push(nearbyLabel(el)?.innerText);
  return parts.filter(Boolean).map((s) => String(s).trim()).filter(Boolean);
}

// True when the markup itself says what the field is. An aria-labelledby that points at a missing element does not count.
function hasLinkedLabel(el) {
  if (el.getAttribute("aria-label") || [...(el.labels || [])].some((label) => label.innerText.trim())) return true;
  return (el.getAttribute("aria-labelledby") || "").split(/\s+/).some((id) => id && byId(id)?.innerText.trim());
}

// Some component libraries (Vuetify, as on Quickin) draw the label as a plain sibling with no "for". Climb while the
// container still holds only this field, and take the loose <label> written before it.
function nearbyLabel(el) {
  if (["radio", "checkbox", "file", "hidden", "submit", "button"].includes(el.type)) return null;
  const otherControls = "input:not([type='hidden']), textarea:not([readonly]), select";
  let node = el.parentElement;
  for (let depth = 0; depth < 6 && node && !node.matches("form, body"); depth++, node = node.parentElement) {
    if ([...node.querySelectorAll(otherControls)].some((control) => control !== el)) return null;
    const found = [...node.querySelectorAll("label")].reverse().find((label) => !label.control
      && !label.htmlFor && label.innerText.trim()
      && label.compareDocumentPosition(el) & Node.DOCUMENT_POSITION_FOLLOWING);
    if (found) return found;
  }
  return null;
}

function normalizeHint(value) {
  return String(value || "").toLocaleLowerCase().replace(/[^\p{L}\p{N}]+/gu, " ").trim();
}

function optionMatches(option, wanted) {
  const candidate = normalizeHint(option);
  const target = normalizeHint(wanted);
  return Boolean(candidate && target && (candidate === target
    || candidate.startsWith(`${target} `)
    || candidate.endsWith(` ${target}`)
    || candidate.includes(` ${target} `)));
}

// Each education matcher reads one property of the saved education entries.
const EDUCATION_PROPERTIES = {
  educationInstitution: "institution", educationCourse: "course", educationDegree: "degree",
  educationSemester: "semester", educationStatus: "status", educationStart: "start", educationEnd: "end",
};
const DATE_KEYS = new Set(["birthDate", "educationStart", "educationEnd"]);

// Data about the applicant. A long sentence that merely mentions one of these ("what is the full name of the employee who
// referred you?") is a question about something else, so only short hints may match them partially.
const SHORT_HINT_KEYS = new Set(["firstName", "lastName", "fullName", "email", "phone", "cpf", "birthDate",
  ...Object.keys(EDUCATION_PROPERTIES)]);
const MAX_SHORT_HINT_WORDS = 8;
const fitsKey = (key, hint) => !SHORT_HINT_KEYS.has(key) || normalizeHint(hint).split(" ").length <= MAX_SHORT_HINT_WORDS;

// Matched against folded text (lower case, no accents or punctuation).
const BIRTH_PLACE_RE = /\b(place|city|town|country|state|cidade|local|pais|naturalidade|estado)\b/;
const CONTACT_RE = /\b(e ?mail|linkedin|url|phone|telefone)\b/;
const SCHOOL_PLACE_RE = /\b(city|cidade|country|pais|state|estado|address|endereco|location|localizacao)\b/;
const NOT_STUDY_DATE_RE = /\b(available|availability|disponibilidade|disponivel|employment|company|job|work|empresa|trabalho|emprego|experience|experiencia)\b/;
const EDUCATION_CONTEXT_RE = /educat|educacao|\bformacao|escolaridade|academic|\bschool|universi|faculdade|degree|graduat|graduacao/;

// "Start date" alone could be about a job or about availability. The field's own hints, or the nearest heading or
// named container above it, must be about studies.
function inEducationContext(el) {
  if (EDUCATION_CONTEXT_RE.test(foldText(hints(el).join(" ")))) return true;
  let node = el.parentElement;
  for (let depth = 0; depth < 8 && node && !node.matches("body, html"); depth++, node = node.parentElement) {
    const heading = [...node.querySelectorAll("legend, h1, h2, h3, h4, h5, h6, [role='heading']")]
      .filter((item) => item.textContent.trim() && item.compareDocumentPosition(el) & Node.DOCUMENT_POSITION_FOLLOWING)
      // A legend, or anything else inside a fieldset, only describes that fieldset's own fields.
      .filter((item) => item.closest("fieldset")?.contains(el) !== false)
      .pop();
    if (heading) return EDUCATION_CONTEXT_RE.test(foldText(heading.textContent));
    const marker = [node.id, node.getAttribute("class"), node.getAttribute("data-testid"),
      node.getAttribute("data-automation-id"), node.getAttribute("aria-label")].filter(Boolean).join(" ");
    if (EDUCATION_CONTEXT_RE.test(foldText(marker))) return true;
  }
  return false;
}

const NAME_KEYS = new Set(["firstName", "lastName", "fullName"]);
const PRONUNCIATION_RE = /pronunc|phonetic|fonetic/;
const PARENT_NAME_RE = /\b((d[ao]|de) (mae|pai)|dos pais|matern[ao]|maiden|mother(s|'s)?|father(s|'s)?)\b/;

// "How did you hear about us? ... office location" mentions LinkedIn and a location, but asks for neither.
const HEARD_FROM_RE = /\b(how did you (hear|find)|where did you (hear|find)|como (voce )?(soube|conheceu|ficou sabendo|encontrou)|onde (voce )?(viu|encontrou))\b/;
// "Address line 2" is the complement: repeating the street there is wrong.
const SECOND_LINE_RE = /\b(address (line )?2|line 2|endereco 2|complemento)\b/;
// "Qual o nome da empresa do Grupo Telefonica na qual voce trabalha?" and "Em caso afirmativo, informe o nome da empresa" ask about
// another company (or follow a yes/no answer): the user's own employer is not the answer, and writing it there is a false statement.
const OTHER_COMPANY_RE = /\b(em caso (de resposta )?afirmativ|caso (tenha )?respond|se (sim|afirmativo)|if (yes|so)|if you answered|empresa (parceira|prestadora|fornecedora)|(do )?grupo [a-z]+|partner company|vendor|supplier)/;

// A key that is not allowed is passed over, and matching goes on with the next alias or rule.
function allowsKey(key, el) {
  if (key === "currentCompany" && OTHER_COMPANY_RE.test(foldText(hints(el).join(" ")))) return false;
  // "Name pronunciation" asks how to say the name, not for the name.
  if (NAME_KEYS.has(key) && PRONUNCIATION_RE.test(foldText(hints(el).join(" ")))) return false;
  // "Sobrenome da mãe", "Nome do pai", "mother's maiden name": never the applicant's own name (server aliases included).
  if ((NAME_KEYS.has(key) || /(first|last|full)_name$/.test(key)) && PARENT_NAME_RE.test(foldText(hints(el).join(" ")))) return false;
  const education = Object.hasOwn(EDUCATION_PROPERTIES, key);
  if (key !== "birthDate" && !education) return true;
  if (["email", "url"].includes(el.type)) return false;
  const text = foldText(hints(el).join(" "));
  if (key === "birthDate") return !BIRTH_PLACE_RE.test(text);
  if (CONTACT_RE.test(text)) return false;
  if (key === "educationInstitution") return !SCHOOL_PLACE_RE.test(text);
  if (key === "educationStart" || key === "educationEnd") return !NOT_STUDY_DATE_RE.test(text) && inEducationContext(el);
  return true;
}

// Visa, sponsorship and work authorization are statements about the applicant: only a field the user named exactly
// may answer them. A loose rule would see "country" in "authorized to work in the country of this position?".
const WORK_AUTHORIZATION_RE = /\b(sponsorship|visas?|immigration|work (authori[sz]ation|permit)|authori[sz]ed|right to work|autorizacao (de|para) trabalh|autorizad[oa] a trabalhar|visto de trabalho)\b/;

// A field label asks for a datum ("LinkedIn", "Cidade atual"). A sentence that only mentions one ("Você possui curso superior
// completo?", "did the LinkedIn posts influence you?") is a question to be answered, not a place to drop profile data: only an
// exact name of the field may fill it, and the rest is left for the person (or the assistant).
const YES_NO_RE = /^(\d+ )*(are|is|do|does|did|have|has|will|would|can|could|please (email|send)|voce (tem|possui|esta|ja|pode|aceita|gostaria|reside|mora|concorda|deseja)|tem|possui|esta|ja|aceita)\b/;
const MAX_LABEL_WORDS = 10;
// "Endereço de residência (País)": the parenthesis says which part of the address is asked.
const QUALIFIER_RE = /\((pais|country|cidade|city|estado|state|cep)\)\W*(obrigatorio|required)?\W*$/;
const ADDRESS_LABEL_RE = /\b(endereco|residencia|localizacao|address|residence|location)\b/;
const QUALIFIER_KEYS = { pais: "country", country: "country", cidade: "city", city: "city", estado: "state", state: "state", cep: "zip" };

function labelOfField(el) {
  const linked = [...(el.labels || [])].map((label) => label.innerText).join(" ")
    || (el.getAttribute("aria-labelledby") || "").split(/\s+/).map((id) => (id && byId(id)?.innerText) || "").join(" ");
  return (linked.trim() || el.getAttribute("aria-label") || nearbyLabel(el)?.innerText || "").trim();
}

function asksSomethingElse(label) {
  const text = foldText(label.replace(/\([^)]*\)/g, " "));
  return YES_NO_RE.test(text) || text.split(" ").length > MAX_LABEL_WORDS;
}

// A partial match only counts when the label is just the name of the datum: every word left after taking the matched term out has to
// be filler. "Estado civil", "Cidade natal" or "Where was your mother born? City" keep an unexplained word and are left alone.
const FILLER_WORDS = new Set(("a o as os um uma de da do das dos e ou em no na para por qual quais que se voce seu sua onde aqui atual atualmente " +
  "residencia residencial reside mora informe digite insira selecione opcional obrigatorio campo numero endereco perfil pessoal contato " +
  "celular telefone principal completo pais estado cidade codigo postal cep uf rua logradouro localizacao houver url link pagina " +
  "salarial expectativa the an of in on for if any is what your you are current currently home residence live lives please enter type " +
  "select optional required field number address profile personal contact mobile phone primary full country state city code zip " +
  "legal provide or most recent região regiao " +
  "province region street location page salary expected expectation desired here").split(" "));

function plainLabel(label, pattern) {
  if (!label) return true; // only name/id hints exist: the rule that matched them decides
  const rest = String(label).toLocaleLowerCase().replace(pattern, " ").replace(/\([^)]*\)/g, " ");
  return foldText(rest).split(" ").every((word) => !word || FILLER_WORDS.has(word));
}

const aliasPattern = (alias) => new RegExp(alias.split(" ").map((word) => word.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")).join("[^\\p{L}\\p{N}]+"), "giu");

function matchKey(el, fields = []) {
  if (HEARD_FROM_RE.test(foldText(hints(el).join(" ")))) return null;
  const parts = hints(el).map(normalizeHint).filter(Boolean);
  const aliases = fields.flatMap((field) => [
    { key: field.key, alias: field.label },
    { key: field.key, alias: field.key },
    ...(field.aliases || []).map((alias) => ({ key: field.key, alias })),
  ]).map((item) => ({ ...item, normalized: normalizeHint(item.alias) }))
    .filter((item) => item.normalized && allowsKey(item.key, el))
    .sort((a, b) => b.normalized.length - a.normalized.length);

  const label = labelOfField(el);
  // Prefer exact name/id/label matches before checking for aliases within longer hints.
  for (const item of aliases) {
    if (parts.includes(item.normalized)) return item.key;
  }
  if (asksSomethingElse(label)) return null;
  if (SECOND_LINE_RE.test(foldText(hints(el).join(" ")))) return null; // only an exact field of the user's fills it
  if (WORK_AUTHORIZATION_RE.test(foldText(hints(el).join(" ")))) return null;
  const qualified = QUALIFIER_RE.exec(label.normalize("NFD").replace(/\p{M}/gu, "").toLowerCase());
  if (qualified && ADDRESS_LABEL_RE.test(foldText(label))) return QUALIFIER_KEYS[qualified[1]];
  for (const item of aliases) {
    if (parts.some((part) => fitsKey(item.key, part) && ` ${part} `.includes(` ${item.normalized} `))
      && plainLabel(label, aliasPattern(item.normalized))) return item.key;
  }

  for (const rule of RULES) {
    if (hints(el).some((part) => fitsKey(rule.key, part) && rule.re.test(part)) && allowsKey(rule.key, el)
      && plainLabel(label, new RegExp(rule.re.source, "gi"))) return rule.key;
  }
  return null;
}

// Move focus in or out so forms that record or validate on focus/blur notice the field. Chrome can withhold the native
// events while the page itself is not focused (the click happens in the side panel), so send them by hand when they do not fire.
function moveFocus(el, type) {
  let fired = false;
  const mark = () => { fired = true; };
  el.addEventListener(type, mark);
  if (type === "focus") el.focus?.({ preventScroll: true });
  else el.blur?.();
  el.removeEventListener(type, mark);
  if (fired) return;
  el.dispatchEvent(new FocusEvent(type, { composed: true }));
  el.dispatchEvent(new FocusEvent(type === "focus" ? "focusin" : "focusout", { bubbles: true, composed: true }));
}

const TYPEABLE_TYPES = ["text", "email", "tel", "url", "search", "number", "textarea"];
const compactText = (value) => String(value || "").replace(/[^\p{L}\p{N}]+/gu, "").toLocaleLowerCase();

// Replace the content the way a keyboard paste would, so the browser itself emits the input events.
function typeText(el, value, editable) {
  const active = el.getRootNode().activeElement;
  if (active !== el) return false; // never type into whatever else holds the focus
  if (editable) {
    const range = document.createRange();
    range.selectNodeContents(el);
    const selection = window.getSelection();
    selection.removeAllRanges();
    selection.addRange(range);
  } else {
    el.select();
  }
  return document.execCommand("insertText", false, value);
}

// Set value in a way React/Vue/Angular forms notice. keepFocus leaves the field open (autocomplete lists close on blur).
function setValue(el, value, { keepFocus = false } = {}) {
  const editable = el.isContentEditable || el.getAttribute("contenteditable") === "true";
  const native = el instanceof HTMLInputElement || el instanceof HTMLTextAreaElement || el instanceof HTMLSelectElement;
  if (!editable && !native && el.getAttribute("role") === "combobox") {
    el.click();
    return;
  }
  const wanted = String(value);
  moveFocus(el, "focus");
  const typed = (editable || TYPEABLE_TYPES.includes(el.type)) && typeText(el, wanted, editable);
  // Fall back to a direct write when typing did not happen or the field did not keep the text (a mask may reformat it).
  if (!typed || compactText(editable ? el.textContent : el.value) !== compactText(wanted)) {
    if (editable) {
      el.textContent = wanted;
    } else if (native) {
      const proto = el instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype
        : el instanceof HTMLSelectElement ? HTMLSelectElement.prototype : HTMLInputElement.prototype;
      Object.getOwnPropertyDescriptor(proto, "value").set.call(el, wanted);
    }
    el.dispatchEvent(new InputEvent("input", { bubbles: true, composed: true, inputType: "insertReplacementText", data: wanted }));
  }
  el.dispatchEvent(new Event("change", { bubbles: true, composed: true }));
  if (!keepFocus) moveFocus(el, "blur");
}

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

async function waitFor(fn, timeout = 4000, step = 100) {
  const end = Date.now() + timeout;
  while (Date.now() < end) {
    const result = fn();
    if (result) return result;
    await sleep(step);
  }
  return fn() || null;
}

const foldText = (value) => normalizeHint(value).normalize("NFD").replace(/[̀-ͯ]/g, "");

const isVisible = (el) => Boolean(el?.getClientRects?.().length) && getComputedStyle(el).visibility !== "hidden";

// ---- Phone normalization ----------------------------------------------------------------
const CALLING_CODES = new Set(["1", "7", "20", "27", "30", "31", "32", "33", "34", "36", "39", "40", "41", "43", "44",
  "45", "46", "47", "48", "49", "51", "52", "53", "54", "55", "56", "57", "58", "60", "61", "62", "63", "64", "65",
  "66", "81", "82", "84", "86", "90", "91", "92", "93", "94", "95", "98", "212", "213", "216", "218", "351", "352",
  "353", "354", "355", "356", "357", "358", "359", "370", "371", "372", "380", "381", "385", "386", "420", "421",
  "591", "593", "595", "598", "971", "972"]);

// Split any common phone notation into calling code + national digits (Brazil is the default).
// hintCc: the calling code saved in the profile; it decides numbers written without "+" (other than the Brazilian shapes below).
function phoneParts(raw, hintCc = "") {
  const text = String(raw || "").trim();
  let digits = text.replace(/\D/g, "");
  if (!digits) return null;
  const hint = String(hintCc || "").replace(/\D/g, "");
  if (hint && hint !== "55" && !text.startsWith("+") && !text.startsWith("00")) return { cc: hint, national: digits };
  if (text.startsWith("+") || text.startsWith("00")) {
    if (text.startsWith("00")) digits = digits.slice(2);
    for (const length of [3, 2, 1]) {
      const cc = digits.slice(0, length);
      if (CALLING_CODES.has(cc) && digits.length > length) return { cc, national: digits.slice(length) };
    }
    return null;
  }
  if ((digits.length === 12 || digits.length === 13) && digits.startsWith("55")) return { cc: "55", national: digits.slice(2) };
  if (digits.length === 10 || digits.length === 11) return { cc: "55", national: digits };
  return { cc: "", national: digits };
}

function formatBrazilNational(national) {
  if (national.length === 11) return `(${national.slice(0, 2)}) ${national.slice(2, 7)}-${national.slice(7)}`;
  if (national.length === 10) return `(${national.slice(0, 2)}) ${national.slice(2, 6)}-${national.slice(6)}`;
  return national;
}

// Wording near a phone field that says the number must already carry the country code ("+55", "DDI", "international format"...).
const INTERNATIONAL_PHONE_CUE_RE = /\+\s*\d|\bddi\b|country\s*code|c[oó]digo\s*(do\s*)?pa[ií]s|internacional|international|e\.?\s?164|com\s+(o\s+)?(ddi|c[oó]digo)|with\s+(the\s+)?(country|calling)/i;

// Text around the field (not its name or id, which are too noisy), used to spot that cue and date patterns.
function fieldCueText(el) {
  const parts = [el.placeholder, el.getAttribute("aria-label"), el.getAttribute("aria-description"), el.title, el.getAttribute("pattern")];
  if (el.labels) parts.push(...[...el.labels].map((l) => l.innerText));
  const described = el.getAttribute("aria-describedby");
  if (described) parts.push(...described.split(/\s+/).map((id) => byId(id)?.innerText));
  const wrapper = el.closest(".field, .form-field, .form-group, [data-field], [data-testid*='field']");
  const note = wrapper?.querySelector("label, [class*='label'], [class*='hint'], [class*='help'], small");
  if (note && note !== el) parts.push(note.innerText);
  return parts.filter(Boolean).join(" ");
}

// Does this single phone input expect the country code inside the number? A "+" already shown, a placeholder long enough to hold
// one (12+ digits, e.g. 5511999990000), or wording such as "with DDI" says so.
function wantsInternationalPhone(el, cueText = "") {
  const placeholder = String(el.placeholder || "");
  if (/^\s*\+/.test(el.value || "") || /^\s*\+/.test(placeholder)) return true;
  if (/^[\d\s().-]+$/.test(placeholder) && placeholder.replace(/\D/g, "").length >= 12) return true;
  return INTERNATIONAL_PHONE_CUE_RE.test(cueText);
}

// Choose the notation this particular input expects: E.164, national digits, or masked Brazilian.
// format is the per-site choice from Site settings: "international" (always +CC…), "national" (never the code), or "auto" (read the page).
function phoneValueFor(el, raw, hintCc = "", format = "auto", cueText = "") {
  const parts = phoneParts(raw, hintCc);
  if (!parts) return String(raw);
  const e164 = parts.cc ? `+${parts.cc}${parts.national}` : parts.national;
  const national = parts.cc === "55" || !parts.cc ? formatBrazilNational(parts.national) : parts.national;
  // Widgets that own the calling code decide for themselves; the site setting does not apply to them.
  if (el.closest(".PhoneInput, .react-tel-input")) return e164;
  if (el.closest(".iti")) return parts.national;
  if (format === "international") return e164;
  if (format === "national") return national;
  if (wantsInternationalPhone(el, cueText)) return e164;
  if (parts.cc === "55" || !parts.cc) return national;
  return e164;
}

// What to type into a text input that holds only the calling code: "+55" when the field hints at a plus sign, otherwise "55".
function codeValueFor(el, raw) {
  const digits = String(raw || "").replace(/\D/g, "");
  const plus = /^\s*\+/.test(el.placeholder || "") || /^\s*\+/.test(el.value || "");
  const text = plus ? `+${digits}` : digits;
  return el.maxLength > 0 && text.length > el.maxLength ? digits : text;
}

// A value that is only a calling-code prefix or an empty input mask is not user data.
function isPlaceholderValue(text, key) {
  const compact = String(text || "").replace(/[\s_()\-.]/g, "");
  if (!compact.replace(/\+/g, "")) return true;
  return key === "phone" && /^\+?\d{1,3}$/.test(compact);
}

// ---- Dates (birthday, education start and end) -------------------------------------------
const MONTH_NAMES = {
  en: ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"],
  pt: ["Janeiro", "Fevereiro", "Março", "Abril", "Maio", "Junho", "Julho", "Agosto", "Setembro", "Outubro", "Novembro", "Dezembro"],
};
const pageLanguage = () => (/^en/i.test(document.documentElement.lang || "") ? "en" : "pt");

// 0-11 for "March", "mar" or "03 - Março"; -1 when the text is not a month name.
function monthIndex(text) {
  const word = foldText(text).replace(/\b\d+\b/g, "").trim();
  if (word.length < 3) return -1;
  for (const names of Object.values(MONTH_NAMES)) {
    const index = names.map(foldText).findIndex((name) => word === name || word === name.slice(0, 3));
    if (index >= 0) return index;
  }
  return -1;
}

// Saved dates are "YYYY-MM-DD" (birthday) or "YYYY-MM" (education).
function isoParts(value) {
  const match = /^(\d{4})-(\d{2})(?:-(\d{2}))?$/.exec(String(value || ""));
  return match ? { year: match[1], month: match[2], day: match[3] || "" } : null;
}

const DATE_PATTERN_RE = /(?<![a-z])(dd|mm|yyyy|aaaa|yy|aa)\s*([/.-])\s*(dd|mm|yyyy|aaaa|yy|aa)(?:\s*\2\s*(dd|mm|yyyy|aaaa|yy|aa))?(?![a-z])/i;

// Which piece of a date this control takes: "day", "month", "year" or "full"; "unknown" when it cannot be told.
function datePart(el) {
  const auto = /bday-(day|month|year)/.exec(el.getAttribute("autocomplete") || "");
  if (auto) return auto[1];
  if (el.type === "date" || el.type === "month") return "full";
  if (el instanceof HTMLSelectElement) {
    const labels = [...el.options].map((option) => (option.label || option.textContent || "").trim()).filter(Boolean);
    if (labels.filter((label) => monthIndex(label) >= 0).length >= 12) return "month";
    const years = labels.filter((label) => /^(19|20)\d\d$/.test(label)).length;
    if (years >= 3 && years >= labels.length - 2) return "year";
    const numbers = labels.filter((label) => /^\d{1,2}$/.test(label)).length;
    if (numbers >= 28 && numbers <= 31) return "day";
    if (numbers === 12) return "month";
  }
  // Only the field's own wording counts: a shared legend such as "Date of birth" says nothing about the piece.
  const own = [el.name, el.id, el.getAttribute("placeholder"), el.getAttribute("aria-label"),
    ...[...(el.labels || [])].map((label) => label.innerText),
    hasLinkedLabel(el) ? "" : nearbyLabel(el)?.innerText].filter(Boolean);
  if (own.some((text) => DATE_PATTERN_RE.test(text))) return "full";
  const words = foldText(own.map((text) => String(text).replace(/([a-z])([A-Z])/g, "$1 $2")).join(" "))
    // A two-character box named "birthDay" holds the day; elsewhere the two words mean the whole birthday.
    .replace(/\bbirth day\b/g, el.maxLength === 2 ? "birth day" : "birthday");
  const found = [["day", /\b(day|dia|dd)\b/], ["month", /\b(month|mes|mm)\b/], ["year", /\b(year|ano|yyyy|aaaa)\b/]]
    .filter(([, re]) => re.test(words)).map(([part]) => part);
  if (found.length === 1) return found[0];
  if (!found.length && el.maxLength === 4) return "year";
  if (!found.length && el.maxLength === 2) return "unknown";
  return "full";
}

// What to write for a saved date: the format the field asks for, otherwise the page language decides.
function dateValueFor(el, value, part) {
  const date = isoParts(value);
  if (!date) return String(value);
  const { year, month, day } = date;
  if (part === "day" || part === "month" || part === "year") return date[part];
  if (el.type === "date") return `${year}-${month}-${day || "01"}`;
  if (el.type === "month") return `${year}-${month}`;
  const pattern = DATE_PATTERN_RE.exec(`${el.getAttribute("placeholder") || ""} ${fieldCueText(el)}`);
  if (pattern) {
    const [, first, separator, second, third] = pattern;
    return [first, second, third].filter(Boolean).map((token) => {
      const kind = token.toLowerCase();
      if (kind === "dd") return day || "01";
      if (kind === "mm") return month;
      return kind.length === 4 ? year : year.slice(2);
    }).join(separator);
  }
  if (!day) return `${month}/${year}`;
  return /^en(-us)?$/i.test(document.documentElement.lang || "") ? `${month}/${day}/${year}` : `${day}/${month}/${year}`;
}

// ---- Picking an option (selects, radio buttons and suggestion lists) ---------------------
// Checked in order: "incompleto" contains "completo", and a "currently on hold" course is on hold.
const STUDY_STATES = [
  ["incomplete", /\bincomplet/],
  ["paused", /trancad|on hold|paused|interrompid|suspended/],
  ["in_progress", /cursando|em andamento|\bem curso\b|in progress|currently|\benrolled\b|ongoing|studying|\battending\b/],
  ["completed", /\b(concluid[oa]|complet[oa]|completed?|graduated|formad[oa]|finished)\b/],
];
const ACCEPTED_STATES = {
  in_progress: ["in_progress", "incomplete"], completed: ["completed"], paused: ["paused", "incomplete"],
};
const STATUS_TEXT = {
  en: { in_progress: "In progress", completed: "Completed", paused: "On hold" },
  pt: { in_progress: "Cursando", completed: "Concluído", paused: "Trancado" },
};
// Also checked in order: "pós-graduação" contains "graduação".
const DEGREE_LEVELS = [
  ["highSchool", /high school|ensino medio|secondary|segundo grau/],
  ["postgraduate", /\bmba\b|pos graduacao|especializacao|post ?graduat/],
  ["master", /master|mestrado/],
  ["doctorate", /doctor|doutorado|\bph ?d\b/],
  ["technologist", /tecnolog|technolog|associate/],
  ["licentiate", /licenciatura/],
  ["bachelor", /bachelor|bacharel|graduacao|undergraduate|superior|higher education/],
];
const classify = (table, text) => table.find(([, re]) => re.test(foldText(text)))?.[0] || "";

function pickStatus(options, status) {
  for (const state of ACCEPTED_STATES[status] || []) {
    const found = options.find((option) => classify(STUDY_STATES, option.label) === state);
    if (found) return found;
  }
  return null;
}

// "options" is a list of { item, label, value, texts }. Returns the matching item, or undefined.
function pickOption(key, wanted, { part, entry } = {}, options = []) {
  const matchesText = (option) => option.texts.some((text) => optionMatches(text, wanted));

  if (DATE_KEYS.has(key) && ["day", "month", "year"].includes(part)) {
    const date = isoParts(wanted);
    if (!date?.[part]) return undefined;
    const number = Number(date[part]);
    const isNumber = (text) => /^\s*\d+\s*$/.test(text || "") && Number(text) === number;
    // Names and visible numbers come before values: some month lists use the values 0-11.
    return ((part === "month" && options.find((option) => monthIndex(option.label) === number - 1))
      || options.find((option) => isNumber(option.label))
      || options.find((option) => isNumber(option.value)))?.item;
  }

  if (key === "educationSemester") {
    const number = (text) => Number(/\d+/.exec(text || "")?.[0] ?? NaN);
    return options.find((option) => number(option.label || option.value) === number(wanted))?.item;
  }

  if (key === "educationStatus") return (pickStatus(options, wanted) || options.find(matchesText))?.item;

  if (key === "educationDegree") {
    const level = classify(DEGREE_LEVELS, wanted);
    if (!level) return options.find(matchesText)?.item;
    let candidates = options.filter((option) => classify(DEGREE_LEVELS, option.label) === level);
    // Brazilian "Escolaridade" lists often have only "Ensino superior" for every undergraduate degree.
    if (!candidates.length && ["technologist", "licentiate"].includes(level)) {
      candidates = options.filter((option) => classify(DEGREE_LEVELS, option.label) === "bachelor"
        && !/bacharel|bachelor/.test(foldText(option.label)));
    }
    if (!candidates.length) return options.find(matchesText)?.item;
    candidates.sort((a, b) => Number(matchesText(b)) - Number(matchesText(a)));
    // Never pick "completed" for a course still in progress, or the other way around.
    return (pickStatus(candidates, entry?.status)
      || candidates.find((option) => !classify(STUDY_STATES, option.label)))?.item;
  }

  return options.find(matchesText)?.item;
}

// What to type into a text field or suggestion list.
function textValueFor(el, { key, value, part }, autocomplete) {
  if (key === "educationStatus") return STATUS_TEXT[pageLanguage()][value] || value;
  if (!DATE_KEYS.has(key)) return value;
  const month = isoParts(value)?.month;
  if (part === "month" && autocomplete && month) return MONTH_NAMES[pageLanguage()][Number(month) - 1];
  return dateValueFor(el, value, part);
}

// ---- Custom dropdown helper (react-dropdown-select and similar) -------------------------
const optionLabel = (el) => el.getAttribute("aria-label") || el.innerText || el.textContent || "";

async function selectDropdownOption(root, { search = "", match, timeout = 6000 } = {}) {
  if (!root) return null;
  root.scrollIntoView?.({ block: "center" });
  root.focus?.();
  root.click();
  const listFor = () => {
    rootCache = null;
    const lists = allElements("[data-component-name='DropdownOptions'], [role='listbox']").filter(isVisible);
    return lists.find((list) => root.contains(list)) || lists[lists.length - 1] || null;
  };
  const list = await waitFor(listFor, 3000);
  if (!list) return null;
  const searchInput = list.querySelector("[data-component-name='DropdownOptionsSearch'] input, input[type='text']");
  if (searchInput && search) {
    setValue(searchInput, search, { keepFocus: true });
    await sleep(450);
  }
  const optionSelector = "[data-component-name='DropdownOption'], [role='option']";
  const found = await waitFor(() => {
    const options = [...(listFor() || list).querySelectorAll(optionSelector)].filter(isVisible);
    return options.find((option) => match(optionLabel(option))) || null;
  }, timeout, 150);
  if (!found) {
    document.activeElement?.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
    return null;
  }
  const label = optionLabel(found).trim();
  found.click();
  await sleep(150);
  return label;
}

// ---- Resume upload -----------------------------------------------------------------------
function findResumeInputs() {
  rootCache = null;
  return allElements("input[type='file']").filter((el) => {
    if (el.disabled || el.files?.length) return false;
    const text = [...hints(el), el.name, el.id].filter(Boolean).join(" ");
    if (/cover|carta|medical|laudo|diversity|diversidade|portf[oó]lio|portfolio/i.test(text)) return false;
    return /resume|\bcv\b|curr[ií]cul/i.test(text) || /pdf/i.test(el.getAttribute("accept") || "");
  });
}

function attachResume({ base64, mimeType = "application/pdf", fileName = "resume.pdf" } = {}) {
  const input = findResumeInputs()[0];
  if (!input) return { attached: false, reason: "no empty resume upload field found on this page" };
  if (!base64) return { attached: false, reason: "no resume data received" };
  const bytes = Uint8Array.from(atob(base64), (char) => char.charCodeAt(0));
  const transfer = new DataTransfer();
  transfer.items.add(new File([bytes], fileName, { type: mimeType }));
  input.files = transfer.files;
  input.dispatchEvent(new Event("input", { bubbles: true, composed: true }));
  input.dispatchEvent(new Event("change", { bubbles: true, composed: true }));
  return { attached: true, fileName };
}

async function fill(profile, fields = [], options = {}) {
  rootCache = null;
  const educations = Array.isArray(options.educations) ? options.educations : [];
  // How many times each education field has appeared so far: the first one takes entry 1, the next one entry 2.
  const educationSeen = new Map();
  const phoneFormat = ["international", "national"].includes(options.phoneFormat) ? options.phoneFormat : "auto";
  const filled = [];
  const skipped = [];
  const written = []; // text fields to re-check once the page has reacted
  const controls = allElements("input, textarea, select, [contenteditable='true'], [role='combobox'], [role='radio'], [role='checkbox']");
  const eligible = (el) => {
    if (el.disabled || el.readOnly || el.getAttribute("aria-disabled") === "true" || !el.getClientRects().length
      || ["hidden", "password", "file", "submit", "button", "image"].includes((el.type || "").toLowerCase())) return false;
    // Honeypot: out of the tab order and hidden from screen readers. No person can fill it, so writing there marks a bot.
    if (el.matches("input, textarea") && el.getAttribute("tabindex") === "-1" && el.closest("[aria-hidden='true']")) return false;
    // Custom dropdown widgets (search boxes, hidden inputs) are handled by host adapters, not typed into.
    if (el.closest(".react-dropdown-select, [data-component-name='Dropdown'], [data-component-name='DropdownOptions']")) return false;
    const style = getComputedStyle(el);
    return style.display !== "none" && style.visibility !== "hidden";
  };
  // Call once per field, in page order: education fields are counted as they come.
  const matchProfile = (el) => {
    const key = matchKey(el, fields);
    if (!key) return null;
    const part = DATE_KEYS.has(key) ? datePart(el) : null;
    const property = EDUCATION_PROPERTIES[key];
    if (!property) return { key, part, value: String(profile[key] ?? "").trim() };
    if (el.getAttribute("aria-hidden") === "true") return null; // helper inputs would count as another section
    // Split dates: month and year of one section share an entry. Radios are filled in a later pass, so they count apart.
    const choice = ["radio", "checkbox"].includes(el.type || el.getAttribute("role")) ? "choice" : "";
    const slot = `${key}:${part || ""}:${choice}`;
    const index = educationSeen.get(slot) || 0;
    educationSeen.set(slot, index + 1);
    const entry = educations[index];
    const finished = property === "semester" && entry?.status === "completed";
    return { key, part, entry, value: finished ? "" : String(entry?.[property] ?? "").trim() };
  };
  const phoneWidget = ".PhoneInput, .react-tel-input, .iti"; // calling code + number in one widget: the phone field handles both
  const wantedCode = String(profile.phoneCountryCode || "").replace(/\D/g, "");
  // A calling-code field is "done" only when it already shows our code; a different one is usually the site's default (often +1), so it is replaced.
  const codeShown = (el) => {
    if (el instanceof HTMLSelectElement) {
      const option = el.selectedOptions[0];
      return Boolean(option) && (optionMatches(option.label || option.textContent || "", wantedCode) || optionMatches(option.value, wantedCode));
    }
    return String(el.value || "").replace(/\D/g, "") === wantedCode;
  };
  // When the page has its own calling-code field, the number field must hold the national number only.
  const hasSeparateCode = Boolean(wantedCode) && controls.some((c) => eligible(c) && !c.closest(phoneWidget) && matchKey(c, fields) === "phoneCountryCode");
  const hasValue = (el, key) => {
    if (key === "phoneCountryCode") return codeShown(el);
    if (el instanceof HTMLSelectElement) return Boolean(el.value);
    if (el.matches("input, textarea") || el.isContentEditable) {
      const text = String(el.value || el.textContent || "").trim();
      if (DATE_KEYS.has(key) && !/\d/.test(text)) return false; // empty masks such as __/__/____
      return Boolean(text) && !isPlaceholderValue(text, key);
    }
    return Boolean(el.getAttribute("aria-valuetext") || el.getAttribute("data-value"));
  };
  const describe = (el, key) => hints(el).find(Boolean) || el.name || key;

  // Fill text controls and native selects; never overwrite anything the user entered.
  for (const el of controls) {
    const type = (el.type || "").toLowerCase();
    const role = el.getAttribute("role");
    if (!eligible(el) || SKIP_TYPES.includes(type) || ["radio", "checkbox"].includes(type)
      || ["radio", "checkbox"].includes(role)) continue;
    const match = matchProfile(el);
    if (!match?.value) continue;
    if (match.key === "phoneCountryCode" && el.closest(phoneWidget)) continue;
    if (hasValue(el, match.key)) {
      skipped.push({ label: describe(el, match.key), reason: "already filled" });
      continue;
    }
    if (match.part === "unknown") {
      skipped.push({ label: describe(el, match.key), reason: "unclear which part of the date goes here" });
      continue;
    }
    if (el instanceof HTMLSelectElement) {
      const option = pickOption(match.key, match.value, match, [...el.options].map((item) => {
        const label = item.label || item.textContent || "";
        return { item, label, value: item.value, texts: [label, item.value] };
      }));
      if (!option || option.disabled || !option.value) {
        skipped.push({ label: describe(el, match.key), reason: "no matching option" });
        continue;
      }
      setValue(el, option.value);
    } else if (match.key === "phoneCountryCode" && el.getAttribute("role") !== "combobox" && !el.getAttribute("aria-autocomplete")) {
      setValue(el, codeValueFor(el, match.value));
    } else if (match.key === "phone") {
      const parts = phoneParts(match.value, profile.phoneCountryCode);
      const shown = String(el.value || "").replace(/\D/g, "");
      // Phone widgets with a fixed calling code need a different country picked first (adapter step).
      if (el.closest(".PhoneInput") && parts?.cc && shown && !shown.startsWith(parts.cc)) {
        skipped.push({ label: describe(el, match.key), reason: `calling code +${parts.cc} differs from the page` });
        continue;
      }
      const phone = hasSeparateCode && parts && !el.closest(phoneWidget)
        ? (parts.cc === "55" || !parts.cc ? formatBrazilNational(parts.national) : parts.national)
        : phoneValueFor(el, match.value, profile.phoneCountryCode, phoneFormat, fieldCueText(el));
      setValue(el, phone);
      written.push({ el, value: phone, label: describe(el, match.key) });
    } else {
      const autocomplete = el.getAttribute("role") === "combobox" || el.getAttribute("aria-autocomplete");
      // Some lists (Vuetify, as on Quickin) only open on a pointer press, and ignore text typed while closed.
      if (autocomplete && el.matches("input")) {
        moveFocus(el, "focus");
        el.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, composed: true }));
        el.click();
        await sleep(150);
      }
      const text = textValueFor(el, match, Boolean(autocomplete));
      if (!text) continue;
      setValue(el, text, { keepFocus: Boolean(autocomplete) });
      // Custom autocomplete widgets often publish a matching option after typing.
      if (autocomplete) {
        const optionSelector = "[role='option'], [role='radio'], [role='menuitem'], li[aria-selected]";
        const findOption = () => {
          rootCache = null;
          const ids = `${el.getAttribute("aria-controls") || ""} ${el.getAttribute("aria-owns") || ""}`.trim().split(/s+/).filter(Boolean);
          const local = el.closest("[role='combobox'], [role='listbox'], .select, [class*='select']");
          const scope = ids.map(byId).find(Boolean) || local || el.closest("form") || el.parentElement;
          const options = [...(scope.matches?.(optionSelector) ? [scope] : []), ...scope.querySelectorAll(optionSelector)];
          return pickOption(match.key, match.value, match, options.filter((item) => item.getClientRects().length)
            .map((item) => ({
              item,
              label: item.innerText || item.getAttribute("aria-label") || "",
              value: item.getAttribute("data-value") || "",
              texts: [[item.innerText, item.textContent, item.getAttribute("aria-label")].filter(Boolean).join(" ")],
            })));
        };
        await sleep(180);
        const option = await waitFor(findOption, 1500);
        option?.click();
        if (option) await sleep(150);
        moveFocus(el, "blur");
        // With no option picked, a list that also drops the typed text was not filled.
        if (!option && el.matches("input") && !el.value.trim()) {
          skipped.push({ label: describe(el, match.key), reason: "choose it from the list" });
          continue;
        }
      } else if (el.matches("input, textarea")) {
        written.push({ el, value: text, label: describe(el, match.key) });
      }
    }
    filled.push(describe(el, match.key));
  }

  // Radio/checkbox controls need an explicit profile value and a matching option.
  const groups = new Map();
  for (const el of controls) {
    const type = (el.type || el.getAttribute("role") || "").toLowerCase();
    if (!eligible(el) || !["radio", "checkbox"].includes(type)) continue;
    const parentGroup = el.closest("fieldset, [role='group'], [role='radiogroup']");
    const identity = el.name ? `${type}:${el.name}`
      : parentGroup ? `${type}:group-${controls.indexOf(parentGroup)}` : `${type}:single-${controls.indexOf(el)}`;
    if (!groups.has(identity)) groups.set(identity, []);
    groups.get(identity).push(el);
  }
  for (const group of groups.values()) {
    const first = group[0];
    const question = hints(first).join(" ");
    if (NEVER_AUTOFILL_RE.test(question)) {
      skipped.push({ label: question || first.name || "consent", reason: "left for your review" });
      continue;
    }
    const match = matchProfile(first);
    if (!match?.value) continue;
    const choice = pickOption(match.key, match.value, match, group.map((el) => {
      const label = (el.id ? byId(el.id)?.labels?.[0]?.innerText : "")
        || el.closest("label")?.innerText || el.getAttribute("aria-label") || el.innerText || "";
      return { item: el, label, value: el.value || "", texts: [[label, el.value].filter(Boolean).join(" ")] };
    }));
    if (!choice) {
      skipped.push({ label: question || first.name || match.key, reason: "no matching choice" });
      continue;
    }
    if (choice.checked || choice.getAttribute("aria-checked") === "true") {
      skipped.push({ label: question || first.name || match.key, reason: "already selected" });
      continue;
    }
    choice.click();
    filled.push(question || first.name || match.key);
  }

  const adapter = adapterForPage();
  if (adapter?.afterFill) {
    const extra = await adapter.afterFill({ profile, fields, filled, skipped, helpers: {
      hints, matchKey, setValue, optionMatches, waitFor, sleep, foldText, isVisible, allElements,
      phoneParts, selectDropdownOption, normalizeHint,
    } });
    if (Array.isArray(extra?.filled)) filled.push(...extra.filled);
    if (Array.isArray(extra?.skipped)) skipped.push(...extra.skipped);
  }

  // A late re-render can wipe a value right after it is written: write it once more and report it if it will not stay.
  const wiped = () => written.filter(({ el }) => el.isConnected && !el.value.trim());
  if (written.length) {
    await sleep(300);
    const retry = wiped();
    if (retry.length) {
      for (const { el, value } of retry) setValue(el, value);
      await sleep(300);
      for (const { label } of wiped()) {
        const index = filled.indexOf(label);
        if (index >= 0) filled.splice(index, 1);
        skipped.push({ label, reason: "the page cleared the value" });
      }
    }
  }

  // Only school and course fields tell how many education sections the page has.
  const sections = Math.max(0, ...[...educationSeen]
    .filter(([slot]) => /^education(Institution|Course):/.test(slot)).map(([, count]) => count));
  const note = sections && educations.length > sections
    ? `Education: ${sections} of ${educations.length} entries fit this page — add a section and fill again.`
    : "";

  console.log(`[Odradek Autofill] filled ${filled.length} control(s); ${skipped.length} left unchanged`);
  return {
    filled,
    skipped,
    note,
    resumeInputs: findResumeInputs().length,
    pageLang: document.documentElement.lang || "",
  };
}

// ---- InHire (*.inhire.app, one subdomain per company) -------------------------------------------------------
// Country and city are react-dropdown-select widgets that load their options on focus, and the
// phone uses react-phone-number-input with a fixed calling code, so the generic engine cannot drive them.
const BR_STATE_CODES = {
  acre: "AC", alagoas: "AL", amapa: "AP", amazonas: "AM", bahia: "BA", ceara: "CE", "distrito federal": "DF",
  "espirito santo": "ES", goias: "GO", maranhao: "MA", "mato grosso": "MT", "mato grosso do sul": "MS",
  "minas gerais": "MG", para: "PA", paraiba: "PB", parana: "PR", pernambuco: "PE", piaui: "PI",
  "rio de janeiro": "RJ", "rio grande do norte": "RN", "rio grande do sul": "RS", rondonia: "RO", roraima: "RR",
  "santa catarina": "SC", "sao paulo": "SP", sergipe: "SE", tocantins: "TO",
};

const COUNTRY_ALIASES = {
  "united states": "estados unidos", usa: "estados unidos", us: "estados unidos",
  "united kingdom": "reino unido", uk: "reino unido", germany: "alemanha", spain: "espanha",
  france: "franca", italy: "italia", netherlands: "paises baixos", switzerland: "suica",
};

registerSiteAdapter("inhire.app", {
  async afterFill({ profile, helpers }) {
    const { waitFor, sleep, foldText, allElements, isVisible, selectDropdownOption, setValue, phoneParts } = helpers;
    const filled = [];
    const skipped = [];

    const dropdowns = () => allElements("[data-component-name='Dropdown']")
      .filter((item) => isVisible(item) && !item.closest(".PhoneInput"));
    const findDropdown = (name, labelRe) => {
      const all = dropdowns();
      const byName = all.find((item) => item.getAttribute("name") === name || item.querySelector(`[name="${name}"]`));
      if (byName) return byName;
      return all.find((item) => {
        let node = item.parentElement;
        for (let depth = 0; depth < 4 && node; depth++, node = node.parentElement) {
          if (node.querySelectorAll("[data-component-name='Dropdown']").length !== 1) continue;
          const label = node.querySelector("label, [data-component-name='Label']");
          if (label && !item.contains(label)) return labelRe.test(label.innerText || "");
        }
        return false;
      }) || null;
    };
    const rootOf = (dropdown) => dropdown.querySelector(".react-dropdown-select") || dropdown;
    const hasSelection = (dropdown) => {
      const root = rootOf(dropdown);
      const input = root.querySelector("input");
      const content = root.querySelector(".react-dropdown-select-content");
      return Boolean(input && !input.placeholder && (content?.textContent || "").trim());
    };

    // Split "City - UF" / "City, UF" and map a state name to its two-letter code.
    let city = String(profile.city || "").trim();
    let uf = String(profile.state || "").trim();
    const combined = city.match(/^(.+?)\s*[-,/]\s*([A-Za-z]{2})$/);
    if (combined) {
      city = combined[1].trim();
      uf = uf || combined[2];
    }
    uf = /^[A-Za-z]{2}$/.test(uf) ? uf.toUpperCase() : (BR_STATE_CODES[foldText(uf)] || "");

    const countryRaw = String(profile.country || "").trim();
    const country = foldText(countryRaw);
    const isBrazil = !country || ["br", "bra", "brasil", "brazil"].includes(country);

    // 1) Country — only shown after ticking "not Brazilian".
    if (!isBrazil) {
      const toggle = allElements("input[name='isNotBrazilian']")[0];
      if (toggle && !toggle.checked) {
        toggle.click();
        await sleep(300);
      }
      const dropdown = await waitFor(() => findDropdown("country", /pa[ií]s|country/i), 3000);
      if (!dropdown) {
        skipped.push({ label: "Country", reason: "country field not found" });
      } else if (hasSelection(dropdown)) {
        skipped.push({ label: "Country", reason: "already selected" });
      } else {
        const targets = [country, COUNTRY_ALIASES[country]].filter(Boolean);
        const chosen = await selectDropdownOption(rootOf(dropdown), {
          search: countryRaw,
          match: (label) => targets.includes(foldText(label)),
        });
        if (chosen) filled.push(`Country: ${chosen}`);
        else skipped.push({ label: "Country", reason: `no option matching "${countryRaw}"` });
      }
    }

    // 2) City — a searchable "City - UF" list in Brazil, a plain text input elsewhere.
    if (city) {
      if (isBrazil) {
        const dropdown = await waitFor(() => findDropdown("districtBr", /cidade|city|munic[ií]pio/i), 3000);
        if (!dropdown) {
          skipped.push({ label: "City", reason: "city field not found" });
        } else if (hasSelection(dropdown)) {
          skipped.push({ label: "City", reason: "already selected" });
        } else if (!uf) {
          skipped.push({ label: "City", reason: "add your state (e.g. SP) in Fields so the right city is chosen" });
        } else {
          const wanted = foldText(`${city} - ${uf}`);
          const chosen = await selectDropdownOption(rootOf(dropdown), {
            search: city,
            match: (label) => foldText(label) === wanted,
            timeout: 8000,
          });
          if (chosen) filled.push(`City: ${chosen}`);
          else skipped.push({ label: "City", reason: `no option matching "${city} - ${uf}"` });
        }
      } else {
        const input = await waitFor(() => allElements("input[name='district']").find(isVisible), 3000);
        if (!input) skipped.push({ label: "City", reason: "city field not found" });
        else if (input.value.trim()) skipped.push({ label: "City", reason: "already filled" });
        else {
          setValue(input, city);
          filled.push("City");
        }
      }
    }

    // 3) Phone calling code — the number input cannot change its own +CC prefix.
    const parts = phoneParts(profile.phone);
    const phoneInput = allElements(".PhoneInput input").find(isVisible);
    if (phoneInput && parts?.cc) {
      const typed = phoneInput.value.replace(/\D/g, "");
      if (typed.length <= 3 && typed !== parts.cc) {
        const wrapper = phoneInput.closest(".PhoneInput");
        const dropdown = wrapper?.querySelector("[data-component-name='Dropdown']");
        if (!dropdown) {
          skipped.push({ label: "Phone", reason: `calling code +${parts.cc} could not be selected` });
        } else {
          const ending = new RegExp(`\\+${parts.cc}$`);
          const chosen = await selectDropdownOption(rootOf(dropdown), {
            search: `+${parts.cc}`,
            match: (label) => ending.test(label.trim()),
          });
          if (chosen) {
            setValue(phoneInput, `+${parts.cc}${parts.national}`);
            filled.push(`Phone: ${chosen}`);
          } else {
            skipped.push({ label: "Phone", reason: `no calling code option for +${parts.cc}` });
          }
        }
      }
    }
    return { filled, skipped };
  },
});

// ---- Entry points for chrome.scripting (side panel, keyboard shortcut and context menu) ---
globalThis.__odradekFill = async (message = {}) => {
  // Tiny embedded frames are trackers or widgets, not application forms: never hand them personal data.
  if (window !== window.top && (window.innerWidth < 200 || window.innerHeight < 100)) return null;
  try {
    const result = await fill(message.profile || {}, message.fields || [], {
      phoneFormat: message.phoneFormat, educations: message.educations,
    });
    return { ...result, host: location.hostname };
  } catch (error) {
    return { filled: [], skipped: [{ label: "page", reason: error.message || "fill failed" }], resumeInputs: 0, host: location.hostname };
  }
};

globalThis.__odradekAttachResume = (message) => {
  try {
    return attachResume(message);
  } catch (error) {
    return { attached: false, reason: error.message || "could not attach the resume" };
  }
};

const TOAST_MS = 7000;
let toastHost = null;
let toastTimer = null;

// Feedback on the page itself, for fills started while the side panel is closed.
globalThis.__odradekToast = (text, tone = "ok") => {
  if (window !== window.top) return;
  clearTimeout(toastTimer);
  toastHost?.remove();
  const host = document.createElement("div");
  toastHost = host;
  Object.assign(host.style, {
    position: "fixed", zIndex: "2147483647", right: "16px", bottom: "16px", width: "min(340px, calc(100vw - 32px))",
  });
  const shadow = host.attachShadow({ mode: "closed" });
  shadow.innerHTML = `
    <style>
      :host { all: initial; display: block; }
      .card { padding: 10px 12px; border: 1px solid #39393f; border-left: 3px solid #30a46c; border-radius: 9px; background: #111114; color: #ededf0; box-shadow: 0 8px 28px #000b; font: 12px/1.45 ui-sans-serif, sans-serif; cursor: pointer; }
      .card.error { border-left-color: #e5484d; }
      .title { margin-bottom: 3px; font-weight: 700; }
    </style>
    <div class="card" role="status" title="Click to dismiss"><div class="title">Odradek Autofill</div><div class="text"></div></div>`;
  const card = shadow.querySelector(".card");
  card.classList.toggle("error", tone === "error");
  shadow.querySelector(".text").textContent = text;
  card.addEventListener("click", () => host.remove());
  document.documentElement.appendChild(host);
  toastTimer = setTimeout(() => host.remove(), TOAST_MS);
};

let pickerCleanup = null;

function startElementPicker() {
  if (window !== window.top) return;
  pickerCleanup?.();
  const overlay = document.createElement("div");
  Object.assign(overlay.style, {
    position: "fixed", zIndex: "2147483647", pointerEvents: "none", display: "none",
    border: "2px solid #e5484d", background: "rgba(229,72,77,.12)",
    boxShadow: "0 0 0 1px rgba(255,255,255,.8), 0 0 0 99999px rgba(0,0,0,.12)",
  });
  document.documentElement.appendChild(overlay);
  const preview = document.createElement("div");
  Object.assign(preview.style, {
    position: "fixed", zIndex: "2147483647", display: "none", pointerEvents: "none",
    width: "min(360px, calc(100vw - 20px))",
  });
  const previewShadow = preview.attachShadow({ mode: "closed" });
  previewShadow.innerHTML = `
    <style>
      :host { all: initial; display: block; }
      .card { width: 100%; max-height: 180px; overflow: hidden; border: 1px solid #e5484d; border-radius: 9px; background: #111114; color: #ededf0; box-shadow: 0 8px 28px #000b; font: 12px/1.4 ui-sans-serif, sans-serif; }
      .title { padding: 6px 9px; border-bottom: 1px solid #39393f; color: #ff858a; font-weight: 700; }
      pre { max-height: 136px; overflow: auto; margin: 0; padding: 7px 9px; color: #e2e2e7; white-space: pre-wrap; overflow-wrap: anywhere; font: 10px/1.4 ui-monospace, Consolas, monospace; }
      pre::-webkit-scrollbar { width: 7px; }
      pre::-webkit-scrollbar-thumb { border-radius: 8px; background: #55555d; }
    </style>
    <div class="card"><div class="title"></div><pre></pre></div>`;
  const previewTitle = previewShadow.querySelector(".title");
  const previewHtml = previewShadow.querySelector("pre");
  document.documentElement.appendChild(preview);
  let hovered = null;
  const previousCursor = document.documentElement.style.cursor;
  document.documentElement.style.cursor = "crosshair";

  const clean = () => {
    document.removeEventListener("mousemove", onMove, true);
    document.removeEventListener("click", onClick, true);
    document.removeEventListener("contextmenu", onContext, true);
    document.removeEventListener("keydown", onKey, true);
    document.documentElement.style.cursor = previousCursor;
    overlay.remove();
    preview.remove();
    pickerCleanup = null;
  };
  const cancel = () => {
    clean();
    chrome.runtime.sendMessage({ type: "ELEMENT_PICKER_CANCELLED" }).catch(() => {});
  };
  const onMove = (event) => {
    const target = event.target;
    if (!(target instanceof Element) || target === overlay) return;
    if (target !== hovered) {
      hovered = target;
      const rect = target.getBoundingClientRect();
      Object.assign(overlay.style, {
        display: "block", left: `${rect.left}px`, top: `${rect.top}px`,
        width: `${rect.width}px`, height: `${rect.height}px`,
      });
      previewTitle.textContent = `<${target.tagName.toLowerCase()}> innerHTML`;
      const html = target.innerHTML;
      previewHtml.textContent = html.slice(0, 6000) || "(empty innerHTML)";
      if (html.length > 6000) previewHtml.textContent += "\n… (preview shortened)";
      chrome.runtime.sendMessage({
        type: "ELEMENT_PICKER_HOVER", tagName: target.tagName.toLowerCase(),
      }).catch(() => {});
    }
    preview.style.display = "block";
    const previewRect = preview.getBoundingClientRect();
    const left = Math.max(8, Math.min(event.clientX + 14, window.innerWidth - previewRect.width - 8));
    let top = event.clientY - previewRect.height - 14;
    if (top < 8) top = event.clientY + 18;
    top = Math.max(8, Math.min(top, window.innerHeight - previewRect.height - 8));
    preview.style.left = `${left}px`;
    preview.style.top = `${top}px`;
  };
  const onClick = (event) => {
    if (event.button !== 0) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    const target = event.target instanceof Element ? event.target : hovered;
    if (!target) return;
    const html = target.innerHTML;
    clean();
    chrome.runtime.sendMessage({ type: "ELEMENT_SELECTED", html, tagName: target.tagName.toLowerCase() }).catch(() => {});
  };
  const onContext = (event) => {
    event.preventDefault();
    event.stopImmediatePropagation();
    cancel();
  };
  const onKey = (event) => {
    if (event.key === "Escape") {
      event.preventDefault();
      cancel();
    }
  };
  pickerCleanup = clean;
  document.addEventListener("mousemove", onMove, true);
  document.addEventListener("click", onClick, true);
  document.addEventListener("contextmenu", onContext, true);
  document.addEventListener("keydown", onKey, true);
}

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (msg.type === "GET_PAGE_URL") {
    sendResponse({ url: location.href });
    return;
  }
  if (msg.type === "START_ELEMENT_PICKER") startElementPicker();
});
}
