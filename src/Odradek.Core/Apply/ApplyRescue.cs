using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Odradek.Core.Apply;

/// <summary>Uma ação já validada do resgate: ou uma ação de página de sempre (por id) ou uma que só a sessão sabe fazer.</summary>
public sealed record RescueStepAction(ApplyAction? Page = null, RescueAction? Direct = null);

/// <summary>
/// Um passo do resgate já conferido. <see cref="Status"/>: <c>act</c> (executar <see cref="Actions"/>), <c>done</c>, <c>give_up</c> ou <c>ask_user</c>
/// (<see cref="Question"/>). <see cref="Rejected"/> preenchido = o pedido da IA foi recusado e nada é executado.
/// </summary>
public sealed record RescueStep(string Status, string Notes, IReadOnlyList<RescueStepAction> Actions, string Rejected = "", OpenQuestion? Question = null);

/// <summary>O que o resgate conseguiu: a página andou (<see cref="Progressed"/>) ou há perguntas para o usuário.</summary>
/// <param name="Outage">A IA caiu antes de o resgate mudar a página: não é a página que está travada.</param>
public sealed record RescueResult(bool Progressed, string Summary, IReadOnlyList<OpenQuestion> Questions, Odradek.Core.Ai.AiUnavailableException? Outage = null);

/// <summary>
/// Última tentativa antes de a candidatura travar: a IA enxerga a tela (captura da parte visível) e opera a página uma ação por vez,
/// vendo o efeito de cada uma. Não decide conteúdo: só digita o que é de um fato do perfil ou de uma resposta já dada, e o que não souber
/// vira pergunta para o usuário. Não há ação de enviar: o envio continua com o laço normal do <see cref="ApplyAgent"/> (bloqueios e aprovação).
/// </summary>
public sealed partial class ApplyRescue(
    Func<string, byte[], JsonObject, CancellationToken, Task<(JsonObject Reply, string Model)>> see,
    Action<string> log,
    int maxActions = 12,
    Func<TimeSpan>? pause = null)
{
    public const int MaxRescuesPerRun = 2;
    private const int MaxRejections = 3, MaxIdle = 2;

    public static readonly string[] Keys = ["Tab", "Escape", "ArrowDown", "ArrowUp"];

    private readonly Func<TimeSpan> _pause = pause ?? (() => TimeSpan.FromMilliseconds(Random.Shared.Next(400, 1000)));

    [GeneratedRegex(@"\b(enviar|submit|send|finalizar|concluir)\b.*\b(candidatura|application|inscri[cç][aã]o)\b|^\s*(finalizar|concluir)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SendLabel();

    /// <summary>O texto parece o botão que envia a candidatura (o resgate nunca o aciona).</summary>
    public static bool LooksLikeSend(string label) => SendLabel().IsMatch(label ?? "");

    /// <summary>"Importar novo arquivo" (Sólides): troca todos os dados já cadastrados pelos lidos do arquivo.</summary>
    public static bool LooksLikeOverwrite(string label) => ActionValidator.Fold(label ?? "").Contains("importar novo arquivo", StringComparison.Ordinal);

    public static JsonObject Schema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["status"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("act", "done", "give_up", "ask_user") },
            ["notes"] = new JsonObject { ["type"] = "string", ["description"] = "One short sentence: what you see and why this action." },
            ["op"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("click", "click_point", "type", "press", "scroll", "pick_option", "none") },
            ["id"] = new JsonObject { ["type"] = "string", ["description"] = "Element id for click/type/ask_user; empty otherwise." },
            ["fact"] = new JsonObject { ["type"] = "string", ["description"] = "Fact id for type: the candidate's value is typed. Empty otherwise." },
            ["x"] = new JsonObject { ["type"] = "number", ["description"] = "click_point/type: 0-1000 across the image (0 is the left edge)." },
            ["y"] = new JsonObject { ["type"] = "number", ["description"] = "click_point/type: 0-1000 down the image (0 is the top edge)." },
            ["text"] = new JsonObject { ["type"] = "string", ["description"] = "press: the key; scroll: up or down; pick_option: the option text; type without fact: the start of a listed value." },
        },
        ["required"] = new JsonArray("status", "notes", "op", "id", "fact", "x", "y", "text"),
    };

    public static string Prompt(PageSnapshot page, string reason, IReadOnlyList<CandidateFact> facts, IReadOnlyList<string> answered, IReadOnlyList<string> history, int round)
    {
        var builder = new StringBuilder($"""
You are rescuing a job application that got stuck while a program filled it in for the candidate. The attached image is the visible part of the page.
You act ONE action per reply and see the result in the next round (round {round}). Stuck because: {Text.Take(reason, 300)}

How to act:
- Find what blocks progress: a window or menu that is open, a list that must be opened and picked from, a custom control that did not take the value, a button below the visible area, a field the site rejects.
- op "click" with an element id from the list below; or op "click_point" with x and y (0 to 1000 across the image) for something that has no id.
- op "type": into the element id (or the point x,y, which is clicked first). With "fact" set to a fact id, the candidate's value is typed. Without "fact", "text" must be the beginning of a fact or an answer below (to filter a list that appears as you type).
- op "pick_option" clicks the visible option of an open list; "text" must match a fact value or an answer below.
- op "press" with Tab, Escape, ArrowDown or ArrowUp. op "scroll" with text up or down.
- You NEVER decide an answer. A question that no fact or answer below responds to (eligibility, visa, salary, years of experience, yes or no, free text, choosing among options): status "ask_user" with that element's id. Do not click radio buttons, checkboxes or options that answer a question.
- Never click the button that sends the application (Enviar candidatura, Submit application, Finalizar): when the form is ready and only that button is left, status "done".
- status "done" when the blocker is gone and the normal process can go on. status "give_up" when nothing here helps (a paywall, a login that is required, the job is closed, a captcha).
- Coordinates refer to the attached image. Elements marked "covered" are behind something else; act inside the open window instead.

Candidate facts (id | label | value):

""");
        if (ApplyPrompt.SiteHint(page.Url) is { Length: > 0 } hint) builder.Append("\nAbout this site: ").Append(hint).Append('\n');
        foreach (var fact in facts.Where(f => f.Id != "cover_letter"))
            builder.Append($"{fact.Id} | {fact.Label} | {Text.Take(fact.Value.Replace('\n', ' '), 100)}\n");
        if (answered.Count > 0)
        {
            builder.Append("\nAnswers already given (usable text):\n");
            foreach (var line in answered.Take(30)) builder.Append("- ").Append(Text.Take(line.Replace('\n', ' '), 140)).Append('\n');
        }
        if (history.Count > 0)
        {
            builder.Append("\nWhat has been done (oldest first):\n");
            foreach (var line in history.TakeLast(10)) builder.Append("- ").Append(Text.Take(line, 200)).Append('\n');
        }
        builder.Append($"\nCurrent page: {page.Url}\nTitle: {page.Title}\nVisible text (excerpt):\n{Text.Take(page.Text, 2000)}\n");
        if (page.Overlay.Length > 0) builder.Append($"A window is open over the page: \"{Text.Take(page.Overlay, 80)}\".\n");
        builder.Append("\nInteractive elements (id | kind | type | label | required | current value | options | error | covered):\n");
        foreach (var element in page.Elements.Take(ApplyPrompt.MaxElements))
        {
            var options = element.OptionList.Count > 0 ? string.Join(" / ", element.OptionList.Take(25).Select(o => Text.Take(o, 50))) : "";
            builder.Append($"{element.Id} | {element.Kind} | {element.Type} | {Text.Take(element.Label.Replace('\n', ' '), 140)} | {(element.Required ? "required" : "")} | {Text.Take(element.Checked ? "[checked]" : element.Value, 60)} | {options} | {Text.Take(element.Error, 100)}{(element.Disabled ? " | disabled" : "")}{(element.Covered ? " | covered" : "")}\n");
        }
        return builder.ToString();
    }

    /// <summary>O texto é o começo (ou o todo, ou um pedaço) de algum valor permitido: nada que a IA invente passa.</summary>
    public static bool Backed(string text, IEnumerable<string> allowed, bool prefixOnly)
    {
        var wanted = ActionValidator.Fold(text);
        if (wanted.Length == 0) return false;
        foreach (var value in allowed)
        {
            var known = ActionValidator.Fold(value);
            if (known.Length == 0) continue;
            if (known.StartsWith(wanted, StringComparison.Ordinal)) return true;
            if (!prefixOnly && wanted.Length >= 2 && known.Length >= 2 && (known.Contains(wanted, StringComparison.Ordinal) || wanted.Contains(known, StringComparison.Ordinal))) return true;
        }
        return false;
    }

    /// <summary>Valores que o resgate pode digitar ou escolher: fatos do perfil (menos a carta) e respostas já dadas.</summary>
    public static List<string> Allowed(IReadOnlyList<CandidateFact> facts, IEnumerable<string> answered) =>
        facts.Where(f => f.Id != "cover_letter" && f.Value.Length is > 0 and <= 200).Select(f => f.Value).Concat(answered).Where(v => v.Length > 0).ToList();

    private static double Coordinate(JsonNode? node) => node is JsonValue v && double.TryParse(v.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)
        ? Math.Clamp(d, 0, 1000) : -1;

    /// <summary>Confere a resposta da IA contra a página e os valores permitidos. Tudo que foge das regras vira <see cref="RescueStep.Rejected"/>.</summary>
    public static RescueStep Validate(JsonObject reply, PageSnapshot page, IReadOnlyList<CandidateFact> facts, IReadOnlyList<string> allowed, Func<PageElement, string> questionText)
    {
        var status = Text.PyStr(reply["status"]).Trim().ToLowerInvariant();
        var notes = Text.Take(Text.PyStr(reply["notes"]).Trim(), 200);
        var op = Text.PyStr(reply["op"]).Trim().ToLowerInvariant();
        var id = Text.PyStr(reply["id"]).Trim();
        var factId = Text.PyStr(reply["fact"]).Trim();
        var text = Text.PyStr(reply["text"]).Trim();
        var x = Coordinate(reply["x"]);
        var y = Coordinate(reply["y"]);
        RescueStep Reject(string why) => new("act", notes, [], why);

        switch (status)
        {
            case "done": return new RescueStep("done", notes, []);
            case "give_up": return new RescueStep("give_up", notes, []);
            case "ask_user":
            {
                var target = page.Find(id);
                // Título de seção, botão ou link não é pergunta (Sólides, "Habilidades para a vaga": virava um campo aberto). Havendo campos
                // pendentes na tela, o fluxo normal os lê com as opções.
                if (target is { Kind: "button" or "link" })
                    return page.Elements.Any(e => e.Kind is "text" or "textarea" or "select" or "combobox" or "radio" && !e.Disabled && !e.Checked
                        && e.Value.Length == 0 && (e.Required || e.Error.Length > 0))
                        ? new RescueStep("handoff", notes, [])
                        : Reject($"ask_user: \"{Text.Take(target.Label, 40)}\" não é um campo; use o id do campo sem resposta");
                if (target is not null && SolidesResume.OnResume(page.Url) && !SolidesResume.JobField(target))
                    return Reject($"ask_user: \"{Text.Take(target.Label, 40)}\" é do currículo salvo, que a candidatura não altera");
                return target is null ? Reject($"ask_user: elemento {id} não existe")
                    : new RescueStep("ask_user", notes, [], Question: new OpenQuestion(target.Id, questionText(target), target.OptionList, true));
            }
            case "act": break;
            default: return Reject($"status desconhecido \"{status}\"");
        }

        PageElement? element = id.Length > 0 ? page.Find(id) : null;
        if (id.Length > 0 && element is null) return Reject($"elemento {id} não existe na página");
        if (element is { Disabled: true }) return Reject($"\"{Text.Take(element.Label, 40)}\" está desabilitado");
        if (element is not null && ActionValidator.SocialLink(element)) return Reject($"\"{element.Label}\" é o link da rede social da empresa");
        // Currículo salvo da Sólides: o resgate só clica em botão identificado, fecha e rola. Nada de digitar, escolher ou clicar por coordenada.
        if (SolidesResume.OnResume(page.Url) && (op is "type" or "pick_option" or "click_point" || op == "click" && element is null
            || op == "press" && !text.Equals("Escape", StringComparison.OrdinalIgnoreCase)))
            return Reject("no currículo salvo o resgate só clica em botão pelo id");
        if (SolidesResume.OnResume(page.Url) && element is not null && SolidesResume.Refusal(op, element) is { } saved)
            return Reject($"\"{Text.Take(element.Label, 40)}\" {saved}");

        switch (op)
        {
            case "click":
                if (element is null) return Reject("click sem elemento");
                if (element.Kind is "radio" or "checkbox" or "select" or "option")
                    return Reject($"\"{Text.Take(element.Label, 40)}\" responde uma pergunta: use ask_user");
                if (LooksLikeSend(element.Label)) return Reject($"\"{Text.Take(element.Label, 40)}\" envia a candidatura: o resgate não envia");
                if (LooksLikeOverwrite(element.Label)) return Reject($"\"{Text.Take(element.Label, 40)}\" substitui os dados guardados no site");
                return new RescueStep("act", notes, [new(new ApplyAction("click", element.Id, Reason: "rescue"))]);

            case "click_point":
                return x < 0 || y < 0 ? Reject("click_point sem coordenadas")
                    : new RescueStep("act", notes, [new(Direct: new RescueAction("click_point", x, y))]);

            case "type":
            {
                var value = text;
                var source = "";
                if (factId.Length > 0)
                {
                    var fact = facts.FirstOrDefault(f => f.Id == factId);
                    if (fact is null || fact.Id == "cover_letter" || fact.Value.Length == 0) return Reject($"fato {factId} não existe");
                    value = fact.Value;
                    source = $"fact:{fact.Id}";
                }
                else if (!Backed(text, allowed, prefixOnly: true)) return Reject($"\"{Text.Take(text, 40)}\" não vem do perfil nem de uma resposta sua");
                if (value.Length == 0) return Reject("type sem texto");
                if (element is not null)
                {
                    if (element.Type == "password") return Reject("não digito em campo de senha");
                    if (SensitiveFields.NeedsOwnAnswer(element)) return Reject($"\"{Text.Take(element.Label, 40)}\" é uma resposta sua (salário, anos ou nível): use ask_user");
                    if (element.Kind is "text" or "textarea" && source.Length > 0)
                        return new RescueStep("act", notes, [new(new ApplyAction("fill", element.Id, value, source, "rescue"))]);
                    // Controle personalizado (lista com busca): clica nele para o foco e digita.
                    return new RescueStep("act", notes, [new(new ApplyAction("click", element.Id, Reason: "rescue")), new(Direct: new RescueAction("type", Text: value))]);
                }
                if (x < 0 || y < 0) return Reject("type sem elemento nem ponto");
                return new RescueStep("act", notes, [new(Direct: new RescueAction("click_point", x, y)), new(Direct: new RescueAction("type", Text: value))]);
            }

            case "press":
                return Keys.Contains(text, StringComparer.OrdinalIgnoreCase)
                    ? new RescueStep("act", notes, [new(Direct: new RescueAction("press", Text: Keys.First(k => k.Equals(text, StringComparison.OrdinalIgnoreCase))))])
                    : Reject($"tecla \"{Text.Take(text, 20)}\" não é permitida (só {string.Join(", ", Keys)})");

            case "scroll":
                return text.Equals("up", StringComparison.OrdinalIgnoreCase) || text.Equals("down", StringComparison.OrdinalIgnoreCase)
                    ? new RescueStep("act", notes, [new(Direct: new RescueAction("scroll", Text: text.ToLowerInvariant()))])
                    : Reject("scroll precisa de up ou down");

            case "pick_option":
                return Backed(text, allowed, prefixOnly: false)
                    ? new RescueStep("act", notes, [new(Direct: new RescueAction("pick_option", Text: Text.Take(text, 80)))])
                    : Reject($"a opção \"{Text.Take(text, 40)}\" não vem do perfil nem de uma resposta sua: use ask_user");

            default:
                return Reject($"ação desconhecida \"{op}\"");
        }
    }

    /// <summary>
    /// Roda o resgate. <paramref name="answered"/> devolve as respostas já dadas nesta execução (fica atual a cada rodada).
    /// <see cref="RescueResult.Progressed"/>: a página mudou e a IA não desistiu; o laço normal continua dali.
    /// </summary>
    public async Task<RescueResult> TryAsync(IApplySession session, string reason, IReadOnlyList<CandidateFact> facts, Func<IReadOnlyList<string>> answered,
        Func<PageElement, string> questionText, IReadOnlyList<string> history, ApplyFiles files, TimeSpan settle, CancellationToken ct)
    {
        var start = (await session.SnapshotAsync(ct)).Fingerprint();
        var done = new List<string>();
        var local = new List<string>(history);
        int rejections = 0, idle = 0;
        string lastPrint = start;

        string Summary() => Text.Take(string.Join("; ", done), 300);
        for (var round = 1; round <= maxActions; round++)
        {
            ct.ThrowIfCancellationRequested();
            var page = await session.SnapshotAsync(ct);
            byte[] png;
            try { png = await session.ViewportScreenshotAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"Resgate: não consegui capturar a tela ({Text.Take(ex.Message, 120)})");
                return new RescueResult(false, "sem captura de tela", []);
            }
            var given = answered();
            var allowed = Allowed(facts, given);
            JsonObject reply;
            string model;
            try { (reply, model) = await see(Prompt(page, reason, facts, given, local, round), png, Schema(), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"Resgate: a IA não conseguiu olhar a página ({Text.Take(ex.Message, 160)})");
                // O que as rodadas anteriores já destravaram vale: o laço normal continua dali (vaga 2764: janela fechada, 503 na rodada seguinte).
                if (done.Count > 0 && page.Fingerprint() != start) return new RescueResult(true, Summary(), []);
                return new RescueResult(false, "a IA não respondeu", [], ex as Odradek.Core.Ai.AiUnavailableException);
            }

            var step = Validate(reply, page, facts, allowed, questionText);
            if (step.Rejected.Length > 0)
            {
                log($"Resgate ({model}): ignorado: {step.Rejected}");
                local.Add($"rescue: refused ({step.Rejected})");
                if (++rejections >= MaxRejections) return new RescueResult(false, $"a IA insistiu em ações não permitidas: {step.Rejected}", []);
                continue;
            }
            log($"Resgate {round} ({model}, {step.Status}): {step.Notes}");
            switch (step.Status)
            {
                case "give_up":
                    return new RescueResult(false, $"a IA desistiu: {step.Notes}", []);
                case "handoff":
                    return new RescueResult(true, "há campos sem resposta na tela: voltando ao preenchimento normal", []);
                case "ask_user":
                    // A página já andou nesta rodada: o fluxo normal lê todas as perguntas da etapa nova, com as opções.
                    if (done.Count > 0 && page.Fingerprint() != start) return new RescueResult(true, Summary(), []);
                    return new RescueResult(false, $"precisa da sua resposta: {step.Notes}", [step.Question!]);
                case "done":
                    var finished = (await session.SnapshotAsync(ct)).Fingerprint();
                    return finished != start ? new RescueResult(true, Summary().Length > 0 ? Summary() : step.Notes, [])
                        : new RescueResult(false, "a IA disse que terminou, mas a página não mudou", []);
            }

            foreach (var action in step.Actions)
            {
                var outcome = action.Page is { } pageAction
                    ? await session.ExecuteAsync(pageAction, files, ct)
                    : await session.RescueActAsync(action.Direct!, ct);
                var what = action.Page is { } p ? $"{p.Op} {p.Id}" : $"{action.Direct!.Op} {Text.Take(action.Direct.Text, 30)}".Trim();
                if (!outcome.Ok) { log($"Resgate: falhou {what}: {outcome.Detail}"); local.Add($"rescue: {what} failed ({Text.Take(outcome.Detail, 100)})"); break; }
                // O que foi clicado fica no log: sem isto não dá para saber se o clique acertou o botão.
                var target = action.Page is { } clicked ? $"\"{Text.Take(page.Find(clicked.Id)?.Label ?? "", 40)}\""
                    : action.Direct!.Op == "click_point" ? $"({action.Direct.X:0},{action.Direct.Y:0}) {outcome.Detail}" : "";
                log($"Resgate: executou {what} {target}".TrimEnd());
                local.Add($"rescue: {what}: {Text.Take(step.Notes, 100)}");
                done.Add(Text.Take($"{what}", 60));
                await Task.Delay(_pause(), ct);
            }
            await session.SettleAsync(settle, ct);
            var print = (await session.SnapshotAsync(ct)).Fingerprint();
            idle = print == lastPrint ? idle + 1 : 0;
            lastPrint = print;
            if (idle >= MaxIdle) return new RescueResult(print != start, print != start ? Summary() : "as ações não mudaram a página", []);
        }
        return lastPrint != start ? new RescueResult(true, Summary(), []) : new RescueResult(false, $"limite de {maxActions} ações sem a página mudar", []);
    }
}
