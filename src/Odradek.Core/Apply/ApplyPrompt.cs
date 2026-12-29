using System.Text;
using System.Text.Json.Nodes;

namespace Odradek.Core.Apply;

/// <summary>Prompt e esquema de um passo do agente de candidatura, e a leitura da resposta.</summary>
public static class ApplyPrompt
{
    public static readonly string[] PageKinds = ["posting", "form", "review", "login", "captcha", "confirmation", "no_online_apply", "closed", "error", "other"];
    public static readonly string[] Ops = ["click", "fill", "choose", "answer", "check", "upload", "submit", "wait"];

    public const int MaxElements = 120;
    public const int MaxTextChars = 3500;
    /// <summary>
    /// Acima disto o pedido (com a reserva da resposta e o esquema) passa de ~7500 tokens e o Groq, de 8000, é pulado. Aí o que menos
    /// pesa encolhe: botões e links atrás da janela aberta, depois o texto visível e o histórico. Campo, opção, botão alcançável e fato
    /// ficam. Se nem assim couber no Groq, vai o pedido inteiro: cortar só tiraria contexto dos modelos grandes.
    /// </summary>
    public const int MaxPromptChars = 17_000;
    private const int GroqPromptChars = 18_500;
    private const int ShortTextChars = 1200, ShortHistory = 6;

    public static JsonObject Schema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["page_kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(PageKinds.Select(k => (JsonNode?)k).ToArray()) },
            ["notes"] = new JsonObject { ["type"] = "string", ["description"] = "One short sentence: what this page is and what you are doing." },
            ["actions"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["op"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(Ops.Select(k => (JsonNode?)k).ToArray()) },
                        ["id"] = new JsonObject { ["type"] = "string" },
                        ["fact"] = new JsonObject { ["type"] = "string", ["description"] = "Fact id for fill/choose; empty otherwise." },
                        ["option"] = new JsonObject { ["type"] = "string", ["description"] = "For choose: the exact option text from the element's options." },
                        ["value"] = new JsonObject { ["type"] = "string", ["description"] = "For upload: resume or cover_letter. For fill: only to reformat the fact value (same data). Otherwise empty." },
                    },
                    ["required"] = new JsonArray("op", "id", "fact", "option", "value"),
                },
            },
        },
        ["required"] = new JsonArray("page_kind", "notes", "actions"),
    };

    public static string Build(string jobTitle, string company, string jobUrl, PageSnapshot page, IReadOnlyList<CandidateFact> facts, IReadOnlyList<string> history,
        bool allowConsent, string siteHint = "")
    {
        string Fit(bool dropCovered, int textChars, int historyLines) =>
            Compose(jobTitle, company, jobUrl, page, facts, history, allowConsent, siteHint, dropCovered, textChars, historyLines);
        var full = Fit(false, MaxTextChars, 12);
        var prompt = full;
        var covered = page.Overlay.Length > 0;
        if (prompt.Length > MaxPromptChars && covered) prompt = Fit(true, MaxTextChars, 12);
        if (prompt.Length > MaxPromptChars) prompt = Fit(covered, ShortTextChars, 12);
        if (prompt.Length > MaxPromptChars) prompt = Fit(covered, ShortTextChars, ShortHistory);
        return prompt.Length > GroqPromptChars ? full : prompt;
    }

    private static string Compose(string jobTitle, string company, string jobUrl, PageSnapshot page, IReadOnlyList<CandidateFact> facts, IReadOnlyList<string> history,
        bool allowConsent, string siteHint, bool dropCovered, int textChars, int historyLines)
    {
        var builder = new StringBuilder();
        builder.Append($"""
You are operating a web browser to submit a job application on behalf of the candidate. You see one page at a time and return the next actions.
Job: {jobTitle} at {company}. Posting: {jobUrl}
Goal: open the application form (from the posting if needed), fill every field the form needs, attach the resume, and reach the final submit button.

How to act:
- You never type candidate data yourself. For a field that one candidate fact answers directly (name, email, phone, city, LinkedIn URL, address...), use op "fill" (text fields) or "choose" (select, radio group, combobox) with "fact" = that fact's id. For "choose" also give "option" = the exact text of the element option that matches the fact.
- Any other question, use op "answer" with the element id and leave fact empty: eligibility, work authorization, visa, relocation, years of experience, yes/no, "how did you hear about us", motivation or free text, and always salary or pay expectation (even if already filled). Do not decide those answers.
- Resume / CV upload field: op "upload" with value "resume". Cover letter upload field: value "cover_letter". Leave any other upload alone.
- Navigation uses op "click": Apply / Candidatar-se / Easy Apply / Inscreva-se, Next / Continue / Próximo / Avançar / Review, accepting a cookie banner, closing a popup that blocks the form. Prefer applying with the form or "apply manually" over "Apply with LinkedIn/Indeed/Google" sign-in buttons, unless that is the only way.
- The button that finally sends the application (Submit application, Enviar candidatura, Finalizar, Send) uses op "submit", never "click". Use it only when every required field is filled and no error is shown; at most one submit, as the last action.
- {(allowConsent ? "Standard privacy/data-processing consent checkboxes required to apply may be checked with op \"check\"." : "Do not check consent, privacy, terms or marketing boxes; use op \"answer\" for a required one so the candidate decides.")}
- Never put the candidate's name in a "name pronunciation" field; leave it empty.
- Fields that already show the right value: leave them. Optional fields no fact answers and that are not questions: leave them. Already-uploaded resume: leave it.
- Return the actions for the visible page in page order, at most 15. A page that only needs navigation gets one click.
- If logging in is optional (the page also offers to continue without an account, apply as a guest, or send/upload your own resume instead of a site profile), take that path: click it, or fill the form shown without the login fields. Use page_kind "login" (no actions) only when signing in or creating an account is the only way forward. If a captcha or "verify you are human" is shown, page_kind "captcha" and no actions.
- Fill ONLY the job application form. Company pages often also have a newsletter box, a sales/contact form ("Fale conosco", "Fale com um especialista", "Solicite uma demo", fields like Empresa/CNPJ/Observações), a search box, a comment form or a login box: never fill or submit those. A page whose only forms are of that kind is not the application: page_kind "posting", and look for the link to the application ("Formulário de inscrição", "Candidate-se", "Inscreva-se", "Apply", "Aplicar", often under "Links importantes" or at the end of the description) and click it.
- A button or link that sends you to apply on the company's website or another site ("Candidatar-se no site da empresa", "Apply on company site", "Apply externally", "Inscreva-se no site") IS an online application: click it and continue on the site it opens.
- The job was closed or removed: page_kind "closed". Use page_kind "no_online_apply" only when there is no apply button or link at all (the posting only gives an e-mail address, or nothing).
- page_kind "review" is the page that asks you to check your data and still shows the button that sends the application ("Verificar sua candidatura", "Revisar", "Review your application", "Enviar sua candidatura", "Enviar candidatura"): it is still the form, use op "submit" on that button. page_kind "confirmation" is only for a page that says the application was already sent and has no send button left.
- A button whose current value is "[expanded]" is already expanded. If it is a drop-down menu, its items are the next links in the list. Click one of them (for an apply menu, prefer the option that uses your own resume or the application form over "Chat" or a social sign-in); clicking the button again only closes it.
- Elements marked "covered" are behind something else on the page (an open window, a cookie banner): clicking them does nothing. Act inside the open window instead.
- Errors shown next to fields after a failed submit: fix those fields (fill/choose/answer) before submitting again.
- You can only act on the elements listed below. The visible text may name fields that are not in the list (a "missing required fields" summary, a sidebar, a progress box): they belong to a closed section or a later step. Never say you are filling them. Click what reveals them if it is in the list (a section header, a tab, "Add", "Edit"); otherwise finish and fix what is listed and click Next / Continue / Avançar.
{(siteHint.Length > 0 ? $"- Site notes: {siteHint}\n" : "")}
Candidate facts (id | label | value):
""");
        foreach (var fact in facts) builder.Append($"{fact.Id} | {fact.Label} | {Text.Take(fact.Value.Replace('\n', ' '), fact.Id == "cover_letter" ? 80 : 160)}\n");
        if (history.Count > 0)
        {
            builder.Append("\nWhat you already did (oldest first):\n");
            foreach (var line in history.TakeLast(historyLines)) builder.Append("- ").Append(line).Append('\n');
        }
        builder.Append($"\nCurrent page: {page.Url}\nTitle: {page.Title}\nVisible text (excerpt):\n{Text.Take(page.Text, textChars)}\n");
        if (page.Overlay.Length > 0)
            builder.Append($"A window is open over the page: \"{Text.Take(page.Overlay, 80)}\". The rest of the page is behind it: act on the controls that are not covered.\n");
        builder.Append("\nInteractive elements (id | kind | type | label | required | current value | options | error | covered):\n");
        var listed = dropCovered ? page.Elements.Where(e => !(e.Covered && e.Kind is "button" or "link")).ToList() : page.Elements;
        if (listed.Count < page.Elements.Count) builder.Append($"({page.Elements.Count - listed.Count} buttons and links behind the open window are not listed)\n");
        foreach (var element in listed.Take(MaxElements))
        {
            var options = element.OptionList.Count > 0 ? string.Join(" / ", element.OptionList.Take(40).Select(o => Text.Take(o, 60))) : "";
            builder.Append($"{element.Id} | {element.Kind} | {element.Type} | {Text.Take(element.Label.Replace('\n', ' '), 200)} | {(element.Required ? "required" : "")} | {Text.Take(element.Checked ? "[checked]" : element.Value, 80)} | {options} | {Text.Take(element.Error, 120)}{(element.Disabled ? " | disabled" : "")}{(element.Covered ? " | covered" : "")}\n");
        }
        if (listed.Count > MaxElements) builder.Append($"(+{listed.Count - MaxElements} more elements below; scroll is automatic after you act on these)\n");
        return builder.ToString();
    }

    /// <summary>Lê a resposta da IA; ops desconhecidas e itens sem id (fora "wait") são descartados.</summary>
    public static AgentStep Parse(JsonObject reply)
    {
        var kind = Text.PyStr(reply["page_kind"]).Trim().ToLowerInvariant();
        if (!PageKinds.Contains(kind)) kind = "other";
        var actions = new List<ApplyAction>();
        foreach (var node in reply["actions"] as JsonArray ?? [])
        {
            if (node is not JsonObject item) continue;
            var op = Text.PyStr(item["op"]).Trim().ToLowerInvariant();
            var id = Text.PyStr(item["id"]).Trim();
            if (!Ops.Contains(op) || (id.Length == 0 && op != "wait")) continue;
            var option = Text.PyStr(item["option"]).Trim();
            var value = Text.PyStr(item["value"]).Trim();
            actions.Add(new ApplyAction(op, id, op == "choose" ? option : value, Text.PyStr(item["fact"]).Trim()));
        }
        return new AgentStep(kind, actions, Text.Take(Text.PyStr(reply["notes"]).Trim(), 300));
    }

    /// <summary>Dicas curtas por site (sem fluxos fixos): o que costuma confundir o agente nesses sistemas.</summary>
    public static string SiteHint(string url)
    {
        var host = PageDetectors.HostOf(url);
        if (host.EndsWith("linkedin.com", StringComparison.Ordinal))
            return "LinkedIn Easy Apply opens a modal with several steps (Next, Review, Submit application). Uncheck nothing; 'Follow company' may stay as is. If the posting only has 'Apply' (external), click it: the company site opens.";
        if (host.EndsWith("indeed.com", StringComparison.Ordinal))
            return "Indeed Apply has several steps (Continue, Review your application, Submit your application). The last one is 'Verificar sua candidatura', with the blue 'Enviar sua candidatura' button at the bottom: report page_kind review and use op \"submit\" on it. The resume step comes with a file already selected: never assume it is the right one; if it is not the file prepared for this job, upload the prepared resume.";
        if (host.Contains("myworkdayjobs", StringComparison.Ordinal) || host.Contains("workday", StringComparison.Ordinal))
            return "Workday usually requires signing in or creating an account before the form: report page_kind login. Prefer 'Apply Manually' over 'Autofill with Resume'.";
        if (host.EndsWith("gupy.io", StringComparison.Ordinal))
            return "Gupy asks to log in with an account before applying: report page_kind login when the login screen appears.";
        if (host.EndsWith("solides.com.br", StringComparison.Ordinal))
            return "The Sólides résumé has four steps: Sobre você, Suas experiências, Suas habilidades, Outras informações. The 'Campos obrigatórios faltando' box lists fields of ALL steps; the address (CEP, Estado, Cidade, Bairro, Rua) is on the last one and is not on the page before it. The résumé is saved and reused by every job: never fill, choose or upload anything on it; only click Avançar, the final send button, or close windows; the only answers allowed are the job's required skill levels and the salary expectation. 'Importe o seu currículo' is optional: never upload there (it replaces the data already saved); if the window 'Deseja importar um novo arquivo?' is open, click Cancelar.";
        if (host.EndsWith("smartrecruiters.com", StringComparison.Ordinal))
            return "SmartRecruiters reads the uploaded resume and opens draft Experience and Education cards in edit mode (buttons Guardar / Cancelar, required Cargo or Instituição empty). Those sections are optional: for a draft card whose required fields no candidate fact answers (a job title for a personal project, for example), click its Cancelar to discard it instead of trying to fill it. Keep a card only when its required fields can be filled from the facts. The button that moves on is Seguinte; the last one sends the application.";
        if (host.Contains("greenhouse.io", StringComparison.Ordinal) || host.Contains("lever.co", StringComparison.Ordinal) || host.Contains("ashbyhq.com", StringComparison.Ordinal))
            return "Single-page form; the submit button is at the bottom.";
        return "";
    }
}
