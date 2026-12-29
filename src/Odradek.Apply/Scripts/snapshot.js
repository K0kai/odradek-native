// Odradek: what the application agent sees of a page. Installed once per document as window.__odr; every visible control
// gets a stable data-odr-id ("f<frame>e<n>") that the C# side uses as its locator. Radio groups are one element with options.
(() => {
  if (window.__odr) return;
  let counter = 0;
  const clean = (text) => String(text || "").replace(/[\u200b-\u200d\ufeff]/g, "").replace(/\s+/g, " ").trim();
  const roots = () => {
    const list = [document];
    for (let i = 0; i < list.length; i++) {
      for (const el of list[i].querySelectorAll("*")) if (el.shadowRoot) list.push(el.shadowRoot);
    }
    return list;
  };
  const all = (selector) => roots().flatMap((root) => [...root.querySelectorAll(selector)]);
  const visible = (el) => {
    if (!el || !el.getClientRects().length) return false;
    const style = getComputedStyle(el);
    return style.visibility !== "hidden" && style.display !== "none" && Number(style.opacity || 1) > 0.05;
  };
  const byDomId = (el, id) => (el.getRootNode()?.getElementById?.(id)) || document.getElementById(id);
  const idFor = (el, frame) => {
    if (!el.dataset.odrId) el.dataset.odrId = `f${frame}e${++counter}`;
    return el.dataset.odrId;
  };

  // Short text right before the control (label without "for", Vuetify, divs styled as labels).
  function nearbyText(el) {
    let node = el;
    const mine = (el.matches(CONTROLS) ? 1 : 0) + fields(el);
    // Vuetify: <label> sem "for" num bloco antes do campo, que fica 5 níveis abaixo dele (v-input > control > field > field__field > input).
    // Além dos 4 primeiros níveis só se sobe enquanto o bloco não tem outro campo: o texto de um bloco com outro campo é dele.
    for (let depth = 0; depth < 7 && node; depth++) {
      if (depth >= 4 && fields(node) > mine) break;
      let sibling = node.previousElementSibling;
      for (let hops = 0; sibling && hops < 3; hops++, sibling = sibling.previousElementSibling) {
        const text = clean(sibling.innerText || sibling.textContent);
        // Um título de pergunta pode ser longo (Gupy: "14. Você, ou algum parente seu (...) presta serviços à Vivo?", 328 caracteres):
        // com o limite do texto solto ele era pulado e a pergunta ficava com o título da página.
        const limit = sibling.matches("h1, h2, h3, h4, h5, h6, legend, [role='heading']") ? 600 : 250;
        if (text && text.length <= limit && !sibling.querySelector("input, select, textarea")) return text;
      }
      node = node.parentElement;
      const own = node ? clean([...node.childNodes].filter((n) => n.nodeType === 3).map((n) => n.textContent).join(" ")) : "";
      if (own && own.length <= 250) return own;
    }
    return "";
  }

  function labelOf(el) {
    const parts = [];
    const aria = el.getAttribute("aria-label");
    if (aria) parts.push(aria);
    const labelledBy = el.getAttribute("aria-labelledby");
    if (labelledBy) parts.push(labelledBy.split(/\s+/).map((id) => byDomId(el, id)?.innerText || "").join(" "));
    if (el.labels && el.labels.length) parts.push([...el.labels].map((label) => label.innerText).join(" "));
    else if (el.closest("label")) parts.push(el.closest("label").innerText);
    // Caixa/rádio com <label for> vazio (LinkedIn): o texto da opção está no bloco dela, não antes dela.
    if (!clean(parts.join(" ")) && el.matches("input[type='checkbox'], input[type='radio']")) parts.push(optionLabel(el));
    if (!clean(parts.join(" "))) parts.push(nearbyText(el));
    const placeholder = el.getAttribute("placeholder");
    if (placeholder && !clean(parts.join(" ")).includes(clean(placeholder))) parts.push(clean(parts.join(" ")) ? `(${placeholder})` : placeholder);
    if (!clean(parts.join(" "))) parts.push(el.getAttribute("name") || el.id || el.getAttribute("title") || "");
    // aria-label e <label> costumam repetir o mesmo texto: cada pedaço entra uma vez só.
    const unique = [];
    for (const part of parts.map(clean).filter(Boolean)) {
      const folded = part.toLowerCase();
      if (unique.some((kept) => kept.toLowerCase().includes(folded))) continue;
      for (let i = unique.length - 1; i >= 0; i--) if (folded.includes(unique[i].toLowerCase())) unique.splice(i, 1);
      unique.push(part);
    }
    return unique.join(" ").slice(0, 600);
  }

  // Frases de recusa de um campo. Estreitas de propósito: um texto de ajuda ("Informe seu nome") não é erro.
  const ERROR_PHRASE = /^((valor|resposta|formato|n[uú]mero|e-?mail|telefone|data|url) inv[aá]lid|inv[aá]lid|(insira|informe|digite) um (n[uú]mero|valor v[aá]lido)|(insira|informe|digite) uma resposta v[aá]lida|(este )?campo [eé] obrigat[oó]rio|(selecione|escolha) (uma|um) [^.]{0,40}da lista|(selecione|escolha|choose|select) (uma|um|an?|one) (op[cç][aã]o|option) (para continuar|to continue)|(please )?(select|choose) (a|an) [^.]{0,40}from the list|(please )?enter a (valid|whole|decimal|number)|please (enter|select|provide) a valid|this field is required|(n[aã]o )?(deve|pode) (ser maior|ter mais|exceder|passar)[^.]{0,30}\d+ caracteres|(deve|pode) ter (no )?m[aá]ximo[^.]{0,20}\d+ caracteres|m[aá]ximo (de )?\d+ caracteres (permitidos|excedido)|(must|should|cannot|can't) (be (no more|at most|less|shorter)|exceed|have more)[^.]{0,30}\d+ characters|(is )?too long)/i;
  const CONTROLS = "input:not([type='hidden']), select, textarea";
  // Quantos campos há dentro de um bloco. O campo de texto que cresce sozinho (Vuetify) traz um irmão aria-hidden só para medir a altura: não é outro campo.
  const fields = (root) => [...root.querySelectorAll(CONTROLS)].filter((c) => c.getAttribute("aria-hidden") !== "true").length;

  // A mensagem de erro sem classe nem aria que a identifique (o LinkedIn usa classes embaralhadas): vale o texto logo abaixo
  // do campo, até aparecer o próximo campo.
  function errorBelow(el) {
    for (let node = el, depth = 0; node && depth < 5; depth++, node = node.parentElement) {
      if (node !== el && fields(node) > 1) break;
      for (let sibling = node.nextElementSibling; sibling; sibling = sibling.nextElementSibling) {
        if (sibling.matches(CONTROLS) || sibling.querySelector(CONTROLS)) break;
        if (!visible(sibling)) continue;
        const line = String(sibling.innerText || "").split("\n").map(clean).find((text) => text.length < 200 && ERROR_PHRASE.test(text));
        if (line) return line;
      }
    }
    return "";
  }

  // O erro de um grupo de opções ("Escolha uma opção para continuar.", Indeed): a mensagem fica depois da última opção, não ao lado da primeira,
  // e errorOf/errorBelow do primeiro botão só olham até o bloco que tem mais de um campo (o próprio grupo).
  function groupError(radios) {
    const own = errorOf(radios[0]);
    if (own) return own;
    let host = radios[0].parentElement;
    while (host && !radios.every((radio) => host.contains(radio))) host = host.parentElement;
    if (!host) return "";
    // Dentro do bloco da pergunta, só quando ele guarda este grupo e mais nada (senão o erro seria de outra pergunta).
    if (fields(host) <= radios.length) {
      for (const node of host.querySelectorAll("*")) {
        if (node.querySelector(CONTROLS) || node.matches("label, legend, button, option") || !visible(node)) continue;
        const line = String(node.innerText || "").split("\n").map(clean).find((text) => text.length < 200 && ERROR_PHRASE.test(text));
        if (line) return line;
      }
    }
    return errorBelow(host);
  }

  // A classe que diz "erro": um nome como "field-error" ou "is-invalid". Utilitários do Tailwind/shadcn ("data-[invalid=true]:text-destructive",
  // "aria-invalid:border-red") só descrevem como o campo ficaria se tivesse erro, e estão em todos os campos do formulário.
  const errorClass = (el) => [...el.classList].some((name) => /error|invalid/i.test(name) && !/[:\[\]]/.test(name));

  const isSummary = (node) => node.matches("a, button") || Boolean(node.querySelector("li, a, button"));
  const MISSING = /required|missing|obrigat|preench|obligatori|erforderlich/i;

  // O que o resumo de recusa nomeia é obrigatório, mesmo sem marca no campo: há sites que só dizem quais são depois do envio.
  function requireNamed(elements) {
    const named = all("[class], [role='alert']")
      .filter((node) => (node.matches("[role='alert']") || errorClass(node)) && isSummary(node) && !node.querySelector(CONTROLS) && visible(node))
      .flatMap((node) => String(node.innerText || "").split("\n"))
      .map((line) => fold(clean(line)).replace(/[.!\s]+$/, ""))
      .filter(Boolean);
    if (!named.some((line) => MISSING.test(line))) return;
    const bare = (text) => fold(text).replace(/\([^()]*\.\.\.\)/g, "").replace(/\[[^\]]*\]/g, "").replace(/[*\s]+$/, "").trim();
    const names = (question) => question.length > 1 && named.some((line) => line === question || line.endsWith(`: ${question}`)
      || line.startsWith(`${question}:`) || (line.startsWith(`${question} `) && MISSING.test(line.slice(question.length))));
    for (const element of elements) {
      if (element.kind === "button" || element.kind === "link") continue;
      const cut = element.kind === "checkbox" ? element.label.lastIndexOf(" — ") : -1;
      if (cut < 0) { if (names(bare(element.label))) element.required = true; continue; }
      const question = element.label.slice(0, cut);
      if (!/\*\s*$/.test(question) && names(bare(question))) element.label = `${question} *${element.label.slice(cut)}`;
    }
  }

  function errorOf(el) {
    const ids = [el.getAttribute("aria-errormessage"), el.getAttribute("aria-invalid") === "true" ? el.getAttribute("aria-describedby") : ""].filter(Boolean).join(" ");
    const texts = ids.split(/\s+/).filter(Boolean).map((id) => clean(byDomId(el, id)?.innerText)).filter(Boolean);
    let node = el.parentElement;
    for (let depth = 0; depth < 3 && node && !texts.length; depth++, node = node.parentElement) {
      for (const candidate of node.querySelectorAll("[class], [role='alert']")) {
        if (!candidate.matches("[role='alert']") && !errorClass(candidate)) continue;
        // Uma mensagem de erro não tem campos dentro: o bloco de outro campo não é o erro deste.
        // O rótulo do campo costuma ganhar a classe de erro quando ele é recusado ("error--text"), mas a mensagem é outro elemento.
        if (candidate.contains(el) || candidate.matches("label, legend") || candidate.querySelector(CONTROLS) || !visible(candidate)) continue;
        // O resumo do formulário ("corrija: campo X, campo Y") fica acima de vários campos e não é o erro de nenhum deles.
        if (isSummary(candidate) && fields(node) > 1) continue;
        const text = clean(candidate.innerText);
        if (text && text.length < 200) { texts.push(text); break; }
      }
    }
    // Vuetify: a mensagem fica em v-input__details, irmã do controle; no textarea o v-input está além dos níveis acima (vaga 2897).
    if (!texts.length) {
      const input = el.closest(".v-input--error");
      // A Quickin troca os detalhes do Vuetify por um bloco próprio ("text-error") logo depois do v-input.
      const after = input?.nextElementSibling;
      const message = input?.querySelector(".v-input__details .v-messages__message")
        || (after && errorClass(after) && !after.querySelector(CONTROLS) ? after : null);
      if (message && visible(message)) texts.push(clean(message.innerText));
    }
    if (!texts.length && el.matches("input, select, textarea, [role='combobox'], [aria-haspopup='listbox']")) texts.push(errorBelow(el));
    return texts.join(" ").slice(0, 200);
  }

  // O asterisco pode ser só desenhado por CSS: a classe do rótulo é o que diz que o campo é obrigatório (Ashby).
  // Texto fixo desenhado colado ao campo, fora do valor dele ("www.linkedin.com/in/", "R$"): o que se digita vem depois dele.
  function prefixOf(el) {
    for (let node = el.parentElement, depth = 0; node && depth < 3; depth++, node = node.parentElement) {
      if (node.querySelectorAll(CONTROLS).length > 1) break;
      for (const candidate of node.querySelectorAll("[class*='prefix' i], [class*='prepend' i], .input-group-text")) {
        if (candidate.contains(el) || !visible(candidate)) continue;
        const text = clean(candidate.innerText);
        if (text && text.length <= 40) return text;
      }
    }
    return "";
  }

  const markedRequired = (label) => /(^|[\s_-])required([\s_-]|$)/i.test(label?.getAttribute("class") || "");
  const required = (el, label) => Boolean(el.required || el.getAttribute("aria-required") === "true" || /\*\s*$|\*\s*\(|\*\s*(obrigat[óo]rio|required)\s*$/i.test(label)
    || [...(el.labels?.length ? el.labels : headingLabels([el]))].some(requiredLabel));
  // O enunciado marcado: pela classe, por um filho com ela, ou pelo asterisco desenhado só no CSS.
  const requiredLabel = (label) => markedRequired(label) || [...label.querySelectorAll("[class*='required' i]")].some(markedRequired)
    || ["::before", "::after"].some((side) => getComputedStyle(label, side).content.includes("*"));
  // O enunciado que não está ligado ao campo (Ashby: "for" sem id igual; grupo de rádios sob um <label>): o único label ou legend do menor
  // bloco que só tem estes campos.
  function headingLabels(controls) {
    for (let node = controls[0].parentElement, depth = 0; node && depth < 5; depth++, node = node.parentElement) {
      if ([...node.querySelectorAll(CONTROLS)].some((other) => !controls.includes(other))) break;
      if (!controls.every((control) => node.contains(control))) continue;
      const heads = [...node.querySelectorAll("label, legend")].filter((head) => !controls.some((control) => head.control === control || head.contains(control)));
      if (heads.length) return heads.length === 1 ? heads : [];
    }
    return [];
  }

  // The question of a radio group: legend, radiogroup name, or the text of the smallest box around all its radios.
  function groupQuestion(radios) {
    const first = radios[0];
    const fieldset = first.closest("fieldset");
    const legend = fieldset?.querySelector("legend");
    // Um fieldset com outros grupos de rádio é uma seção ("3. Questions", Pinpoint): a legenda dela não é a pergunta de nenhum.
    let section = first.matches("input[type='radio'], [role='radio']") && fieldset
      && [...fieldset.querySelectorAll("input[type='radio'], [role='radio']")].some((other) => !radios.includes(other));
    // O formulário inteiro dentro de um fieldset ("Application Questions", Greenhouse) com as caixas de uma pergunta no meio: a legenda é a da
    // seção. Com campos de outras perguntas fora do bloco das caixas, ela não é a pergunta delas.
    if (!section && fieldset && first.matches("input[type='checkbox'], [role='checkbox']")) {
      let own = first.parentElement;
      while (own && own !== fieldset && !radios.every((radio) => own.contains(radio))) own = own.parentElement;
      section = [...fieldset.querySelectorAll(CONTROLS)].some((other) => !radios.includes(other) && !validationProxy(other) && !(own && own !== fieldset && own.contains(other)));
    }
    if (legend && !section) return clean(legend.innerText);
    const group = first.closest("[role='radiogroup']");
    if (group) {
      const name = group.getAttribute("aria-label") || (group.getAttribute("aria-labelledby") || "").split(/\s+/).map((id) => byDomId(group, id)?.innerText || "").join(" ");
      if (clean(name)) return clean(name);
    }
    let box = first.parentElement;
    while (box && !radios.every((radio) => box.contains(radio))) box = box.parentElement;
    // O texto visível de cada opção também sai: sem <label> ligado, optionLabel pode não achar o "Não" que aparece ao lado do botão,
    // e ele virava a pergunta.
    // Só o bloco que embrulha esta opção e nenhuma outra: um bloco com outras opções (ou a pergunta junto) não é o texto da opção.
    const alone = (node) => node && node.querySelectorAll("input, [role='radio'], [role='checkbox']").length === 1 ? node.innerText : "";
    const optionText = new Set(radios.flatMap((radio) => [optionLabel(radio), radio.closest("label")?.innerText, alone(radio.parentElement),
      alone(radio.parentElement?.parentElement)].map(clean).filter(Boolean)));
    const optionFolds = new Set([...optionText].map(fold));
    for (let depth = 0; box && depth < 3; depth++, box = box.parentElement) {
      const lines = clean(box.innerText).length ? box.innerText.split("\n").map(clean).filter((line) => line && !optionText.has(line) && !optionFolds.has(fold(line))) : [];
      if (lines.length) return lines[0].slice(0, 300);
      const before = nearbyText(box);
      if (before) return before;
    }
    return first.getAttribute("name") || "";
  }

  // O mesmo aria-label em todas as opções do grupo é a pergunta (LinkedIn: "Está de acordo…?" em cada Sim/Não), não o nome de cada opção:
  // com ele as opções saíam iguais à pergunta e o usuário recebia a pergunta repetida no lugar de Sim e Não.
  function sameAriaOnSiblings(el, aria) {
    if (!el.name || !el.matches("input[type='radio']")) return false;
    const siblings = [...el.getRootNode().querySelectorAll("input[type='radio']")].filter((radio) => radio.name === el.name);
    return siblings.length > 1 && siblings.every((radio) => clean(radio.getAttribute("aria-label")) === clean(aria));
  }

  function optionLabel(el) {
    // Um <label for> vazio é só a caixinha desenhada (LinkedIn: o texto da opção é um <p> ao lado): não é o rótulo, segue procurando.
    const linked = el.labels && el.labels.length ? clean([...el.labels].map((label) => label.innerText).join(" ")) : "";
    if (linked) return linked;
    const aria = el.getAttribute("aria-label");
    if (aria && !sameAriaOnSiblings(el, aria)) return clean(aria);
    if (clean(el.closest("label")?.innerText)) return clean(el.closest("label").innerText);
    if (el.getAttribute("role") === "radio") return clean(el.innerText);
    const next = el.nextElementSibling;
    if (clean(next?.innerText)) return clean(next.innerText);
    // Sem rótulo ligado (o Gupy põe o botão num <span> e o texto no irmão dele): vale o texto do bloco que embrulha só esta opção.
    for (let node = el.parentElement, depth = 0; node && depth < 3; depth++, node = node.parentElement) {
      if (node.querySelectorAll("input, select, textarea, [role='radio'], [role='checkbox']").length > 1) break;
      const text = clean(node.innerText);
      if (text && text.length <= 200) return text;
    }
    return clean(["on", "true", "false"].includes(el.value) ? "" : el.value || "");
  }

  // O menor bloco acima do elemento que tem mais de um controle do mesmo tipo (as opções irmãs da mesma pergunta).
  function sharedBox(el, selector, levels = 6) {
    for (let node = el.parentElement, depth = 0; node && depth < levels; depth++, node = node.parentElement) {
      if (node.querySelectorAll(selector).length > 1) return node;
    }
    return null;
  }

  // Caixa de uma pergunta de várias escolhas ("Disponibilidade: Remota / Presencial / Híbrida"): o rótulo dela é só a opção, e quem
  // responde precisa da pergunta. Vai como "pergunta — opção". Bloco grande demais (o formulário inteiro) não conta como pergunta.
  const BOXES = "input[type='checkbox'], [role='checkbox']";
  // O menor bloco acima da caixa que tem outras caixas e nenhum outro tipo de campo (com outros campos junto ele é o formulário).
  // Caixas dentro de um <fieldset> (ou role=group) são opções declaradas da mesma pergunta: valem opções longas ("Sim, tenho interesse e
  // disponibilidade para trabalhar em Belo Horizonte/MG") e listas grandes (o LinkedIn manda 115 cursos). Fora dele, só o padrão curto.
  // O Greenhouse desenha as opções numa <div class="checkbox-group-container"> (sem fieldset) e guarda a validação num <input> de texto escondido.
  const declaredGroup = (el) => el.closest("fieldset, [role='group'], [class*='checkbox-group' i]");

  // Campo de texto escondido (visually-hidden, aria-hidden, fora da ordem de tabulação) ao lado de um grupo de caixas: o rótulo da pergunta
  // aponta para ele ("for=question_1[]_validation"), mas ninguém digita ali; lido como campo, a pergunta virava um texto livre sem opções.
  const validationProxy = (el) => el.matches("input:not([type]), input[type='text']") && el.getAttribute("aria-hidden") === "true" && el.getAttribute("tabindex") === "-1"
    && /(^|[\s_-])(visually-hidden|sr-only|screen-reader)([\s_-]|$)/i.test(el.getAttribute("class") || "");

  // Campo armadilha contra robôs (Jobbol: rótulo ".", fora do teclado e do leitor de tela): quem escreve nele é marcado como robô.
  const trapField = (el) => el.matches("input:not([type]), input[type='text'], input[type='email'], input[type='tel'], input[type='url'], textarea")
    && el.getAttribute("tabindex") === "-1" && Boolean(el.closest("[aria-hidden='true']"));

  function checkboxBlock(el) {
    const box = sharedBox(el, BOXES, 4);
    const maxText = declaredGroup(el) ? 20000 : 1500;
    if (!box || clean(box.innerText).length > maxText) return null;
    if ([...box.querySelectorAll("input:not([type='checkbox']):not([type='hidden']), select, textarea, [role='radio']")].some((other) => !validationProxy(other))) return null;
    return box;
  }

  let blockQuestions = new Map(); // bloco → pergunta, refeito a cada snapshot (uma lista de 115 caixas não refaz a busca 115 vezes)

  function checkboxQuestion(el, label) {
    const declared = Boolean(declaredGroup(el));
    if (!label || label.length > (declared ? 200 : 40)) return label;
    const box = checkboxBlock(el);
    if (!box) return label;
    if (!blockQuestions.has(box)) {
      const boxes = [...box.querySelectorAll(BOXES)];
      let question = boxes.length < 2 || boxes.length > (declared ? MAX_OPTIONS : 12) ? "" : groupQuestion(boxes);
      // Obrigatória só pela classe ou pelo CSS do enunciado (Ashby): o asterisco vai no texto, que é onde o grupo de caixas é lido.
      if (question && !/\*\s*$/.test(question) && headingLabels(boxes).some(requiredLabel)) question += " *";
      blockQuestions.set(box, question);
    }
    const question = blockQuestions.get(box);
    if (!question || question.length > 300 || fold(question) === fold(label)) return label;
    return `${question} — ${label}`;
  }

  function radioGroups(frame) {
    const groups = new Map();
    for (const radio of all("input[type='radio'], [role='radio']")) {
      const native = radio.matches("input");
      const host = native ? radio : radio;
      if (!visible(host) && !(native && visible(radio.closest("label") || radio.parentElement))) continue;
      // Rádio sem name (o Gupy) não tem com quem se juntar pelo nome: cada um virava uma "pergunta" com uma opção só. Junta pelo bloco
      // que tem os irmãos.
      const key = native
        ? (radio.name ? `name:${radio.name}` : `box:${idFor(radio.closest("[role='radiogroup'], fieldset") || sharedBox(radio, "input[type='radio']") || radio, frame)}`)
        : `group:${idFor(radio.closest("[role='radiogroup']") || radio.parentElement, frame)}`;
      if (!groups.has(key)) groups.set(key, []);
      groups.get(key).push(radio);
    }
    return [...groups.values()];
  }

  const isChecked = (el) => el.matches("input") ? el.checked : el.getAttribute("aria-checked") === "true";

  const fold = (text) => clean(text).toLowerCase().normalize("NFD").replace(/[̀-ͯ]/g, "");

  // A janela/diálogo que está por cima da página (a candidatura em etapas costuma ser um modal). Só conta a que toma a tela:
  // um balãozinho de chat no canto não pode esconder a página inteira do agente.
  function activeDialog() {
    const viewport = (window.innerWidth || 1) * (window.innerHeight || 1);
    let best = null;
    let bestArea = 0;
    for (const el of all("[role='dialog'], [role='alertdialog'], dialog[open]")) {
      if (!visible(el)) continue;
      if (!el.querySelector("button, a[href], input, select, textarea, [role='button']")) continue; // janela sem controle não é uma janela para agir
      if (el.matches("dialog[open]")) return el;
      const rect = el.getBoundingClientRect();
      const area = Math.max(0, rect.width) * Math.max(0, rect.height);
      if (el.getAttribute("aria-modal") !== "true" && area < viewport * 0.15) continue;
      if (area > bestArea) { bestArea = area; best = el; }
    }
    return best || coverPanel();
  }

  // Botões que são um <div>/<span> com clique (sem button, link nem papel): só o cursor de mãozinha os entrega. Vale o mais externo
  // (os filhos herdam o cursor), e só dentro de uma janela: na página toda, quase tudo teria mãozinha.
  function pointerItems(root) {
    const out = [];
    for (const el of root.querySelectorAll("div, span, li, p, label")) {
      if (out.length >= 15) break;
      if (el.matches("button, a, input, select, textarea, [role='button'], [role='link']") || el.querySelector("button, a[href], input, select, textarea, [role='button']")) continue;
      if (getComputedStyle(el).cursor !== "pointer" || (el.parentElement && getComputedStyle(el.parentElement).cursor === "pointer")) continue;
      const text = clean(el.innerText);
      if (text && text.length <= 60 && visible(el)) out.push(el);
    }
    return out;
  }

  // Tela cheia sem papel de janela (as perguntas da empresa na Inhire): um bloco fixo que cobre a tela e tapa campos da página. Sem
  // nada tapado não vale (um contêiner fixo do próprio aplicativo não é uma janela).
  function coverPanel() {
    const width = window.innerWidth || 0;
    const height = window.innerHeight || 0;
    for (let node = document.elementFromPoint(width / 2, height / 2); node && node !== document.body && node !== document.documentElement; node = node.parentElement) {
      if (getComputedStyle(node).position !== "fixed") continue;
      const rect = node.getBoundingClientRect();
      if (rect.width * rect.height < width * height * 0.5) continue;
      if (!node.querySelector("button, a[href], input, select, textarea, [role='button']") && !pointerItems(node).length) continue;
      const blocked = all("input, select, textarea, button, a[href]").some((el) => !node.contains(el) && visible(el) && occluded(el));
      if (blocked) return node;
    }
    return null;
  }

  function dialogTitle(dialog) {
    // Nunca vazio: sem título, o app entendia que não havia janela. A da Sólides ("Vaga afirmativa") usa <h5>.
    const labelledBy = (dialog.getAttribute("aria-labelledby") || "").split(/\s+/).filter(Boolean).map((id) => byDomId(dialog, id)?.innerText).join(" ");
    const heading = dialog.querySelector("h1, h2, h3, [role='heading'], legend") || dialog.querySelector("h4, h5, h6");
    const firstLine = (dialog.innerText || "").split("\n").map(clean).find(Boolean);
    return (clean(labelledBy) || clean(heading?.innerText) || clean(dialog.getAttribute("aria-label")) || firstLine || "janela sem título").slice(0, 120);
  }

  // O elemento está coberto por outro no ponto do meio? Então clicar nele (ou marcá-lo) não faz nada: o clique morre na sobreposição.
  // Elementos fora da tela ficam de fora: o Playwright rola até eles e só então dá para julgar.
  function occluded(el) {
    try {
      const rect = el.getBoundingClientRect();
      if (!rect.width || !rect.height) return false;
      const cx = rect.left + rect.width / 2;
      const cy = rect.top + rect.height / 2;
      if (cx < 0 || cy < 0 || cx > (window.innerWidth || 0) || cy > (window.innerHeight || 0)) return false;
      let top = document.elementFromPoint(cx, cy);
      while (top && top.shadowRoot) {
        const inner = top.shadowRoot.elementFromPoint(cx, cy);
        if (!inner || inner === top) break;
        top = inner;
      }
      if (!top) return false;
      // O desenho do próprio controle (o círculo do rádio da Sólides fica num <div> irmão, dentro do mesmo rótulo) não o cobre.
      return !(top === el || el.contains(top) || top.contains(el) || [...(el.labels || [])].some((label) => label.contains(top)));
    } catch { return false; }
  }

  const MAX_OPTIONS = 300; // uma lista de países passa de 240; cortada, o país do candidato ficaria de fora

  // react-dropdown-select (Inhire e outros): a caixa é um <div> sem papel nenhum, e o <input> dentro dela é transparente.
  const isDropdownHost = (el) => el.matches(".react-dropdown-select");
  const isCombobox = (el) => isPromptInput(el) || el.getAttribute("role") === "combobox" || el.getAttribute("aria-autocomplete") === "list" || el.getAttribute("aria-haspopup") === "listbox" || isDropdownHost(el)
    || Boolean(comboHost(el));

  // O papel "combobox" está no envoltório e o campo de texto é um <input> dentro dele (Vuetify, ARIA 1.1): o envoltório é o dono da
  // lista (aria-owns) e das mensagens; o <input> é o que recebe o texto.
  function comboHost(el) {
    const host = el.matches("input") ? el.closest("[role='combobox']") : null;
    return host && host !== el && hasTextInput(host) ? host : null;
  }
  // Um <input> encolhido (largura de uns poucos pixels até receber o foco) não é um alvo de clique: nesse caso o envoltório é o controle.
  const hasTextInput = (host) => [...host.querySelectorAll("input")].some((input) => !["hidden", "checkbox", "radio", "file", "button", "submit"].includes((input.getAttribute("type") || "").toLowerCase())
    && visible(input) && input.getBoundingClientRect().width >= 20 && input.getBoundingClientRect().height >= 10);

  // O rótulo dessa caixa está num <label for> que aponta para o envoltório dela, não para ela (o aria-label dela é "Dropdown select").
  function dropdownLabel(el) {
    for (let node = el.parentElement, depth = 0; node && depth < 4; depth++, node = node.parentElement) {
      if (!node.id) continue;
      const label = document.querySelector(`label[for="${CSS.escape(node.id)}"]`);
      if (label) return clean(label.innerText);
    }
    return "";
  }

  // Sem escolha, a caixa desenha o texto de exemplo ("Selecione o país"): isso não é um valor.
  function dropdownValue(el) {
    const text = clean((el.querySelector(".react-dropdown-select-content") || el).innerText);
    const holders = [el.getAttribute("placeholder"), el.parentElement?.closest("[placeholder]")?.getAttribute("placeholder")].map(clean).filter(Boolean);
    return holders.includes(text) ? "" : text;
  }

  // A caixa que se vê em volta do campo de uma lista personalizada. No react-select o <input> fica transparente depois da
  // escolha e o valor é desenhado ao lado dele: sem olhar a caixa, a lista preenchida sumia da página para o agente.
  function comboShell(el) {
    if (!el.matches("input")) return el;
    return el.closest("[class*='select__control' i], [class*='select-shell' i], [class*='-control' i], [class*='select-selector' i]") || el;
  }

  const CHOSEN = "[class*='single-value' i], [class*='singleValue' i], [class*='multi-value__label' i], [class*='multiValue' i] > :first-child, [class*='selection-item' i], [class*='chip__content' i]";

  // "Selecione uma opção" desenhado na caixa de uma lista é o texto de exemplo, não uma escolha (Indeed: a pergunta parecia respondida e a IA
  // ouvia "já está preenchido" em vez de escolher).
  const PLACEHOLDER_TEXT = /^[\s\-–—]*(selecione|selecionar|escolha|escolher|select|choose|pick)\b[^.]{0,40}$/i;
  const unlessPlaceholder = (text) => (PLACEHOLDER_TEXT.test(text) ? "" : text);

  // O que está escolhido: o texto desenhado na caixa ou o que está no próprio campo. Quando o site mostra só um pedaço da
  // opção clicada ("+55" para "Brazil +55"), vale a opção inteira, guardada em data-odr-chosen na hora da escolha.
  // Campo de busca com escolhas em etiquetas (Workday): o texto digitado não é escolha; vale o que virou etiqueta.
  const isPromptInput = (el) => el.matches("[data-uxi-widget-type='selectinput']");
  const promptPicked = (el) => [...(el.closest("[data-automation-id='multiSelectContainer']")?.querySelectorAll("[data-automation-id='selectedItem']") || [])]
    .map((item) => clean(item.innerText)).filter(Boolean).join(", ");

  function comboValue(el) {
    if (isPromptInput(el)) return promptPicked(el);
    if (isDropdownHost(el)) return unlessPlaceholder(dropdownValue(el));
    if (!el.matches("input")) {
      // O rótulo flutuante e o texto de exemplo ficam dentro da caixa e não são o que foi escolhido.
      let text = clean(el.innerText);
      for (const node of el.querySelectorAll("label, legend, [class*='placeholder' i]")) {
        const drawnText = clean(node.innerText);
        if (drawnText) text = clean(text.split(drawnText).join(" "));
      }
      return unlessPlaceholder(text);
    }
    const shell = comboShell(el);
    const drawn = shell === el ? [] : [...shell.querySelectorAll(CHOSEN)].filter(visible).map((node) => clean(node.innerText)).filter(Boolean);
    const shown = clean([...new Set(drawn)].join(", ")) || clean(el.value);
    const picked = clean(el.dataset.odrChosen);
    return unlessPlaceholder(shown && picked.includes(shown) ? picked : shown);
  }

  const listOf = (el) => {
    const holder = comboHost(el) || el;
    const listId = holder.getAttribute("aria-controls") || holder.getAttribute("aria-owns");
    const list = listId ? byDomId(el, listId) : null;
    return list && visible(list) ? list : null;
  };

  // Dentro da lista que o próprio campo possui, o item pode ter qualquer um destes papéis (Vuetify usa "menuitem").
  const LIST_ITEMS = "[role='option'], [role='menuitem'], [role='menuitemcheckbox'], [role='menuitemradio'], [role='listitem']";

  // react-select antigo (Pinpoint): as opções são <div class="react-select__option">, sem papel nenhum.
  const itemsOf = (list) => {
    const items = [...list.querySelectorAll(LIST_ITEMS)];
    return items.length ? items : [...list.querySelectorAll("[class*='__option' i]")];
  };

  function comboboxOptions(el) {
    const list = listOf(el);
    if (!list) return [];
    return itemsOf(list).filter(visible).map((option) => clean(option.innerText)).filter(Boolean).slice(0, MAX_OPTIONS);
  }

  // O texto da seção de um anexo ("Resume/CV *", "Cover Letter") e o nome/id do campo: sozinhos, os dois botões "Attach"
  // de um formulário são iguais, e o currículo ia parar também no lugar da carta.
  function fileLabel(el) {
    let node = el.parentElement;
    let section = "";
    for (let depth = 0; depth < 8 && node && !node.matches("body, form"); depth++, node = node.parentElement) {
      if (node.querySelectorAll("input[type='file']").length > 1 || clean(node.innerText).length > 300) break;
      // Um bloco que já tem outro campo à vista é a seção inteira: o asterisco solto do "First name" tornava a foto opcional obrigatória (Workable).
      if ([...node.querySelectorAll(CONTROLS)].some((other) => other !== el && other.type !== "file" && visible(other))) break;
      section = (node.innerText || "").split("\n").map(clean).filter(Boolean)[0] || section;
    }
    const own = labelOf(el) || clean(el.closest("div")?.innerText).slice(0, 200);
    const name = [...new Set([el.getAttribute("name"), el.id].map(clean).filter(Boolean))].join(" ");
    const parts = [section.slice(0, 120), section.toLowerCase().includes(own.toLowerCase()) ? "" : own, name ? `[${name.slice(0, 60)}]` : ""];
    return parts.filter(Boolean).join(" ").slice(0, 400);
  }

  function snapshot(frame) {
    const elements = [];
    let hasPassword = false;
    const seen = new Set();
    blockQuestions = new Map();
    const dialog = activeDialog();
    const overlay = dialog ? dialogTitle(dialog) : "";
    // Com uma janela aberta, o que está fora dela não aceita clique: a janela é a página que vale agora.
    const covered = (el) => (dialog && !dialog.contains(el)) || occluded(el);
    const push = (el, item) => {
      if (seen.has(el)) return;
      seen.add(el);
      elements.push({ id: idFor(el, frame), ...item, covered: covered(item.kind === "combobox" ? comboShell(el) : el) });
    };

    for (const el of all("input, textarea, select, [contenteditable='true'], [role='combobox'], [role='textbox'], .react-dropdown-select")) {
      const type = (el.getAttribute("type") || "").toLowerCase();
      if (el.matches("input") && ["hidden", "submit", "button", "image", "reset", "radio", "checkbox"].includes(type)) continue;
      if (validationProxy(el) || trapField(el)) continue; // não é um campo: só carrega a validação de um grupo de caixas, ou é armadilha
      if (type === "file") {
        const label = fileLabel(el);
        const mandatory = required(el, label) || /\*(\s|$)/.test(label);
        push(el, { kind: "file", type: "file", label, required: mandatory, value: el.files?.[0]?.name || "", accept: el.getAttribute("accept") || "" });
        continue;
      }
      if (!visible(el) && !(isCombobox(el) && !el.matches("select") && visible(comboShell(el)))) continue;
      if (type === "password") { hasPassword = true; continue; }
      if (el.getAttribute("role") === "combobox" && !el.matches("input") && hasTextInput(el)) continue; // o <input> de dentro é o campo
      if (el.matches("input") && el.closest("[role='combobox']") !== el && el.closest("[role='combobox']") && !hasTextInput(el.closest("[role='combobox']"))) continue; // encolhido: o envoltório é o controle
      // Uma caixa dessas sem rótulo próprio é o seletor de DDI do telefone: o campo do telefone já leva o código.
      if (isDropdownHost(el) && !dropdownLabel(el)) continue;
      const label = (isDropdownHost(el) && dropdownLabel(el)) || labelOf(el) || clean(el.querySelector("label")?.innerText);
      const disabled = Boolean(el.disabled || el.getAttribute("aria-disabled") === "true" || el.readOnly);
      if (el.matches("select")) {
        const options = [...el.options].map((option) => clean(option.text)).filter(Boolean).slice(0, 80);
        const chosen = el.selectedIndex >= 0 && el.options[el.selectedIndex]?.value !== "" ? clean(el.options[el.selectedIndex].text) : "";
        push(el, { kind: "select", type: "select", label, required: required(el, label), value: chosen, options, error: errorOf(el), disabled });
      } else if (isCombobox(el)) {
        // Busca com etiquetas (Workday): a lista aberta mostra categorias, não as respostas; conferir a resposta contra elas a recusava.
        push(el, { kind: "combobox", type: type || "combobox", label, required: required(el, label), value: comboValue(el), options: isPromptInput(el) ? [] : comboboxOptions(el), error: errorOf(comboHost(el) || el), disabled });
      } else {
        const multiline = el.matches("textarea") || el.isContentEditable;
        const value = isPromptInput(el) ? promptPicked(el) : el.matches("input, textarea") ? el.value : el.innerText;
        push(el, { kind: multiline ? "textarea" : "text", type: type || (multiline ? "textarea" : "text"), label, required: required(el, label), value: clean(value).slice(0, 300), error: errorOf(el), disabled, placeholder: el.getAttribute("placeholder") || "", prefix: prefixOf(el), maxLength: el.maxLength > 0 ? el.maxLength : 0 });
      }
    }

    for (const { host, buttons, question, title } of buttonQuestions()) {
      const pressed = buttons.find(isPressed);
      host.dataset.odrGroup = "buttons";
      push(host, {
        kind: "radio", type: "radio", label: question, required: markedRequired(title) || /\*\s*$/.test(question),
        value: pressed ? buttonText(pressed) : "", options: buttons.map(buttonText), error: errorOf(host),
      });
      // Os botões e a caixa escondida que guarda o valor não voltam como elementos soltos.
      for (const part of host.querySelectorAll("button, [role='button'], input")) { idFor(part, frame); seen.add(part); }
    }

    for (const radios of radioGroups(frame)) {
      const question = groupQuestion(radios);
      const checked = radios.find(isChecked);
      push(radios[0], {
        kind: "radio", type: "radio", label: question, // Nível das "Habilidades para a vaga" da Sólides: eliminatório, mas sem asterisco nem atributo até o "Avançar" recusar.
        required: radios.some((radio) => radio.required || radio.getAttribute("aria-required") === "true" || /^skills\.\d+\.level$/.test(radio.name || "")) || /\*\s*$/.test(question) || headingLabels(radios).some(requiredLabel),
        value: checked ? optionLabel(checked) : "", options: radios.map(optionLabel).filter(Boolean), error: groupError(radios),
      });
      for (const radio of radios) { idFor(radio, frame); seen.add(radio); }
    }

    // Caixas "Sim/Não" da mesma pergunta: sozinhas elas não dizem qual é a pergunta ("Sim" vira o rótulo), e a resposta do
    // Assistente cairia como desmarcar uma caixa já desmarcada. Juntas valem como uma escolha única, com as opções.
    const affirm = /^(sim|yes|s|verdadeiro|true|aceito|concordo|autorizo|tenho|possuo)$/;
    const deny = /^(nao|no|n|falso|false|discordo|nao aceito|nao tenho|nao possuo)$/;
    const choiceBoxes = new Map();
    for (const box of all("input[type='checkbox'], [role='checkbox'], [role='switch']")) {
      const target = box.matches("input") && !visible(box) ? (box.closest("label") || box.parentElement) : box;
      if (!visible(target)) continue;
      const option = fold(optionLabel(box) || labelOf(box));
      if (!option || option.length > 20 || !(affirm.test(option) || deny.test(option))) continue;
      // Primeiro o menor bloco só com caixas (as opções desta pergunta): o Gupy embrulha cada caixa sozinha, e um contêiner com
      // "question" na classe pode juntar as perguntas todas.
      const host = checkboxBlock(box) || box.closest("fieldset, [role='group'], [role='radiogroup'], [class*='question' i], [class*='pergunta' i]") || box.parentElement;
      if (!host) continue;
      const key = idFor(host, frame);
      if (!choiceBoxes.has(key)) choiceBoxes.set(key, { host, boxes: [] });
      choiceBoxes.get(key).boxes.push(box);
    }
    for (const group of choiceBoxes.values()) {
      const folds = group.boxes.map((box) => fold(optionLabel(box) || labelOf(box)));
      if (group.boxes.length < 2 || group.boxes.length > 6) continue;
      if (!folds.some((f) => affirm.test(f)) || !folds.some((f) => deny.test(f))) continue;
      const question = groupQuestion(group.boxes) || clean(group.host.innerText).split("\n").map(clean).filter(Boolean)[0] || "";
      const chosen = group.boxes.find(isChecked);
      if (seen.has(group.boxes[0])) continue;
      group.host.dataset.odrGroup = "boxes";
      push(group.host, {
        kind: "radio", type: "radio", label: question,
        required: group.boxes.some((box) => box.required || box.getAttribute("aria-required") === "true") || /\*\s*$/.test(question) || headingLabels(group.boxes).some(requiredLabel),
        value: chosen ? optionLabel(chosen) : "", options: group.boxes.map(optionLabel).filter(Boolean), error: errorOf(group.boxes[0]),
      });
      for (const box of group.boxes) { idFor(box, frame); seen.add(box); }
    }

    for (const el of all("input[type='checkbox'], [role='checkbox'], [role='switch']")) {
      const target = el.matches("input") && !visible(el) ? (el.closest("label") || el.parentElement) : el;
      if (!visible(target) || seen.has(el)) continue;
      const label = optionLabel(el) || labelOf(el);
      push(el, { kind: "checkbox", type: "checkbox", label: checkboxQuestion(el, label), required: required(el, label), checked: isChecked(el), value: "", error: errorOf(el) });
    }

    const buttons = all("button, input[type='submit'], input[type='button'], [role='button'], a[href], [role='link']")
      .filter((el) => visible(el) && !seen.has(el));
    const actiony = /apply|candidat|inscrev|submit|enviar|next|continu|pr[oó]xim|avan[cç]|review|revis|finaliz|conclu|start|come[cç]|accept|aceit|close|fechar|login|entrar|sign|upload|anexar|add|adicionar|easy apply/i;
    let links = 0;
    for (const el of buttons) {
      const text = clean(el.innerText || el.value || el.getAttribute("aria-label") || el.getAttribute("title"));
      if (!text || text.length > 120) continue;
      const isLink = el.matches("a, [role='link']");
      if (isLink && !actiony.test(text) && ++links > 25) continue;
      // Um botão que abre um menu ("Candidate-se com ▾"): aberto, os itens dele são os próximos da lista e clicar nele de novo só fecha.
      // Lista suspensa desenhada como botão, com rótulo ligado a ele (Workday: "Estado", "Tipo de telefone", as perguntas da vaga).
      // Nas perguntas da vaga o enunciado pode não estar ligado ao botão (<fieldset>/<legend> no bloco formField). Só dentro de um
      // formField: os menus de idioma e de configurações do cabeçalho também abrem listas.
      const field = !isLink && el.matches("button[aria-haspopup='listbox']") ? el.closest("[data-automation-id^='formField']") : null;
      if (!isLink && el.matches("button[aria-haspopup='listbox']") && (el.labels?.length || field)) {
        // Último recurso: o aria-label do botão ("<pergunta> <escolhido> Obrigatório"), sem o escolhido e sem a marca.
        const spoken = () => clean(clean(el.getAttribute("aria-label")).replace(/\s*(obrigat[óo]rio|required)\s*$/i, "").replace(text, ""));
        const name = clean(el.labels?.[0]?.innerText || field?.querySelector("legend, label")?.innerText) || spoken();
        if (name) {
          push(el, { kind: "combobox", type: "combobox", label: name, required: required(el, name) || /obrigat[óo]rio|required/i.test(el.getAttribute("aria-label") || ""),
            value: unlessPlaceholder(text), options: comboboxOptions(el), error: errorOf(el), disabled: Boolean(el.disabled) });
          continue;
        }
      }
      const menuOpen = el.getAttribute("aria-expanded") === "true" && el.getAttribute("aria-haspopup") !== "dialog";
      push(el, { kind: isLink ? "link" : "button", type: el.getAttribute("type") || "", label: text, value: menuOpen ? "[expanded]" : "", disabled: Boolean(el.disabled || el.getAttribute("aria-disabled") === "true") });
    }

    if (dialog) for (const el of pointerItems(dialog)) push(el, { kind: "button", type: "", label: clean(el.innerText), disabled: false });

    const text = clean(document.body?.innerText || "").slice(0, 6000);
    requireNamed(elements);
    return { url: location.href, title: document.title || "", text, elements: elements.slice(0, 260), hasPassword, overlay };
  }

  const find = (id) => all(`[data-odr-id="${CSS.escape(id)}"]`)[0] || null;

  const buttonText = (button) => clean(button.innerText || button.getAttribute("aria-label"));
  const isPressed = (button) => button.getAttribute("aria-pressed") === "true" || button.getAttribute("aria-checked") === "true"
    || /(^|[\s_-])(active|selected|checked)([\s_-]|$)/i.test(button.getAttribute("class") || "");

  // "Yes"/"No" desenhados como dois botões (Ashby). Soltos, não dizem qual é a pergunta, e um clique em "No" responde sem
  // ninguém conferir; juntos são uma escolha única. Só valem pares que guardam estado (botão de alternar), não os de um aviso.
  function buttonQuestions() {
    const hosts = new Map();
    for (const button of all("button, [role='button']")) {
      if (!visible(button) || !/^(yes|no|sim|nao)$/.test(fold(buttonText(button)))) continue;
      if (!hosts.has(button.parentElement)) hosts.set(button.parentElement, []);
      hosts.get(button.parentElement).push(button);
    }
    const groups = [];
    for (const [host, buttons] of hosts) {
      const words = buttons.map((button) => fold(buttonText(button)));
      if (!host || buttons.length !== 2 || !words.some((w) => w === "yes" || w === "sim") || !words.some((w) => w === "no" || w === "nao")) continue;
      if (!buttons.some((b) => b.hasAttribute("aria-pressed") || b.hasAttribute("aria-checked")) && !host.querySelector("input[type='checkbox'], input[type='radio']")) continue;
      let title = null;
      for (let node = host, depth = 0; node && depth < 3 && !title; depth++, node = node.parentElement)
        title = node.querySelector("label, legend, [class*='question-title' i]");
      const question = clean(title?.innerText) || nearbyText(host);
      if (question) groups.push({ host, buttons, question, title });
    }
    return groups;
  }

  // A opção do grupo cujo rótulo corresponde; devolve o id para o lado C# clicar com um clique de verdade.
  // O grupo são os rádios do mesmo nome ou, quando o elemento é o grupo das caixas Sim/Não, as caixas dentro dele.
  function radioFor(id, wanted) {
    const first = find(id);
    if (!first) return "";
    const target = fold(wanted);
    if (first.dataset.odrGroup === "buttons") {
      const button = [...first.querySelectorAll("button, [role='button']")].find((choice) => fold(buttonText(choice)) === target);
      return button ? idFor(button, (id.match(/^f(\d+)/) || [])[1] || "0") : "";
    }
    const host = first.matches("input[type='radio'], [role='radio'], [role='checkbox'], input[type='checkbox']")
      ? (first.closest("[role='radiogroup'], [role='group'], fieldset")
        || (first.matches("input[type='radio']") && !first.name ? sharedBox(first, "input[type='radio']") : null) || first.parentElement)
      : first;
    const group = first.matches("input[type='radio']") && first.name
      ? all(`input[type='radio'][name="${CSS.escape(first.name)}"]`)
      : [...host.querySelectorAll("[role='radio'], input[type='radio'], [role='checkbox'], input[type='checkbox']")];
    const match = group.find((choice) => fold(optionLabel(choice)) === target) || group.find((choice) => fold(optionLabel(choice)).includes(target));
    if (!match) return "";
    const frame = (id.match(/^f(\d+)/) || [])[1] || "0";
    const clickable = match.matches("input") && !visible(match) ? (match.labels?.[0] || match.closest("label") || match) : match;
    return idFor(clickable, frame);
  }

  // Caixa de busca da lista aberta ("Pesquisar" do react-dropdown-select na InHire): o campo é um <div>, mas a lista abre com o foco
  // numa busca própria. Lista longa (5 570 cidades) só desenha as primeiras opções; sem digitar ali, a cidade do candidato nunca aparece.
  function listSearch(id) {
    const field = id ? find(id) : null;
    const el = document.activeElement;
    for (const old of document.querySelectorAll("[data-odr-search]")) old.removeAttribute("data-odr-search");
    if (!el || el === field || !el.matches("input:not([type]), input[type='text'], input[type='search']") || !visible(el)) return "";
    const insideList = el.closest("[role='list'], [role='listbox'], [role='dialog'], [role='menu'], [class*='dropdown' i], [class*='popover' i], [class*='menu' i]");
    if (!insideList && !(field && field.contains(el))) return "";
    el.setAttribute("data-odr-search", "1");
    return "1";
  }

  // Options of an open listbox (custom dropdown), with ids, to pick one after typing. The field's own list when it names one.
  function openOptions(frame, id) {
    const field = id ? find(id) : null;
    const list = field ? listOf(field) : null;
    const found = (list ? itemsOf(list) : all("[role='option'], [role='menuitem'], li[class*='option' i], div[class*='option' i], [data-automation-id='promptOption']"))
      .filter((option) => !option.closest("[data-automation-id='selectedItem']")); // as etiquetas já escolhidas não são opções
    // "No options" é um aviso, não uma opção (e a classe dele também contém "option").
    return found.filter((option) => visible(option) && !/no-?options|notice/i.test(option.getAttribute("class") || ""))
      .slice(0, MAX_OPTIONS).map((option) => ({ id: idFor(option, frame), label: clean(option.innerText) })).filter((option) => option.label);
  }

  // Opções da lista que o campo declara como sua, mesmo fechada: o seletor do Indeed (aria-haspopup="dialog") já as traz no HTML e,
  // quando o clique não o abre, não havia opção visível nenhuma para ler (vaga 2760, "Nível de experiência").
  function ownedOptions(frame, id) {
    const field = id ? find(id) : null;
    const holder = field ? comboHost(field) || field : null;
    const listId = holder?.getAttribute("aria-controls") || holder?.getAttribute("aria-owns");
    const list = listId ? byDomId(field, listId) : null;
    if (!list) return [];
    return itemsOf(list).slice(0, MAX_OPTIONS).map((option) => ({ id: idFor(option, frame), label: clean(option.textContent) })).filter((option) => option.label);
  }

  // Lista de múltipla escolha (Indeed): itens "menuitemcheckbox", todos no HTML mesmo com a caixa de busca e a lista fechada.
  function multiOptions(frame, id) {
    const field = id ? find(id) : null;
    const holder = field ? comboHost(field) || field : null;
    const listId = holder?.getAttribute("aria-controls") || holder?.getAttribute("aria-owns");
    const popup = listId ? byDomId(field, listId) : null;
    if (!popup) return [];
    return [...popup.querySelectorAll("[role='menuitemcheckbox']")].slice(0, MAX_OPTIONS)
      .map((option) => ({ id: idFor(option, frame), label: clean(option.textContent), checked: option.getAttribute("aria-checked") === "true" }))
      .filter((option) => option.label);
  }

  const chosen = (id) => { const el = find(id); return el ? comboValue(el) : ""; };
  const isOpen = (id) => find(id)?.getAttribute("aria-expanded") === "true";

  // O site remontou o formulário (Indeed, entre a leitura da página e o preenchimento): os campos são os mesmos em elementos novos,
  // sem id. Cada campo lido que sumiu devolve o id dele ao elemento novo de mesmo tipo, rótulo e ordem. Botões e links ficam de
  // fora: um "Continuar" de outra etapa tem o mesmo rótulo.
  function rebind(frame, known) {
    const fieldsRead = known.filter((item) => item.kind !== "button" && item.kind !== "link");
    const missing = fieldsRead.filter((item) => !find(item.id));
    if (!missing.length) return 0;
    // Página recarregada: a contagem voltou a zero, e um id novo não pode repetir um já lido.
    counter = Math.max(counter, ...known.map((item) => Number(item.id.split("e")[1]) || 0));
    const now = snapshot(frame).elements;
    let restored = 0;
    for (const item of missing) {
      const alike = (other) => other.kind === item.kind && other.label === item.label;
      const match = now.filter(alike)[fieldsRead.filter(alike).indexOf(item)];
      const element = match && find(match.id);
      if (element) { element.dataset.odrId = item.id; restored++; }
    }
    return restored;
  }

  window.__odr = { snapshot, find, radioFor, openOptions, ownedOptions, multiOptions, chosen, isOpen, listSearch, rebind };
})();
