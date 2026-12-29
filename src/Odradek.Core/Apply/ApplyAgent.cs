using System.Text.Json.Nodes;

namespace Odradek.Core.Apply;

/// <summary>Como uma execução terminou (ou parou esperando o usuário).</summary>
public sealed record AgentOutcome(
    string State, string Detail, string Url, string Domain, string Model,
    IReadOnlyList<OpenQuestion> Questions, IReadOnlyList<(string Question, string Answer, string Source)> Filled, byte[]? Screenshot, bool SubmitClicked = false,
    bool Ineligible = false,
    /// <summary>O site pediu login depois de receber a sessão copiada: uma nova tentativa (com a sessão já no perfil) costuma passar.</summary>
    bool RetryWithSession = false);

public sealed class ApplyAgentOptions
{
    public int MaxSteps { get; init; } = 40;
    public TimeSpan MaxDuration { get; init; } = TimeSpan.FromMinutes(20);
    public TimeSpan ApprovalWait { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>Quanto a candidatura espera, com a página aberta, a resposta a uma pergunta; depois disso ela sai da fila e recomeça quando respondida.</summary>
    public TimeSpan QuestionWait { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan CookieWait { get; init; } = TimeSpan.FromSeconds(75);
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(8);
    /// <summary>Pausa entre ações, para a página reagir (e não parecer um robô apressado).</summary>
    public Func<TimeSpan> ActionPause { get; init; } = () => TimeSpan.FromMilliseconds(Random.Shared.Next(400, 1300));
    public bool ConfirmBeforeSubmit { get; init; } = true;
    /// <summary>Esperas com a página aberta quando nenhum modelo responde; a primeira passa da janela de um minuto das cotas.</summary>
    public IReadOnlyList<TimeSpan> AiRetryDelays { get; init; } = [TimeSpan.FromSeconds(65), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(120)];
    public bool AllowConsent { get; init; }
    /// <summary>Empresas e domínios bloqueados (<see cref="ScamGuard"/>).</summary>
    public string Blocklist { get; init; } = "";
    /// <summary>Você pediu de novo uma candidatura parada por pedido de dinheiro ou de banco: os avisos do texto não param mais.</summary>
    public bool RequestsReviewed { get; init; }
    /// <summary>Começo das respostas que o Assistente já deu a esta vaga: um rascunho restaurado pelo site é respondido de novo.</summary>
    public IReadOnlyList<string> PreviousAnswers { get; init; } = [];
    /// <summary>Descartar a vaga cujo formulário só aceita quem mora num lugar onde o candidato não mora.</summary>
    public bool DiscardIneligible { get; init; } = true;
    public int StallRepeats { get; init; } = 3;
    /// <summary>Passos seguidos sem tela, controle ou campo preenchido novo: a candidatura está girando em falso.</summary>
    public int NoProgressSteps { get; init; } = 5;
    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;
    /// <summary>Quanto a candidatura espera você resolver um captcha na janela da automação (zero = não mostra a janela).</summary>
    public TimeSpan CaptchaWait { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan CaptchaPoll { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>Intervalo entre as leituras enquanto a página ainda diz que está enviando; no máximo <see cref="ApplyAgent.MaxSendingPolls"/>.</summary>
    public TimeSpan SendingPoll { get; init; } = TimeSpan.FromSeconds(3);
}

/// <summary>O que o agente sabe da vaga.</summary>
public sealed record ApplyJob(long JobId, long RunId, string Title, string Company, string Url, string Description, string Location = "");

/// <summary>
/// O laço de uma candidatura: abre a vaga, e a cada passo confere captcha, login e confirmação (sem IA), preenche o que o motor da extensão
/// reconhece, pede à IA as próximas ações, valida, responde as perguntas (cache do usuário → Assistente → usuário) e executa.
/// O envio passa pela aprovação do usuário quando <see cref="ApplyAgentOptions.ConfirmBeforeSubmit"/> está ligado.
/// </summary>
public sealed class ApplyAgent(
    IApplySession session,
    Func<string, JsonObject, CancellationToken, Task<(JsonObject Reply, string Model)>> decide,
    ApplyAnswers answers,
    IReadOnlyList<CandidateFact> facts,
    ApplyFiles files,
    ApplyAgentOptions options,
    Action<string> log,
    Action<string, string> setTransientState,
    Func<IReadOnlyList<(string Question, string Answer, string Source)>, Task>? onApprovalNeeded = null,
    CaptchaSolver? captchaSolver = null,
    Action<IReadOnlyList<OpenQuestion>>? onQuestions = null,
    ApplyRescue? rescue = null,
    ApplyRecipes? recipes = null,
    Action<string, string>? saveDiagnostic = null)
{
    private bool _dumpedUnreadable;

    /// <summary>Uma vez por execução: guarda o HTML da página quando um rótulo saiu ilegível (a opção no lugar da pergunta), para corrigir a leitura.</summary>
    private async Task DumpUnreadableAsync(PageSnapshot page, CancellationToken ct)
    {
        if (saveDiagnostic is null || _dumpedUnreadable) return;
        // Também caixas soltas com rótulo curto sem pergunta ("Remota", "Presencial"): a pergunta de várias escolhas não foi lida.
        var looseBoxes = page.Elements.Where(e => e.Kind == "checkbox" && e.Label.Trim().Length is > 0 and <= 30 && !e.Label.Contains('—') && !e.Label.Contains('?')).ToList();
        // E caixas Sim/Não da mesma pergunta que não viraram uma escolha única ("2. Você já trabalhou...? — Sim").
        looseBoxes.AddRange(page.Elements.Where(e => e.Kind == "checkbox" && e.Label.Contains('—')
            && ActionValidator.Fold(e.Label.Split('—').Last()) is "sim" or "nao" or "yes" or "no"));
        var unreadable = page.Elements.Where(ActionValidator.UnreadableQuestion).Concat(looseBoxes.Count >= 2 ? looseBoxes : []).Distinct().ToList();
        if (unreadable.Count == 0) return;
        _dumpedUnreadable = true;
        try
        {
            var html = await session.PageHtmlAsync(ct);
            if (html.Length == 0) return;
            var name = $"pagina-rotulo-ilegivel-{DateTime.Now:yyyyMMdd-HHmmss}.html";
            saveDiagnostic(name, html);
            log($"Rótulo ilegível em {unreadable.Count} campo(s) ({string.Join(", ", unreadable.Take(4).Select(e => $"\"{Text.Take(e.Label, 30)}\""))}): página guardada em {name} para diagnóstico");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    private readonly HashSet<string> _dumpedChoices = new(StringComparer.Ordinal);

    /// <summary>Uma vez por campo: guarda a página com a lista aberta em que a opção pedida não foi achada.</summary>
    private void DumpRefusedChoice(string field, string html)
    {
        if (saveDiagnostic is null || !_dumpedChoices.Add(field)) return;
        var name = $"pagina-lista-sem-opcao-{DateTime.Now:yyyyMMdd-HHmmss}-{_dumpedChoices.Count}.html";
        try
        {
            saveDiagnostic(name, html);
            log($"Página com a lista guardada em {name} para diagnóstico");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private bool _dumpedCovered;

    /// <summary>Uma vez por execução: clique recusado por cobertura sem janela reconhecida guarda a página, para corrigir a leitura (vaga 2764).</summary>
    private async Task DumpCoveredAsync(PageSnapshot page, IReadOnlyList<string> rejected, CancellationToken ct)
    {
        if (saveDiagnostic is null || _dumpedCovered || page.Overlay.Length > 0 || !rejected.Any(r => r.Contains(ActionValidator.CoveredReason, StringComparison.Ordinal))) return;
        _dumpedCovered = true;
        try
        {
            var html = await session.PageHtmlAsync(ct);
            if (html.Length == 0) return;
            var name = $"pagina-coberta-{DateTime.Now:yyyyMMdd-HHmmss}.html";
            saveDiagnostic(name, html);
            log($"Página com o controle coberto guardada em {name} para diagnóstico");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    private readonly Dictionary<string, string> _buttonLabels = new(StringComparer.Ordinal);
    private readonly HashSet<string> _advanced = new(StringComparer.Ordinal);

    /// <summary>
    /// A IA às vezes repete o id do botão da etapa anterior, tirado do histórico (vaga 2766: "Avançar" mudou de id e nunca foi clicado):
    /// um clique num id que sumiu vai para o único botão com o mesmo rótulo.
    /// </summary>
    private AgentStep RemapStaleClicks(AgentStep step, PageSnapshot page)
    {
        var actions = step.Actions.Select(action =>
        {
            if (action.Op is not ("click" or "submit") || page.Find(action.Id) is not null || !_buttonLabels.TryGetValue(action.Id, out var label)) return action;
            var same = page.Elements.Where(e => e.Kind is "button" or "link" && !e.Disabled && !e.Covered && e.Label == label).ToList();
            return same.Count == 1 ? action with { Id = same[0].Id } : action;
        }).ToList();
        foreach (var button in page.Elements.Where(e => e.Kind is "button" or "link")) _buttonLabels[button.Id] = button.Label;
        return step with { Actions = actions };
    }

    /// <summary>
    /// Nada falta na etapa e a candidatura parou: o app clica no único "Avançar"/"Continuar" antes de chamar o resgate. Uma vez por estado da
    /// página, nunca com janela aberta e nunca num botão de envio.
    /// </summary>
    private async Task<bool> TryAdvanceAsync(PageSnapshot page, string print, ApplyFiles attachments, CancellationToken ct)
    {
        if (page.Overlay.Length > 0 || !_formPages.Contains(Path(page.Url)) || ActionValidator.Blockers(page).Count > 0) return false;
        var buttons = page.Elements.Where(e => e.Kind == "button" && !e.Disabled && !e.Covered
            && ActionValidator.Fold(e.Label) is "avancar" or "continuar" or "proximo" or "next" or "continue" && !ActionValidator.LooksLikeSubmit(e.Label)).ToList();
        if (buttons.Count != 1 || !_advanced.Add(print)) return false;
        log($"Nada falta nesta etapa: clicando em \"{buttons[0].Label}\"");
        await ActAsync(new ApplyAction("click", buttons[0].Id), page, attachments, ct);
        return true;
    }

    /// <summary>No currículo salvo da Sólides só se escreve o que é da vaga; a pretensão já gravada só muda pela sua resposta.</summary>
    private static string? ProtectedProfileWrite(ApplyAction action, PageSnapshot page)
    {
        if (!SolidesResume.OnResume(page.Url) || page.Find(action.Id) is not { } element) return null;
        if (SolidesResume.Refusal(action.Op, element) is { } why) return why;
        return action.Op == "fill" && element.Value.Trim().Length > 0 && element.Error.Length == 0 && action.Source != "user"
            ? "já está preenchido no seu currículo do site" : null;
    }

    private string _submittedPrint = "";
    private string _requisition = "";
    private bool _dumpedStall;
    private readonly HashSet<string> _reask = new(StringComparer.Ordinal);
    private readonly HashSet<string> _askedOnce = new(StringComparer.Ordinal);

    /// <summary>Todo travamento guarda a página e a lista de controles lidos: sem isso, cada falha nova exige outro build só para vê-la.</summary>
    private async Task DumpStalledAsync(CancellationToken ct)
    {
        if (saveDiagnostic is null || _dumpedStall) return;
        _dumpedStall = true;
        try
        {
            var html = await session.PageHtmlAsync(ct);
            var page = await session.SnapshotAsync(ct);
            var controls = string.Join("\n", page.Elements.Select(e => $"{e.Id} | {e.Kind} | {Text.Take(e.Label.Replace('\n', ' '), 100)} | {Text.Take(e.Value.Replace('\n', ' '), 60)}{(e.Disabled ? " | disabled" : "")}{(e.Covered ? " | covered" : "")}"));
            var name = $"pagina-travada-{DateTime.Now:yyyyMMdd-HHmmss}.html";
            saveDiagnostic(name, $"<!-- janela: {page.Overlay}\n{controls.Replace("--", "- -")}\n-->\n{html}");
            log($"Página travada guardada em {name} para diagnóstico");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    // ---- receitas: o que funcionou é anotado e comparado com a IA (sombra); só o clique de navegação numa página de vaga é executado ----
    private readonly List<RecipeObservation> _observed = [];
    private readonly Dictionary<string, IReadOnlyList<Recipe>> _trusted = new(StringComparer.Ordinal);
    private long _jobId;
    private string _pageKind = "form";
    private int _shadowSteps, _shadowCovered, _shadowDiverged;

    /// <summary>As receitas são um extra: um erro no banco delas nunca derruba a candidatura.</summary>
    private void Recipes(Action work)
    {
        if (recipes is null) return;
        try { work(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log($"Receitas: {Text.Take(ex.Message, 140)}"); }
    }

    /// <summary>A execução chegou à aprovação ou ao envio: o que ela fez e funcionou conta como confirmado para esta vaga.</summary>
    private void ConfirmRecipes() => Recipes(() =>
    {
        if (_observed.Count == 0) return;
        recipes!.Confirm(_jobId, _observed);
        log($"Receitas: {_observed.Select(o => (o.Domain, o.Kind, o.Label, o.Op, o.Source)).Distinct().Count()} passo(s) anotado(s) como funcionando nesta vaga");
        _observed.Clear();
    });

    /// <summary>Um campo cuja escrita o site recusou não ensina nada: sai das anotações desta execução.</summary>
    private void PruneRejectedRecipes(PageSnapshot page)
    {
        if (_observed.Count == 0) return;
        var refused = page.Elements.Where(e => e.Error.Length > 0).Select(e => (e.Kind, ApplyRecipes.LabelKey(e.Label))).ToHashSet();
        if (refused.Count > 0) _observed.RemoveAll(o => o.Op is "fill" or "choose" or "answer" && refused.Contains((o.Kind, o.Label)));
    }

    private IReadOnlyList<Recipe> TrustedFor(string url)
    {
        var domain = PageDetectors.RegistrableDomain(url);
        if (_trusted.TryGetValue(domain, out var trusted)) return trusted;
        _trusted[domain] = []; // se a leitura falhar, o erro aparece uma vez e não a cada passo
        Recipes(() => _trusted[domain] = recipes!.TrustedFor(domain));
        return _trusted[domain];
    }

    private readonly HashSet<string> _recipeTriedOn = new(StringComparer.Ordinal);
    private (string Print, RecipeObservation Seen)? _lastRecipe;
    public int RecipeClicks { get; private set; }

    /// <summary>
    /// Clique de navegação por receita, sem chamar a IA (<see cref="ApplyRecipes.PostingClick"/>). Uma vez por página: se a página não mudar,
    /// a receita ganha uma falha (a terceira a desliga) e a IA decide o mesmo passo. Devolve true quando clicou.
    /// </summary>
    private async Task<bool> TryRecipeClickAsync(PageSnapshot page, int step, CancellationToken ct)
    {
        if (recipes is null) return false;
        var print = page.Fingerprint();
        if (_lastRecipe is { } last)
        {
            _lastRecipe = null;
            if (last.Print == print)
            {
                Recipes(() => recipes.Fail(last.Seen));
                _observed.Remove(last.Seen);
                log($"Receita: o clique em \"{last.Seen.Label}\" não mudou a página; a IA decide este passo");
            }
        }
        if (!_recipeTriedOn.Add(print)) return false;
        if (ApplyRecipes.PostingClick(TrustedFor(page.Url), page) is not { } pick) return false;
        log($"Passo {step} (receita): clique em \"{Text.Take(pick.Action.Reason, 60)}\" (página de vaga; {pick.Recipe.Confirmations} vagas confirmaram), sem chamar a IA");
        _pageKind = "posting";
        var before = _observed.Count;
        await ActAsync(pick.Action, page, files, ct);
        if (_observed.Count > before) _lastRecipe = (print, _observed[^1]);
        RecipeClicks++;
        return true;
    }

    /// <summary>Compara o que as receitas confiáveis do site fariam nesta página com o que a IA decidiu (já validado). Só registra no log.</summary>
    private void ShadowRecipes(PageSnapshot page, ActionValidator.Result ai, IReadOnlySet<string> failed) => Recipes(() =>
    {
        var trusted = TrustedFor(page.Url);
        var proposal = ActionValidator.Validate(ApplyRecipes.Propose(trusted, page, facts), page, facts, options.AllowConsent, failed);
        var comparison = ApplyRecipes.Compare(ApplyRecipes.Signature(ai, page), ApplyRecipes.Signature(proposal, page));
        if (comparison.Ai == 0 && comparison.Recipe == 0) return;
        _shadowSteps++;
        if (comparison.Covers) _shadowCovered++;
        if (comparison.Diverges) _shadowDiverged++;
        log($"Receitas (sombra): IA {comparison.Ai} ação(ões), receitas {comparison.Recipe}; " +
            (comparison.Covers ? "as receitas cobririam este passo" : comparison.Ai == 0 ? "a IA não decidiu nada aqui" : "as receitas não cobrem tudo")
            + (comparison.OnlyAi.Count > 0 ? $"; só a IA: {Text.Take(string.Join(", ", comparison.OnlyAi), 160)}" : "")
            + (comparison.OnlyRecipe.Count > 0 ? $"; só a receita: {Text.Take(string.Join(", ", comparison.OnlyRecipe), 160)}" : ""));
    });

    private int _rescues;

    /// <summary>
    /// Última tentativa antes de travar: a IA vê a tela e opera a página uma ação por vez (<see cref="ApplyRescue"/>).
    /// <c>Resumed</c> = a página andou e o laço continua; <c>Outcome</c> = há pergunta para o usuário; senão <c>Note</c> diz por que não deu.
    /// </summary>
    private async Task<(bool Resumed, AgentOutcome? Outcome, string Note)> RescueAsync(string reason, CancellationToken ct)
    {
        if (rescue is null || _rescues >= ApplyRescue.MaxRescuesPerRun) return (false, null, "");
        _rescues++;
        log($"Resgate com a IA ({_rescues}/{ApplyRescue.MaxRescuesPerRun}): {Text.Take(reason, 160)}");
        setTransientState(ApplyStates.Running, "resgate com a IA: tentando destravar a página");
        // No site que guarda os currículos o resgate não envia arquivo: a escolha do cartão (ou o envio único) é do laço principal.
        // Na Sólides também não: importar o arquivo substitui o que já está cadastrado.
        var rescueFiles = StoredResumes.Applies(session.CurrentUrl) || PageDetectors.RegistrableDomain(session.CurrentUrl) == "solides.com.br"
            ? files with { ResumePath = null } : files;
        var result = await rescue.TryAsync(session, reason, facts, () => _filled.Select(f => f.Answer).Where(a => a.Length > 0).ToList(),
            element => answers.QuestionText(element), _history, rescueFiles, options.Settle, ct);
        if (result.Questions.Count > 0)
        {
            var detail = $"{result.Questions.Count} pergunta(s) que o perfil não responde (vista no resgate)";
            return (false, await Outcome(ApplyStates.Question, detail, ct, questions: result.Questions), "");
        }
        if (result.Progressed)
        {
            log($"Resgate funcionou: {result.Summary}");
            _history.Add($"rescue by vision: {result.Summary}");
            return (true, null, "");
        }
        log($"Resgate não resolveu: {result.Summary}");
        // IA fora do ar sem nada destravado: a fila tenta de novo mais tarde. Depois do envio não: recomeçar podia enviar duas vezes.
        if (result.Outage is { } outage && !_submitClicked)
        {
            await DumpStalledAsync(ct); // a fila volta para "pendente" sem passar por Outcome: sem isto a página que travou se perde
            throw outage;
        }
        return (false, null, $"; resgate com a IA: {result.Summary}");
    }

    /// <summary>Tentativas de resolver captcha com a IA por candidatura; depois disso vai para o usuário.</summary>
    public const int MaxCaptchaAttempts = 2;
    private int _captchaAttempts;

    /// <summary>true = a IA resolveu (o laço continua); false = a candidatura vai para o usuário.</summary>
    private async Task<bool> TryCaptchaAsync(string reason, CancellationToken ct)
    {
        if (captchaSolver is not null && _captchaAttempts < MaxCaptchaAttempts)
        {
            _captchaAttempts++;
            log($"Captcha: {reason}. Tentando resolver com a IA ({_captchaAttempts}/{MaxCaptchaAttempts})");
            var solved = await captchaSolver.TrySolveAsync(session, ct);
            await session.SettleAsync(options.Settle, ct);
            if (solved)
            {
                _history.Add("a verification challenge was solved; continue the application");
                return true;
            }
        }
        return await UserSolvesCaptchaAsync(reason, ct);
    }

    private int _captchaHandoffs;
    private DateTime _started;

    public const int MaxSendingPolls = 40;

    private const int MaxUnchangedPolls = 5;

    /// <summary>Nada para ler nem clicar, e não é um desafio: a página ainda está carregando.</summary>
    private static bool BlankPage(PageSnapshot page) =>
        page.Elements.Count == 0 && page.Text.Trim().Length < 40 && PageDetectors.Captcha(page).Length == 0;

    /// <summary>
    /// O captcha vai para você na própria janela da automação: ela aparece na tela, a candidatura espera (com a página aberta) até o desafio
    /// sumir e então a janela volta a se esconder e o passo continua. Sem janela para mostrar, ou sem resposta no prazo, devolve false.
    /// </summary>
    private async Task<bool> UserSolvesCaptchaAsync(string reason, CancellationToken ct)
    {
        if (options.CaptchaWait <= TimeSpan.Zero || _captchaHandoffs >= 3) return false;
        if (!await session.ShowWindowAsync(true, ct)) return false;
        _captchaHandoffs++;
        log($"Captcha ({reason}): a janela da automação está na tela; resolva o desafio nela e a candidatura continua sozinha");
        setTransientState(ApplyStates.NeedsCaptcha, $"resolva o captcha na janela que abriu ({reason})");
        var waitStarted = options.UtcNow();
        var solved = false;
        try
        {
            while (options.UtcNow() - waitStarted < options.CaptchaWait)
            {
                await Task.Delay(options.CaptchaPoll, ct);
                var page = await session.SnapshotAsync(ct);
                if (PageDetectors.Captcha(page).Length == 0 && !PageDetectors.CaptchaBlocksPage(page)) { solved = true; break; }
            }
        }
        finally
        {
            try { await session.ShowWindowAsync(false, CancellationToken.None); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        _started += options.UtcNow() - waitStarted; // o tempo esperando você não conta no limite da candidatura
        if (!solved)
        {
            log("Captcha sem resolução no prazo");
            return false;
        }
        log("Captcha resolvido por você; continuando");
        setTransientState(ApplyStates.Running, "captcha resolvido; continuando");
        _history.Add("the user solved the verification challenge; continue the application from this page");
        await session.SettleAsync(options.Settle, ct);
        return true;
    }

    private int _gateOpens;

    /// <summary>Quantas leituras a verificação do Jobicy tem para passar sozinha antes de a janela ir para a tela.</summary>
    private const int GatePolls = 5;

    /// <summary>null = nada a fazer aqui; "" = deu um passo; texto = a candidatura para com esse motivo.</summary>
    private async Task<string?> PassJobicyGateAsync(PageSnapshot page, ApplyFiles files, CancellationToken ct)
    {
        async Task ClickAsync(PageElement button)
        {
            log($"Jobicy: \"{button.Label}\"");
            var clicked = await session.ExecuteAsync(new ApplyAction("click", button.Id), files, ct);
            if (!clicked.Ok) log($"Falhou: click \"{button.Label}\": {clicked.Detail}");
            await session.SettleAsync(options.Settle, ct);
        }

        if (JobicyGate.Guest(page) is { } guest) { await ClickAsync(guest); return ""; }
        if (JobicyGate.Continue(page) is not { } next)
        {
            if (JobicyGate.Trigger(page) is not { } trigger || _gateOpens >= 3) return null;
            _gateOpens++;
            await ClickAsync(trigger);
            return "";
        }

        var shown = false;
        var waitStarted = options.UtcNow();
        try
        {
            for (var poll = 0; next.Disabled; poll++)
            {
                if (poll == GatePolls)
                {
                    const string ask = "o Jobicy pede uma verificação: marque-a na janela (em \"Try again\", se falhou)";
                    if (options.CaptchaWait > TimeSpan.Zero) shown = await session.ShowWindowAsync(true, ct);
                    if (!shown) break;
                    log($"Jobicy: {ask}; a candidatura continua sozinha quando o \"Continue\" liberar");
                    setTransientState(ApplyStates.NeedsCaptcha, ask);
                    waitStarted = options.UtcNow();
                }
                if (shown && options.UtcNow() - waitStarted >= options.CaptchaWait) break;
                await Task.Delay(options.CaptchaPoll, ct);
                page = await session.SnapshotAsync(ct);
                if (JobicyGate.Continue(page) is not { } now) return ""; // a janela fechou: o próximo passo lê de novo
                next = now;
            }
        }
        finally
        {
            if (shown)
            {
                try { await session.ShowWindowAsync(false, CancellationToken.None); } catch (Exception ex) when (ex is not OperationCanceledException) { }
                _started += options.UtcNow() - waitStarted;
                setTransientState(ApplyStates.Running, "continuando");
            }
        }
        if (next.Disabled) return "a verificação do Jobicy não passou na janela da automação: abra a vaga no seu navegador e siga de lá";

        await ClickAsync(next);
        // O site da empresa abre em outra aba: espera a troca antes de ler de novo.
        for (var poll = 0; poll < GatePolls && JobicyGate.OnPosting(await session.SnapshotAsync(ct)); poll++) await Task.Delay(options.CaptchaPoll, ct);
        return "";
    }

    private readonly List<string> _history = [];
    private readonly List<(string Question, string Answer, string Source)> _filled = [];
    private string _model = "";

    public async Task<AgentOutcome> RunAsync(ApplyJob job, CancellationToken ct)
    {
        _started = options.UtcNow();
        answers.Job = job;
        answers.Declared = facts.Where(f => f.Id is "cfg:candidate_gender" or "cfg:candidate_race" or "cfg:candidate_pcd" && f.Value.Trim().Length > 0)
            .ToDictionary(f => f.Id, f => f.Value.Trim(), StringComparer.Ordinal);
        _jobId = job.JobId;
        var jobBlock = $"Job being applied to: {job.Title} at {job.Company}.\nJob description (excerpt):\n{Text.Take(job.Description, 1500)}";
        var triedCookies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lastPrints = new List<string>();
        var idleSteps = 0;
        var submits = 0;
        var stepsSinceSubmit = 0;

        var jobUrl = PageDetectors.CanonicalJobUrl(job.Url);
        log(jobUrl == job.Url ? $"Abrindo {job.Url}" : $"Abrindo {jobUrl} (página logada da vaga)");
        await session.GotoAsync(jobUrl, ct);
        for (var step = 1; step <= options.MaxSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            if (options.UtcNow() - _started > options.MaxDuration) return await Outcome(ApplyStates.Stalled, "tempo máximo da candidatura esgotado", ct);
            await session.SettleAsync(options.Settle, ct);
            var page = await session.SnapshotAsync(ct);

            // Aba nova (o "Apply" de um agregador) ainda em branco: lida cedo, a IA concluía que não há candidatura online (vaga 3489).
            for (var poll = 0; poll < MaxUnchangedPolls && BlankPage(page); poll++)
            {
                await Task.Delay(options.SendingPoll, ct);
                await session.SettleAsync(options.Settle, ct);
                page = await session.SnapshotAsync(ct);
            }

            answers.Observe(page);

            // Depois do envio, nada é concluído (nem a janela fechada) enquanto a página disser que ainda está enviando.
            if (submits > 0 && PageDetectors.Sending(page))
            {
                log("Envio em andamento: esperando a página terminar");
                for (var poll = 0; poll < MaxSendingPolls && PageDetectors.Sending(page); poll++)
                {
                    await Task.Delay(options.SendingPoll, ct);
                    page = await session.SnapshotAsync(ct);
                }
                if (PageDetectors.Sending(page))
                    return await Outcome(ApplyStates.Manual, "o envio não terminou: confira no site se a candidatura chegou antes de repetir", ct);
            }

            // O clique de envio pode demorar a trocar a tela, sem "Sending…": lida cedo, a IA "corrigia" o formulário já enviado.
            if (submits > 0 && _submittedPrint.Length > 0 && !SolidesResume.OnResume(page.Url))
                for (var poll = 0; poll < MaxUnchangedPolls && page.Fingerprint() == _submittedPrint && page.Elements.All(e => e.Error.Length == 0); poll++)
                {
                    await Task.Delay(options.SendingPoll, ct);
                    page = await session.SnapshotAsync(ct);
                }

            // Currículo da Sólides: depois de um envio, só se age de novo quando a tela mudar, senão o mesmo botão era clicado duas vezes.
            if (submits > 0 && SolidesResume.OnResume(page.Url) && _submittedPrint.Length > 0)
            {
                for (var poll = 0; poll < MaxSendingPolls && page.Fingerprint() == _submittedPrint; poll++)
                {
                    await Task.Delay(options.SendingPoll, ct);
                    page = await session.SnapshotAsync(ct);
                }
                if (page.Fingerprint() == _submittedPrint)
                    return await Outcome(ApplyStates.Manual, "enviada, mas a página não mudou; confira no site se a candidatura chegou antes de repetir", ct);
                _submittedPrint = "";
            }

            // O Workday liga vagas umas às outras: um clique errado levava ao formulário de outra vaga (vaga 3027).
            if (PageDetectors.Requisition(page.Url) is { Length: > 0 } requisition)
            {
                if (_requisition.Length == 0) _requisition = requisition;
                else if (!requisition.Equals(_requisition, StringComparison.OrdinalIgnoreCase))
                    return await Outcome(ApplyStates.Manual, $"a página mudou para outra vaga ({requisition}, a desta candidatura é {_requisition}): nada foi enviado por ela", ct);
            }

            if (ScamGuard.Listed(options.Blocklist, job.Company, page.Url) is { Length: > 0 } banned)
                return await Outcome(ApplyStates.Manual, $"{ScamGuard.Marker}: \"{banned}\" está na sua lista de bloqueio", ct);
            if (!options.RequestsReviewed && ScamGuard.Request(page) is { Length: > 0 } demand)
                return await Outcome(ApplyStates.Manual, $"{ScamGuard.Marker}: a página pede dinheiro ou dados bancários (\"{demand}\"). Só repita se tiver certeza", ct);

            if (PageDetectors.AffirmativeDeclaration(page))
                return await Outcome(ApplyStates.Manual, "vaga afirmativa: continuar é declarar que você atende ao requisito; decida e conclua no seu navegador", ct);

            // A porta do Jobicy tem passos conhecidos e uma verificação própria: antes do tratamento geral de captcha e de login.
            if (JobicyGate.OnPosting(page) && await PassJobicyGateAsync(page, files, ct) is { } gate)
            {
                if (gate.Length == 0) continue;
                return await Outcome(ApplyStates.Manual, gate, ct, page.Url);
            }

            // 1. Desafios: nunca resolvidos pelo agente. A candidatura passa para você, no seu navegador (com a extensão e os seus logins).
            // Só o desafio que toma a página; a caixinha embutida num formulário é tratada na hora de enviar esse formulário.
            if (PageDetectors.CaptchaBlocksPage(page))
            {
                var captcha = PageDetectors.Captcha(page) is { Length: > 0 } reason ? reason : "verificação de segurança";
                if (await TryCaptchaAsync(captcha, ct)) continue;
                return await Outcome(ApplyStates.Manual, $"captcha ({captcha}): continue no seu navegador", ct);
            }

            // 2. Confirmação observada na página. Só vale depois de um envio nosso: a revisão de alguns sites ("Verificar sua
            //    candidatura", com frases de privacidade do tipo "empresas para as quais você se candidatou") parece confirmação sem ser.
            if (submits > 0 && PageDetectors.Confirmation(page))
                return await Outcome(ApplyStates.Submitted, "mensagem de candidatura enviada na página", ct, page.Url);
            // Depois do envio feito pelo agente num formulário de candidatura, muitos sites levam à lista de vagas sem mensagem.
            if (submits > 0 && _submittedFrom is { } from && Path(page.Url) != Path(from) && PageDetectors.JobListing(page)
                && !page.Elements.Any(e => e.Error.Length > 0))
                return await Outcome(ApplyStates.Submitted, "depois do envio o site levou para a lista de vagas (sem mensagem de confirmação)", ct, page.Url);

            // O site diz que a candidatura já existe (Workday): não há formulário, e a IA tomava por confirmação até travar.
            if (submits == 0 && PageDetectors.AlreadyApplied(page))
                return await Outcome(ApplyStates.Manual, "o site diz que você já se candidatou a esta vaga; confira lá", ct, page.Url);

            // 3. Login: cookies da extensão uma vez por domínio; sem eles, o usuário entra no site pelo navegador dele.
            if (PageDetectors.LoginWall(page))
            {
                var login = await HandleLoginAsync(page, jobUrl, triedCookies, ct);
                if (login is not null) return login;
                continue;
            }

            var print = page.Fingerprint();

            // 4. Travou: a mesma página, igual, várias vezes.
            lastPrints.Add(print);
            if (lastPrints.Count >= options.StallRepeats && lastPrints.TakeLast(options.StallRepeats).Distinct().Count() == 1)
            {
                var stalled = (page.Overlay.Length > 0
                    ? $"a página não mudou depois das últimas ações (há uma janela aberta sobre ela: \"{Text.Take(page.Overlay, 60)}\")"
                    : "a página não mudou depois das últimas ações") + _postponed;
                // Desafio na tela depois de um clique (o Turnstile em janela da InHire, depois de "Continuar inscrição"): é o captcha que segura.
                if (PageDetectors.Captcha(page) is { Length: > 0 } stallCaptcha)
                {
                    if (await TryCaptchaAsync(stallCaptcha, ct)) { lastPrints.Clear(); idleSteps = 0; continue; }
                    return await Outcome(ApplyStates.Manual, $"captcha ({stallCaptcha}): continue no seu navegador", ct);
                }
                if (await TryAdvanceAsync(page, print, files, ct)) { lastPrints.Clear(); idleSteps = 0; continue; }
                var (resumed, asked, note) = await RescueAsync(stalled, ct);
                if (asked is not null) return asked;
                if (resumed) { lastPrints.Clear(); idleSteps = 0; continue; }
                return await Outcome(ApplyStates.Stalled, stalled + note, ct);
            }
            // Ou muda sem sair do lugar (o mesmo erro vai e volta, os mesmos campos continuam faltando).
            idleSteps = Advanced(page) ? 0 : idleSteps + 1;
            if (idleSteps >= options.NoProgressSteps)
            {
                var errors = page.Elements.Where(e => e.Error.Length > 0).DistinctBy(e => e.Error).Take(3)
                    .Select(e => $"{Text.Take(e.Label, 40)}: {Text.Take(e.Error, 80)}").ToList();
                var idle = $"a candidatura parou de avançar ({idleSteps} passos sem nada novo na tela)"
                    + (errors.Count > 0 ? $"; erros na página: {string.Join("; ", errors)}" : "") + _postponed;
                if (PageDetectors.Captcha(page) is { Length: > 0 } idleCaptcha)
                {
                    if (await TryCaptchaAsync(idleCaptcha, ct)) { lastPrints.Clear(); idleSteps = 0; continue; }
                    return await Outcome(ApplyStates.Manual, $"captcha ({idleCaptcha}): continue no seu navegador", ct);
                }
                if (await TryAdvanceAsync(page, print, files, ct)) { lastPrints.Clear(); idleSteps = 0; continue; }
                var (resumed, asked, note) = await RescueAsync(idle, ct);
                if (asked is not null) return asked;
                if (resumed) { lastPrints.Clear(); idleSteps = 0; continue; }
                return await Outcome(ApplyStates.Stalled, idle + note, ct);
            }

            // 6. Clique de vaga já conhecido do site (receita confiável): dispensa a IA neste passo.
            if (await TryRecipeClickAsync(page, step, ct)) continue;

            // 6b. A IA decide o passo.
            // Na etapa do currículo salvo da Sólides a IA não é chamada: nada lá é para escrever, e o botão é conhecido.
            var agentStep = SolidesResume.Step(page);
            if (agentStep is null)
            {
                var prompt = ApplyPrompt.Build(job.Title, job.Company, job.Url, page, facts, _history, options.AllowConsent, ApplyPrompt.SiteHint(page.Url));
                // A resposta pode levar minutos (modelo lento, reserva): sem esta linha a candidatura parece parada.
                log($"Passo {step}: consultando a IA");
                var (reply, model) = await decide(prompt, ApplyPrompt.Schema(), ct);
                _model = model;
                agentStep = RemapStaleClicks(ApplyPrompt.Parse(reply), page);
            }
            _pageKind = agentStep.PageKind;
            log($"Passo {step} ({agentStep.PageKind}): {agentStep.Notes}");

            switch (agentStep.PageKind)
            {
                case "closed": return await Outcome(ApplyStates.Manual, "a vaga foi encerrada ou removida", ct);
                case "no_online_apply" when PageDetectors.ApplyButton(page) is { } applyButton && !_disputedNoApply:
                    // A IA às vezes toma "candidatar-se no site da empresa" por "sem candidatura online": com o botão na tela, ele é clicado.
                    _disputedNoApply = true;
                    log($"A IA achou que não há candidatura online, mas a página tem \"{Text.Take(applyButton.Label, 60)}\": seguindo por ele");
                    _history.Add($"the page has the apply button [{applyButton.Id}] \"{Text.Take(applyButton.Label, 60)}\" (it applies on the company site): it was clicked");
                    var opened = await session.ExecuteAsync(new ApplyAction("click", applyButton.Id), files, ct);
                    if (!opened.Ok) log($"Falhou: click \"{Text.Take(applyButton.Label, 60)}\": {opened.Detail}");
                    continue;
                case "no_online_apply": return await Outcome(ApplyStates.Manual, "a vaga não tem candidatura online (só e-mail ou nada)", ct);
                case "captcha":
                    if (await TryCaptchaAsync("a IA viu um desafio de verificação", ct)) continue;
                    return await Outcome(ApplyStates.Manual, "captcha (a IA viu um desafio de verificação): continue no seu navegador", ct);
                case "login" when PageDetectors.GuestOption(page) is { } guest && guest.Kind is "button" or "link" && _guestTried.Add(guest.Id):
                    // Login opcional: a página oferece continuar sem conta (ou com o próprio currículo).
                    log($"A IA viu um login, mas a página oferece \"{Text.Take(guest.Label, 60)}\": seguindo sem conta");
                    _history.Add($"login is optional here: clicked [{guest.Id}] \"{Text.Take(guest.Label, 60)}\" to continue without an account");
                    var guestClick = await session.ExecuteAsync(new ApplyAction("click", guest.Id), files, ct);
                    if (!guestClick.Ok) log($"Falhou: click \"{Text.Take(guest.Label, 60)}\": {guestClick.Detail}");
                    continue;
                case "login" when PageDetectors.GuestOption(page) is { Kind: "file" } && _loginOverrides++ < 2:
                    // Há um campo para enviar o currículo: o formulário segue sem login; a IA olha de novo com essa dica (no máximo 2 vezes).
                    _history.Add("login is optional here: the page has a resume upload field, so fill the application form without logging in");
                    continue;
                case "login" when PageDetectors.PerCompanyAccount(PageDetectors.SiteKey(page.Url)) && !page.HasPasswordField
                    && PageDetectors.ApplyButton(page) is { } entry && _guestTried.Add(entry.Id):
                    // A página da vaga no Workday tem "Sign In" no cabeçalho e a IA toma por login. Copiar os cookies ali gravava uma sessão
                    // anônima por cima do login feito no navegador da automação.
                    log($"A IA viu um login, mas a página não pede senha e tem \"{Text.Take(entry.Label, 60)}\": seguindo por ele");
                    _history.Add($"this is the job posting, not a login page: clicked [{entry.Id}] \"{Text.Take(entry.Label, 60)}\"");
                    var entered = await session.ExecuteAsync(new ApplyAction("click", entry.Id), files, ct);
                    if (!entered.Ok) log($"Falhou: click \"{Text.Take(entry.Label, 60)}\": {entered.Detail}");
                    continue;
                case "login":
                {
                    var login = await HandleLoginAsync(page, jobUrl, triedCookies, ct);
                    if (login is not null) return login;
                    continue;
                }
                case "confirmation" when submits > 0 && !page.Elements.Any(e => e.Required && e.Value.Length == 0 && e.Kind is "text" or "textarea"):
                    // A palavra da IA não basta se a tela ainda está mudando: lê de novo antes de fechar.
                    await session.SettleAsync(options.Settle, ct);
                    await Task.Delay(options.SendingPoll, ct);
                    var after = await session.SnapshotAsync(ct);
                    if (after.Fingerprint() != page.Fingerprint() || PageDetectors.Sending(after)) continue;
                    return await Outcome(ApplyStates.Submitted, "a página confirmou a candidatura", ct, page.Url);
            }

            // Uma "confirmação" que aparece antes de qualquer envio nosso é, na prática, a revisão do formulário (o site pede para conferir
            // e enviar): vale como formulário. Nada é escrito sem passar pela validação: cada valor cita um fato e aparece no registro.
            var formPage = agentStep.PageKind is "form" or "review" || agentStep.PageKind is "confirmation" && submits == 0;
            if (formPage && await ResidenceBlockAsync(page, ct) is { } excluded) return await Outcome(ApplyStates.Cancelled, excluded, ct, ineligible: true);
            if (formPage) _formPages.Add(Path(page.Url));

            CountRejectedWrites(page);
            PruneRejectedRecipes(page);
            var failed = page.Elements.Where(e => _failures.ContainsKey(FieldKey(page, e.Id))).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            var failuresBefore = _failures.Values.Sum();
            var checkedStep = ActionValidator.Validate(agentStep, page, facts, options.AllowConsent, failed);
            await DumpUnreadableAsync(page, ct);
            if (formPage)
            {
                var targeted = agentStep.Actions.Where(a => a.Op is not ("click" or "submit")).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var element in page.Elements.Where(e => SensitiveFields.NeedsOwnAnswer(e) && !e.Disabled && !(e.Covered && page.Overlay.Length > 0)
                    && (e.Required || e.Value.Length > 0 || targeted.Contains(e.Id)) && !(e.Error.Length == 0 && _own.Contains(FieldKey(page, e.Id)))))
                    if (!checkedStep.ToAnswer.Contains(element)) checkedStep.ToAnswer.Add(element);
                // Campo obrigatório ainda vazio que a IA não tocou (vaga 2188, Indeed: "Qual o último segmento trabalhado?" e "Como você chegou até a
                // vaga?" ficaram em "Selecione uma opção" enquanto a IA repetia o campo já preenchido): vai para a resposta (perfil, Assistente ou você),
                // senão o passo se repete até travar. Só o que a página marca como obrigatório e deixou vazio.
                foreach (var element in page.Elements.Where(e => (e.Required || e.Error.Length > 0) && e.Value.Length == 0 && !e.Checked && !e.Disabled && e.Kind is "text" or "textarea" or "select" or "combobox" or "radio"
                    && !(e.Covered && page.Overlay.Length > 0) && !(e.Error.Length == 0 && _own.Contains(FieldKey(page, e.Id)))))
                    if (!checkedStep.ToAnswer.Contains(element) && !checkedStep.Ready.Any(a => a.Id == element.Id)) checkedStep.ToAnswer.Add(element);
                // Pergunta opcional que a IA deixou de lado: não é ignorada em silêncio.
                foreach (var element in page.Elements.Where(e => !e.Required && e.Value.Length == 0 && !e.Checked && !e.Disabled && e.Label.Contains('?')
                    && e.Kind is "text" or "textarea" or "select" or "combobox" or "radio" && !(e.Covered && page.Overlay.Length > 0)
                    && !_own.Contains(FieldKey(page, e.Id)) && !_askedOnce.Contains(FieldKey(page, e.Id))))
                    if (!checkedStep.ToAnswer.Contains(element) && !checkedStep.Ready.Any(a => a.Id == element.Id)) checkedStep.ToAnswer.Add(element);
                // O que você acabou de responder volta, mesmo que a página não o marque como obrigatório: senão a resposta se perdia.
                foreach (var element in page.Elements.Where(e => e.Value.Length == 0 && !e.Checked && !e.Disabled && _reask.Remove(FieldKey(page, e.Id))))
                    if (!checkedStep.ToAnswer.Contains(element) && !checkedStep.Ready.Any(a => a.Id == element.Id)) checkedStep.ToAnswer.Add(element);
                // Cargo pretendido e resumo das qualificações, opcionais: a IA só os preenchia se por acaso os escolhesse. Uma tentativa por campo;
                // sem resposta do perfil ele fica em branco, sem perguntar (só o obrigatório segura a candidatura).
                foreach (var element in page.Elements.Where(e => SensitiveFields.IsUsefulOptional(e) && !(e.Covered && page.Overlay.Length > 0)
                    && !_own.Contains(FieldKey(page, e.Id)) && _optionalTried.Add(FieldKey(page, e.Id))))
                    if (!checkedStep.ToAnswer.Contains(element)) checkedStep.ToAnswer.Add(element);
                // Pretensão salarial com PJ/CLT ao lado: as duas vão juntas para você, mesmo com uma opção já marcada.
                if (checkedStep.ToAnswer.Any(SensitiveFields.IsSalary))
                    foreach (var element in page.Elements.Where(e => SensitiveFields.IsContractChoice(e) && !e.Disabled && !(e.Covered && page.Overlay.Length > 0)))
                        if (!checkedStep.ToAnswer.Contains(element)) checkedStep.ToAnswer.Add(element);
            }
            if (SolidesResume.OnResume(page.Url))
            {
                // Currículo salvo: o que a IA ou o laço acima juntaram fora do que é da vaga não é respondido nem escrito.
                checkedStep.ToAnswer.RemoveAll(e => !SolidesResume.JobField(e));
                var missing = page.Overlay.Length == 0 ? SolidesResume.Missing(page) : [];
                if (missing.Count > 0)
                {
                    // Campo salvo pode demorar a aparecer preenchido: só vale se continuar vazio numa segunda leitura.
                    await session.SettleAsync(options.Settle, ct);
                    await Task.Delay(options.SendingPoll, ct);
                    missing = SolidesResume.Missing(await session.SnapshotAsync(ct));
                }
                if (missing.Count > 0)
                    return await Outcome(ApplyStates.Manual, $"falta no seu currículo da Sólides: {string.Join(", ", missing.Take(5).Select(e => Text.Take(e.Label, 40)))}. Preencha no site e repita a candidatura", ct);
            }
            foreach (var rejected in checkedStep.Rejected) log($"Ignorado: {rejected}");
            // Anexo que pede outro arquivo (foto de perfil, certificado) fica vazio; obrigatório, a candidatura vai para você. Vale mesmo
            // quando a IA nem propõe o envio: senão ela só repete "Continuar" até travar.
            if (formPage)
            {
                var other = page.Elements.Where(e => e.Kind == "file" && e.Value.Length == 0 && !e.Disabled && ActionValidator.UploadSlot(e.Label, "cover_letter").Length == 0);
                if (other.FirstOrDefault(e => e.Required || e.Error.Length > 0) is { } demanded)
                    return await Outcome(ApplyStates.Manual, $"o anexo obrigatório \"{Text.Take(demanded.Label, 80)}\" pede um arquivo que não é currículo nem carta", ct);
            }
            // Botão de envio desativado sem captcha reconhecido: os quadros ficam no log, para a falha não passar em silêncio.
            if (formPage && page.Elements.Any(e => e.Disabled && e.Kind == "button" && ActionValidator.LooksLikeSubmit(e.Label)) && PageDetectors.Captcha(page).Length == 0)
                log($"Envio desativado sem captcha reconhecido (resolvido: {(page.ChallengeSolved ? "sim" : "não")}; quadros visíveis: {string.Join(", ", page.FrameUrls.Where(PageDetectors.IsChallengeFrame).Select(PageDetectors.HostOf).DefaultIfEmpty("nenhum de desafio"))})");
            // Envio travado só pelo captcha: o site deixa o botão desativado até a caixa ser marcada, o "submit" é recusado e o trecho
            // de captcha do envio nunca seria alcançado (vaga 2944, Indeed).
            if (formPage && agentStep.Actions.Any(a => a.Op is "submit" or "click" && page.Find(a.Id) is { Disabled: true } button && ActionValidator.LooksLikeSubmit(button.Label))
                && ActionValidator.Blockers(page).Count == 0 && PageDetectors.Captcha(page) is { Length: > 0 } locked)
            {
                if (!await TryCaptchaAsync(locked, ct)) return await Outcome(ApplyStates.Manual, $"captcha ({locked}): continue no seu navegador", ct);
                lastPrints.Clear();
                idleSteps = 0;
                continue;
            }
            await DumpCoveredAsync(page, checkedStep.Rejected, ct);
            ShadowRecipes(page, checkedStep, failed);

            // 7. Perguntas: cache do usuário, depois o Assistente. O que sobrar sem resposta para a execução e vai para o usuário.
            var ready = checkedStep.Ready.ToList();
            // Currículo que o site guarda (LinkedIn): o cartão do idioma certo é escolhido; o arquivo só é enviado se ainda não estiver lá.
            if (StoredResumes.Applies(page.Url) && await StoredResumeStepAsync(page, checkedStep.ToAnswer, ready, ct))
            {
                lastPrints.Clear();
                continue;
            }
            // O site mandou escolher a opção numa lista (autocompletar) e o texto digitado ficou no campo: digitar de novo não resolve,
            // a opção é clicada. A rota "choose" digita, espera a lista e clica na que corresponde; sem opção correspondente é falha.
            foreach (var element in page.Elements.Where(e => e.Kind == "text" && e.Value.Length > 0 && !e.Disabled && ActionValidator.AsksListChoice(e.Error)))
            {
                var key = FieldKey(page, element.Id);
                if (_listTries.GetValueOrDefault(key) >= 2) continue;
                _listTries[key] = _listTries.GetValueOrDefault(key) + 1;
                log($"O site pede uma opção da lista em \"{Text.Take(element.Label, 60)}\" ({Text.Take(element.Error, 60)}): escolhendo \"{Text.Take(element.Value, 40)}\" nela");
                var at = ready.FindIndex(a => a.Id == element.Id && a.Op == "fill");
                if (at >= 0) ready[at] = ready[at] with { Op = "choose" };
                else ready.Insert(0, new ApplyAction("choose", element.Id, element.Value));
            }
            // Campo que sumiu sem substituto igual: perguntar agora sairia sem opções. Lê a página de novo (no máximo 2 vezes).
            if (_rereads < 2)
            {
                var gone = false;
                foreach (var element in checkedStep.ToAnswer)
                    if (gone = !await session.PresentAsync(element.Id, ct)) break;
                if (gone)
                {
                    _rereads++;
                    log("O site remontou o formulário: lendo a página de novo");
                    lastPrints.Clear();
                    continue;
                }
            }
            // Caixas que são opções de uma mesma pergunta ("… — Sim" / "… — Não"): perguntadas como uma escolha só.
            var boxGroups = CheckboxGroups.Find(page);
            if (boxGroups.Count > 0) CheckboxGroups.Collapse(checkedStep.ToAnswer, boxGroups);
            // Pergunta em inglês com um texto em português já na caixa (rascunho que o site guardou): responde de novo.
            // O mesmo para a resposta que o app escreveu numa tentativa anterior desta vaga: as regras atuais valem para ela. Entra como
            // obrigatória: sem resposta nova a pergunta é sua, nunca o texto velho enviado.
            checkedStep.ToAnswer.AddRange(page.Elements.Where(e => e.Kind is "text" or "textarea" && !e.Disabled
                && (e.Kind == "textarea" && StaleDraft(e) || OwnDraft(e, options.PreviousAnswers))
                && !_written.ContainsKey(FieldKey(page, e.Id)) && !_own.Contains(FieldKey(page, e.Id)) && checkedStep.ToAnswer.All(a => a.Id != e.Id))
                .Select(e => e with { Required = true }).ToList());
            if (checkedStep.ToAnswer.Count > 0)
            {
                // Lista fechada não mostra as opções na leitura da página: abre para quem for responder (o Assistente ou você) escolher uma delas.
                var asked = new List<PageElement>();
                var stuck = new List<OpenQuestion>();
                var rescuedField = false;
                foreach (var element in checkedStep.ToAnswer)
                {
                    // Lista que a abertura não leu, mas a tentativa de escolha leu: a pergunta sai com essas opções (vaga 2760).
                    var several = element.Kind == "combobox" ? await session.MultiOptionsAsync(element.Id, ct) : [];
                    var listed = several.Count > 0 ? element with { Kind = CheckboxGroups.Multi, Options = several }
                        : element.Kind == "combobox" && element.OptionList.Count == 0
                        && (_offered.GetValueOrDefault(FieldKey(page, element.Id)) ?? await session.OptionsAsync(element.Id, ct)) is { Count: > 0 } found
                        ? element with { Options = found } : element;
                    var failures = _failures.GetValueOrDefault(FieldKey(page, element.Id));
                    if (failures >= MaxFieldFailures && element.Required)
                    {
                        var refused = $"não consegui preencher \"{Text.Take(element.Label, 80)}\" ({failures} tentativas)";
                        var (resumed, askedUser, note) = await RescueAsync(refused, ct);
                        if (askedUser is not null) return askedUser;
                        if (!resumed) return await Outcome(ApplyStates.Stalled, refused + note, ct);
                        _failures[FieldKey(page, element.Id)] = 0; // a página andou: o campo ganha novas tentativas
                        rescuedField = true;
                        break;
                    }
                    // Nem o perfil nem o Assistente acertaram este campo: a pergunta é sua, com as opções.
                    // Com o erro na tela o campo segura o formulário, marcado como obrigatório ou não.
                    if (failures >= 2) stuck.Add(new OpenQuestion(listed.Id, answers.QuestionText(listed), listed.OptionList, listed.Required || listed.Error.Length > 0, listed.Kind == CheckboxGroups.Multi));
                    else asked.Add(listed);
                }
                if (rescuedField)
                {
                    lastPrints.Clear();
                    idleSteps = 0;
                    continue;
                }
                var (resolved, open) = await answers.ResolveAsync(asked, jobBlock, ct);
                open.AddRange(stuck);
                foreach (var item in resolved)
                {
                    log($"Resposta ({item.Source switch { "user" => "sua, salva", "job-source" => "site de origem da vaga", "profile" => "seu perfil", _ => "Assistente" }}): {Text.Take(item.Question, 80)} → {Text.Take(item.Answer, 80)}");
                    var answer = item.Action with { Source = item.Source };
                    if (answer.Id.StartsWith(CheckboxGroups.Prefix, StringComparison.Ordinal))
                    {
                        // Escolha num grupo de caixas: marca as escolhidas e desmarca as outras, antes do botão de avançar.
                        var checks = CheckboxGroups.ToChecks(answer, boxGroups);
                        if (checks.Count == 0) log($"Ignorado: \"{Text.Take(item.Question, 40)}\" já está assim na página");
                        _own.Add(FieldKey(page, answer.Id));
                        foreach (var check in checks) ready.Insert(ready.FindIndex(a => a.Op is "click" or "submit") is var pos && pos >= 0 ? pos : ready.Count, check);
                        continue;
                    }
                    var answered = page.Find(answer.Id);
                    if (answered is not null && answer.Op == "fill") answer = answer with { Value = ActionValidator.FitPrefix(answered, ActionValidator.FitPhone(answered, answer.Value, facts)) };
                    // Uma resposta que não muda nada na página (marcar o já marcado, escolher o já escolhido) só repetiria o passo até travar.
                    if (answered is not null && ActionValidator.Redundant(answer, answered))
                    {
                        log($"Ignorado: \"{Text.Take(item.Question, 40)}\" já está assim na página");
                        _own.Add(FieldKey(page, answer.Id));
                        continue;
                    }
                    ready.Insert(ready.FindIndex(a => a.Op is "click" or "submit") is var at && at >= 0 ? at : ready.Count, answer);
                }
                // Só o obrigatório para a candidatura; campo opcional sem resposta fica em branco.
                // Pergunta opcional sem resposta também vai para você (em branco, se quiser), uma vez: sem como esperar com a página aberta,
                // ela não segura a candidatura.
                var live = onQuestions is not null && options.QuestionWait > TimeSpan.Zero;
                var blocking = open.Where(q => q.Required || live && _askedOnce.Add(FieldKey(page, q.ElementId))).ToList();
                foreach (var blank in open.Except(blocking)) log($"Opcional em branco (sem resposta): {Text.Take(blank.Question, 80)}");
                if (blocking.Count > 0)
                {
                    // Espera a resposta com a página aberta (a fila espera junto): respondida, a candidatura segue deste passo, sem recomeçar.
                    var detail = blocking.All(q => q.Required)
                        ? $"{blocking.Count} pergunta(s) obrigatória(s) que o seu perfil não responde"
                        : $"{blocking.Count} pergunta(s) que o seu perfil não responde (as opcionais podem ficar em branco)";
                    // O que já tem resposta vai para a página antes: o passo seguinte parte dela, e nada do que foi resolvido se perde.
                    foreach (var action in ready.Where(a => a.Op is not ("click" or "submit"))) await ActAsync(action, page, files, ct);
                    // O que acabou de ser preenchido pode ter trocado o formulário (o país esconde o estado): pergunta só o que continua lá.
                    if (_rereads < 2)
                    {
                        var after = await session.SnapshotAsync(ct);
                        if (blocking.Any(q => page.Find(q.ElementId) is not null && after.Find(q.ElementId) is null))
                        {
                            _rereads++;
                            log("Um campo perguntado sumiu depois do preenchimento: lendo a página de novo");
                            lastPrints.Clear();
                            continue;
                        }
                    }
                    await DumpQuestionPageAsync(ct);
                    if (onQuestions is not null && options.QuestionWait > TimeSpan.Zero)
                    {
                        log($"{ApplyStates.Label(ApplyStates.Question)}: {detail} (esperando com a página aberta)");
                        onQuestions(blocking);
                        var waitStarted = options.UtcNow();
                        var given = await ApplyRuntime.WaitAnswersAsync(currentRunId, options.QuestionWait, ct);
                        _started += options.UtcNow() - waitStarted; // o tempo esperando você não conta no limite da candidatura
                        if (given is not null)
                        {
                            answers.AddUserAnswers(given);
                            foreach (var q in blocking) _reask.Add(FieldKey(page, q.ElementId));
                            // A sua resposta ainda não foi tentada: sem isto o campo recusado seria perguntado de novo para sempre.
                            foreach (var key in _failures.Keys.ToList()) _failures[key] = Math.Min(_failures[key], 1);
                            log($"Suas respostas chegaram ({given.Count}); continuando deste passo");
                            setTransientState(ApplyStates.Running, "continuando com as suas respostas");
                            lastPrints.Clear();
                            idleSteps = 0;
                            continue;
                        }
                        log("Sem resposta no prazo; a candidatura sai da fila e recomeça quando você responder");
                    }
                    return await Outcome(ApplyStates.Question, detail, ct, questions: blocking);
                }
                foreach (var skipped in open) _history.Add($"left optional field [{skipped.ElementId}] \"{Text.Take(skipped.Question, 60)}\" blank (no answer in the profile)");
            }
            if (checkedStep.Submit is { } submitAction && !ready.Any(a => a.Op == "click")) ready.Add(submitAction);
            if (ready.Count == 0)
            {
                _history.Add($"step {step}: nothing to do on {page.Url}");
                continue; // a próxima rodada conta como página repetida
            }

            // 8. Executa: campos primeiro, envio por último (com a aprovação, se exigida).
            foreach (var action in ready)
            {
                ct.ThrowIfCancellationRequested();
                if (action.Op == "submit")
                {
                    if (submits >= 2) return await Outcome(ApplyStates.Stalled, "o envio foi tentado duas vezes sem confirmação", ct);
                    // Já passamos pelo formulário de candidatura nesta execução (a revisão costuma ter outro endereço): pode enviar.
                    if (_formPages.Count == 0)
                    {
                        log("Envio ignorado: a página não foi confirmada como formulário de candidatura");
                        break;
                    }
                    // Captcha do próprio formulário: resolvido agora, logo antes de enviar (o token vale poucos minutos).
                    // A página é lida de novo depois de preencher: o envio (e o pedido de aprovação) só com tudo o que é obrigatório
                    // preenchido e nenhum erro à vista.
                    await session.SettleAsync(options.Settle, ct);
                    var current = await session.SnapshotAsync(ct);
                    // O envio anterior pode ter sido confirmado enquanto a IA pensava: pedir aprovação de novo mandaria "não envie" tarde demais.
                    if (submits > 0 && PageDetectors.Confirmation(current))
                        return await Outcome(ApplyStates.Submitted, "mensagem de candidatura enviada na página", ct, current.Url);
                    var blockers = ActionValidator.Blockers(current);
                    if (blockers.Count > 0)
                    {
                        var names = string.Join(", ", blockers.Take(4).Select(e => Text.Take(e.Label, 40)));
                        log($"Envio adiado: {blockers.Count} campo(s) vazio(s) ou com erro ({names})");
                        _history.Add($"submit postponed: still empty or invalid: {string.Join(", ", blockers.Take(6).Select(e => $"[{e.Id}] {Text.Take(e.Label, 40)}"))}");
                        _postponed = $"; envio adiado por: {names}";
                        break;
                    }
                    _postponed = "";
                    if (PageDetectors.TalentPool(current, job.Title))
                        return await Outcome(ApplyStates.Manual, "esta página é o banco de talentos da empresa, não a candidatura da vaga: abra a vaga e candidate-se por ela", ct);
                    if (PageDetectors.Captcha(current) is { Length: > 0 } formCaptcha)
                    {
                        if (!await TryCaptchaAsync(formCaptcha, ct)) return await Outcome(ApplyStates.Manual, $"captcha ({formCaptcha}): continue no seu navegador", ct);
                        if (PageDetectors.Captcha(await session.SnapshotAsync(ct)).Length > 0)
                            return await Outcome(ApplyStates.Manual, $"captcha ({formCaptcha}): continue no seu navegador", ct);
                    }
                    if (StoredResumes.Indeed(current.Url) && files.ResumePath is { Length: > 0 } prepared
                        && StoredResumes.WrongLanguage(current.Text, prepared, files.Tailored) is { Length: > 0 } wrong)
                        return await Outcome(ApplyStates.Manual, $"o currículo na revisão é \"{Text.Take(wrong, 60)}\", e não o preparado para esta vaga ({System.IO.Path.GetFileName(prepared)}): troque no site antes de enviar", ct);
                    var approval = await ApproveAsync(ct);
                    if (approval is not null) return approval;
                    // O token do captcha vale poucos minutos e a aprovação pode demorar mais que isso.
                    if (PageDetectors.Captcha(await session.SnapshotAsync(ct)) is { Length: > 0 } expired && !await TryCaptchaAsync(expired, ct))
                        return await Outcome(ApplyStates.Manual, $"captcha ({expired}): continue no seu navegador", ct);
                    submits++;
                    lock (_submitGate)
                    {
                        ct.ThrowIfCancellationRequested();
                        _submitClicked = true;
                    }
                    _submittedFrom = page.Url;
                    _submittedPrint = current.Fingerprint();
                    stepsSinceSubmit = 0;
                    log("Enviando a candidatura");
                }
                await ActAsync(action, page, files, ct);
                if (action.Op is "click" or "submit") break; // a página pode ter mudado: o resto vem no próximo passo
            }
            // Uma escrita que falhou não muda a página: o próximo passo a trata de outro jeito, não é a página travada.
            if (_failures.Values.Sum() > failuresBefore) lastPrints.Clear();
            if (submits > 0 && ++stepsSinceSubmit > 4)
                return await Outcome(ApplyStates.Manual, "enviada, mas a página não mostrou confirmação; confira no site", ct);
        }
        return await Outcome(ApplyStates.Stalled, $"limite de {options.MaxSteps} passos", ct);
    }

    private bool _resumeUploaded, _resumeExpanded, _resumeListLogged;

    /// <summary>
    /// O passo do currículo num site que guarda os enviados (<see cref="StoredResumes"/>). O que a IA, as receitas ou as perguntas
    /// fariam com o currículo sai da lista; fica a escolha do cartão do idioma certo. Sem cartão dele, abre a lista recolhida uma vez e,
    /// se ainda faltar, envia o arquivo uma vez por execução (ele vira cartão para as próximas vagas). Devolve true quando clicou para
    /// abrir a lista: o passo recomeça com ela inteira.
    /// </summary>
    private async Task<bool> StoredResumeStepAsync(PageSnapshot page, List<PageElement> toAnswer, List<ApplyAction> ready, CancellationToken ct)
    {
        if (files.ResumePath is not { Length: > 0 } resumePath) return false;
        var indeed = StoredResumes.Indeed(page.Url);
        var cards = StoredResumes.Cards(page);
        var uploads = indeed && !StoredResumes.IndeedResumeStep(page.Url) ? []
            : StoredResumes.UploadFields(page).Where(e => !e.Disabled).ToList();
        if (cards is null && uploads.Count == 0)
        {
            // Passo do currículo do Indeed sem nada reconhecido: fica a página para corrigir a leitura (o envio confere o idioma).
            if (StoredResumes.IndeedResumeStep(page.Url)) await DumpResumePageAsync(ct);
            return false;
        }
        var uploadIds = uploads.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        ready.RemoveAll(a => a.Op == "upload" && uploadIds.Contains(a.Id) || cards is not null && a.Id == cards.Id);
        if (cards is not null) toAnswer.RemoveAll(e => e.Id == cards.Id);
        var wanted = System.IO.Path.GetFileName(resumePath);

        if (!_resumeListLogged)
        {
            _resumeListLogged = true;
            if (cards is not null) log($"Currículos guardados no site: {string.Join(", ", cards.OptionList.Select(o => $"\"{Text.Take(o, 60)}\""))}");
            else if (indeed || page.Elements.Any(e => e.Kind == "radio")) await DumpResumePageAsync(ct);
        }

        if (cards is not null && StoredResumes.Pick(cards, resumePath, files.Tailored) is { } match)
        {
            if (StoredResumes.Selected(cards, match))
            {
                _history.Add($"resume: the stored resume \"{Text.Take(match, 60)}\" is already selected; do not upload a file");
                return false;
            }
            log($"Currículo: escolhendo \"{Text.Take(match, 60)}\", já guardado no site (sem enviar {wanted} de novo)");
            _history.Add($"resume: selected the stored resume \"{Text.Take(match, 60)}\" [{cards.Id}] instead of uploading the file again");
            ready.Insert(0, new ApplyAction("choose", cards.Id, match, "resume", cards.Label));
            return false;
        }
        if (cards is not null && !_resumeExpanded && StoredResumes.ShowMore(page) is { } more)
        {
            _resumeExpanded = true;
            log($"Currículo {wanted} não está entre os visíveis: abrindo \"{Text.Take(more.Label, 60)}\"");
            var opened = await session.ExecuteAsync(new ApplyAction("click", more.Id), files, ct);
            if (!opened.Ok) log($"Falhou: click \"{Text.Take(more.Label, 60)}\": {opened.Detail}");
            return opened.Ok;
        }
        if (_resumeUploaded || uploads.Count == 0) return false;
        // Escolhas na tela que não foram lidas como a lista: os currículos podem estar lá sem serem reconhecidos. Enviar aqui criaria
        // uma cópia por vaga; o envio fica bloqueado e a escolha segue o caminho comum (a página ficou guardada para diagnóstico).
        // No Indeed o envio vai mesmo assim: sem ele segue o currículo que já vem marcado, talvez no outro idioma.
        if (!indeed && cards is null && page.Elements.Any(e => e.Kind == "radio")) return false;
        log($"Currículo {wanted} ainda não está guardado no site: enviando uma vez (nas próximas vagas ele é escolhido na lista)");
        ready.Insert(0, new ApplyAction("upload", uploads[0].Id, "resume", "resume", uploads[0].Label));
        // O avanço espera o próximo passo: o site ainda processa o arquivo, e a leitura seguinte confere o cartão novo já marcado.
        ready.RemoveAll(a => a.Op is "click" or "submit");
        return false;
    }

    public static bool StaleDraft(PageElement element) => element.Value.Length > 0
        && Candidate.TailoredResume.Foreign(element.Label, "pt") && Candidate.TailoredResume.Foreign(element.Value, "en");

    /// <summary>O texto na caixa começa como uma resposta do Assistente anotada numa tentativa anterior (o registro guarda o começo).</summary>
    public static bool OwnDraft(PageElement element, IReadOnlyList<string> previous) =>
        element.Value.Length > 0 && previous.Any(start => element.Value.ReplaceLineEndings("\n").StartsWith(start, StringComparison.Ordinal));

    /// <summary>Os começos (30 letras ou mais) das respostas do Assistente nos registros.</summary>
    public static List<string> AssistantAnswers(IEnumerable<string> logs) => logs.SelectMany(log => log.Split('\n'))
        .Where(line => line.Contains("Resposta (Assistente): ", StringComparison.Ordinal) && line.Contains(" → ", StringComparison.Ordinal))
        .Select(line => line[(line.LastIndexOf(" → ", StringComparison.Ordinal) + 3)..].TrimEnd('\r', '…', ' '))
        .Where(start => start.Length >= 30).Distinct().ToList();

    private bool _resumeDumped, _questionDumped;

    /// <summary>Fica a página das perguntas, para conferir depois um campo que você não encontrou nela.</summary>
    private async Task DumpQuestionPageAsync(CancellationToken ct)
    {
        if (_questionDumped || saveDiagnostic is null) return;
        try
        {
            var html = await session.PageHtmlAsync(ct);
            if (html.Length == 0) return;
            _questionDumped = true;
            saveDiagnostic($"pagina-pergunta-{DateTime.Now:yyyyMMdd-HHmmss}.html", html);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    private async Task DumpResumePageAsync(CancellationToken ct)
    {
        if (_resumeDumped || saveDiagnostic is null) return;
        try
        {
            var html = await session.PageHtmlAsync(ct);
            if (html.Length == 0) return;
            _resumeDumped = true;
            var name = $"pagina-curriculo-{DateTime.Now:yyyyMMdd-HHmmss}.html";
            saveDiagnostic(name, html);
            log($"Passo do currículo sem lista de currículos reconhecida: página guardada em {name} para diagnóstico");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    /// <summary>Executa uma ação na página e a registra (histórico para a IA, log e o que foi preenchido).</summary>
    private async Task ActAsync(ApplyAction action, PageSnapshot page, ApplyFiles attachments, CancellationToken ct)
    {
        if (ProtectedProfileWrite(action, page) is { } why)
        {
            log($"Ignorado: {action.Op} \"{Text.Take(page.Find(action.Id)!.Label, 60)}\": {why}");
            _history.Add($"{action.Op} [{action.Id}] refused: it belongs to the saved profile of the candidate; leave it as it is and move on");
            return; // sem marcar como nosso: a próxima tentativa continua recusada
        }
        var result = await session.ExecuteAsync(action, attachments, ct);
        if (result.Ok && action.Op == "upload" && action.Value == "resume") _resumeUploaded = true;
        var element = page.Find(action.Id);
        var label = Text.Take(element?.Label ?? action.Id, 60);
        if (recipes is not null && ApplyRecipes.Observe(action, element, page.Url, _pageKind) is { } observed)
        {
            if (result.Ok) _observed.Add(observed);
            else Recipes(() => recipes.Fail(observed));
        }
        _history.Add($"{action.Op} [{action.Id}] \"{label}\"{(action.Op is "fill" or "choose" ? $" = \"{Text.Take(action.Value, 40)}\"" : "")}{(result.Ok ? "" : $" FAILED: {result.Detail}")}");
        if (!result.Ok && action.Op is "fill" or "choose") _failures[FieldKey(page, action.Id)] = _failures.GetValueOrDefault(FieldKey(page, action.Id)) + 1;
        if (result.Ok && action.Op == "fill") _written[FieldKey(page, action.Id)] = action.Value;
        if (result.Ok && action.Op is "fill" or "choose") _own.Add(FieldKey(page, action.Id));
        if (result.Offered is { Count: > 0 } offered) _offered[FieldKey(page, action.Id)] = offered;
        if (!result.Ok && result.Html.Length > 0) DumpRefusedChoice(FieldKey(page, action.Id), result.Html);
        if (!result.Ok) log($"Falhou: {action.Op} \"{label}\": {result.Detail}");
        else if (action.Op is "fill" or "choose" or "check" or "uncheck" or "upload") _filled.Add((element?.Label ?? action.Id, action.Op == "upload" ? action.Value : action.Op is "check" or "uncheck" ? action.Op : action.Value, action.Source));
        if (result.Ok && action.Op == "fill" && element is not null && ActionValidator.MayBeMasked(element, action.Value)) await FixCentsMaskAsync(page, action, label, attachments, ct);
        await Task.Delay(options.ActionPause(), ct);
    }

    /// <summary>
    /// Campo de dinheiro com máscara de centavos: digitar "1500" deixa "15,00". Relê o campo e, se foi isso, escreve de novo com os
    /// centavos ("1500,00" → "1.500,00"); a máscara descarta o que não é dígito, e um campo sem máscara aceita o valor assim.
    /// </summary>
    private async Task FixCentsMaskAsync(PageSnapshot page, ApplyAction action, string label, ApplyFiles attachments, CancellationToken ct)
    {
        var now = (await session.SnapshotAsync(ct)).Find(action.Id);
        if (now is null || !ActionValidator.CentsMisread(now.Value, action.Value)) return;
        var whole = ActionValidator.WholeAmount(action.Value)!;
        log($"A máscara de \"{label}\" leu \"{action.Value}\" como \"{now.Value}\" (centavos): escrevendo \"{whole},00\"");
        var again = await session.ExecuteAsync(action with { Value = $"{whole},00" }, attachments, ct);
        if (!again.Ok) { log($"Falhou: fill \"{label}\": {again.Detail}"); return; }
        // Conferido de novo: o valor tem de ser o pretendido (com ou sem casas); senão a pergunta passa para o usuário, não segue errada.
        var after = (await session.SnapshotAsync(ct)).Find(action.Id);
        if (after is null || ActionValidator.AmountMatches(after.Value, action.Value)) return;
        log($"\"{label}\" ficou com \"{after.Value}\" em vez de \"{action.Value}\"");
        _failures[FieldKey(page, action.Id)] = _failures.GetValueOrDefault(FieldKey(page, action.Id)) + 1;
    }

    private readonly Dictionary<string, int> _listTries = new(StringComparer.Ordinal);
    private const int MaxFieldFailures = 3;
    // Os ids recomeçam a cada documento: o campo é o mesmo só na mesma página e com o mesmo rótulo.
    private static string FieldKey(PageSnapshot page, string id) => $"{Path(page.Url)}|{id}|{page.Find(id)?.Label}";
    private int _rereads;
    private readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<string>> _offered = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _written = new(StringComparer.Ordinal);
    private readonly HashSet<string> _own = new(StringComparer.Ordinal); // campos cujo valor foi escrito (ou conferido) por nós
    private readonly HashSet<string> _optionalTried = new(StringComparer.Ordinal); // campos opcionais úteis já oferecidos ao Assistente

    /// <summary>
    /// A escrita deu certo, mas o site recusou o valor (o erro está no campo com ele ainda lá): conta como falha, uma vez por
    /// escrita. Assim o fato não é repetido e, na segunda recusa, a pergunta passa para o usuário.
    /// </summary>
    private void CountRejectedWrites(PageSnapshot page)
    {
        foreach (var element in page.Elements.Where(e => e.Error.Length > 0))
        {
            var key = FieldKey(page, element.Id);
            if (!_written.TryGetValue(key, out var value) || !ActionValidator.Holds(element.Value, value)) continue;
            _written.Remove(key);
            _failures[key] = _failures.GetValueOrDefault(key) + 1;
            log($"O site recusou \"{Text.Take(value, 40)}\" em \"{Text.Take(element.Label, 60)}\": {Text.Take(element.Error, 80)}");
        }
    }
    private readonly HashSet<string> _residenceChecked = new(StringComparer.Ordinal);
    private string _postponed = "";

    /// <summary>O motivo, quando uma pergunta obrigatória de residência não tem onde o candidato mora; senão <c>null</c>.</summary>
    private async Task<string?> ResidenceBlockAsync(PageSnapshot page, CancellationToken ct)
    {
        if (!options.DiscardIneligible) return null;
        var country = (facts.FirstOrDefault(f => f.Id == "cfg:candidate_country") ?? facts.FirstOrDefault(f => f.Id == "ext:country"))?.Value;
        if (country is null) return null;
        foreach (var element in page.Elements.Where(e => e.Required && !e.Disabled && !(e.Covered && page.Overlay.Length > 0) && e.Kind is "select" or "radio" or "combobox"
            && e.Value.Length == 0 && ResidenceRules.AsksResidence(e.Label)))
        {
            if (!_residenceChecked.Add(element.Id)) continue;
            var list = element.OptionList.Count > 0 ? element.OptionList : await session.OptionsAsync(element.Id, ct);
            if (ResidenceRules.ExcludesCandidate(list, country))
                return $"a vaga só aceita quem mora num dos locais da lista \"{Text.Take(element.Label, 100)}\", e {country} não está nela";
        }
        return null;
    }

    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    /// <summary>A página trouxe algo que a candidatura ainda não tinha visto: outro endereço, outro controle ou um campo preenchido pela primeira vez.</summary>
    private bool Advanced(PageSnapshot page)
    {
        var path = Path(page.Url);
        var advanced = _seen.Add(path);
        foreach (var element in page.Elements.Where(e => e.Kind != "link"))
        {
            var control = $"{path}|{element.Kind}|{element.Label}";
            advanced |= _seen.Add(control);
            if (element.Value.Length > 0 || element.Checked) advanced |= _seen.Add(control + "|preenchido");
        }
        return advanced;
    }

    private async Task<AgentOutcome?> HandleLoginAsync(PageSnapshot page, string jobUrl, HashSet<string> triedCookies, CancellationToken ct)
    {
        var domain = PageDetectors.SiteKey(page.Url);
        // Sites cujo token de sessão não pode ser copiado (o LinkedIn): a sessão do navegador do usuário nem é pedida. Usado por
        // dois navegadores, o token é invalidado pelo site e o login cai no navegador dele; a sessão da automação é feita uma vez,
        // na janela de login, e fica guardada no perfil dela.
        if (PageDetectors.NeverCopy(domain).Count > 0)
        {
            log($"{domain}: a sessão do seu navegador não é copiada (o site invalida o token usado em dois navegadores)");
            return await Outcome(ApplyStates.NeedsLogin,
                $"{domain} precisa de um login feito uma vez no navegador da automação; ele fica salvo para as próximas candidaturas", ct, page.Url, domain: domain);
        }
        if (triedCookies.Add(domain))
        {
            log($"Login pedido em {domain}: buscando a sessão do seu navegador pela extensão");
            var cookies = ApplyRuntime.Latest(domain);
            if (cookies.Count == 0) cookies = await ApplyRuntime.RequestCookiesAsync(domain, options.CookieWait, ct) ?? [];
            if (cookies.Count > 0)
            {
                await session.AddCookiesAsync(cookies, ct);
                triedCookies.Add(AppliedKey(domain));
                _guestTried.Clear(); // a tela de "como se candidatar" volta depois do login, com o mesmo botão
                var expected = PageDetectors.SessionCookies(domain).Where(name => cookies.Any(c => c.Name == name)).ToList();
                var missingFromBrowser = PageDetectors.SessionCookies(domain).Except(cookies.Select(c => c.Name)).ToList();
                var names = cookies.Select(c => c.Name).Distinct().ToList();
                var sessionLike = names.Where(PageDetectors.LooksLikeSession).ToList();
                // Só os nomes (nunca os valores): mostra se o navegador do usuário mandou algo que se pareça com um login.
                var listed = $"{string.Join(", ", names.Take(12))}{(names.Count > 12 ? $" e mais {names.Count - 12}" : "")}";
                log($"{cookies.Count} cookie(s) de {domain} aplicados ({listed}){(missingFromBrowser.Count > 0 ? $"; sem {string.Join(", ", missingFromBrowser)}: o seu navegador não parece logado nesse site" : "")}; abrindo a vaga de novo");
                if (sessionLike.Count == 0 && missingFromBrowser.Count == 0)
                    log($"Nenhum cookie de {domain} parece de sessão (só estatística ou desafio): o login do site deve ficar fora dos cookies e não pode ser copiado");
                _history.Add($"logged in to {domain} with the candidate's browser session; job page reopened");
                // Volta para a vaga (não para a página de login, que continua sendo de login) e confere se o site aceitou a sessão.
                await session.GotoAsync(jobUrl, ct);
                await session.SettleAsync(options.Settle, ct);
                if (expected.Count > 0)
                {
                    var kept = await session.CookieNamesAsync(domain, ct);
                    var dropped = expected.Where(name => !kept.Contains(name)).ToList();
                    if (dropped.Count > 0)
                    {
                        log($"{domain} descartou a sessão copiada ({string.Join(", ", dropped)} removido pelo site)");
                        return await Outcome(ApplyStates.NeedsLogin,
                            $"{domain} não aceitou a sessão copiada do seu navegador; use \"Entrar no navegador da automação\" e faça login uma vez", ct, page.Url, domain: domain);
                    }
                }
                return null;
            }
        }
        // A sessão do navegador do usuário já foi copiada e o site continua pedindo login: entrar de novo lá não adianta (o login
        // não vive nos cookies, ou o site não aceita a cópia). Não fica esperando cookies; a saída é o navegador da automação.
        if (triedCookies.Contains(AppliedKey(domain)))
        {
            log($"{domain} ainda pede login depois de copiar a sessão do seu navegador");
            // Workday: o visitante sem conta também tem PLAY_SESSION e CALYPSO_SESSION. A cópia não prova login, e tentar de novo
            // com os mesmos cookies só repete a tela de criar conta.
            if (PageDetectors.PerCompanyAccount(domain))
                return await Outcome(ApplyStates.NeedsLogin, PageDetectors.OwnAccountNotice(domain), ct, page.Url, domain: domain);
            return await Outcome(ApplyStates.NeedsLogin,
                $"{domain} não aceitou a sessão copiada do seu navegador; use \"Entrar no navegador da automação\" e faça login uma vez, ele fica salvo", ct, page.Url, domain: domain, retryWithSession: true);
        }
        ApplyRuntime.Watch(domain);
        return await Outcome(ApplyStates.NeedsLogin,
            PageDetectors.PerCompanyAccount(domain)
                ? $"cada empresa no Workday tem conta própria: entre ou crie a conta em {domain} pelo \"Entrar no navegador da automação\""
                : $"entre em {domain} no seu navegador (a extensão manda a sessão e a candidatura recomeça sozinha) ou use \"Entrar no navegador da automação\"", ct, page.Url, domain: domain);
    }

    private static string AppliedKey(string domain) => $"applied:{domain}";

    /// <summary><c>null</c> = pode enviar; senão o resultado (recusado ou esperando aprovação).</summary>
    private async Task<AgentOutcome?> ApproveAsync(CancellationToken ct)
    {
        if (!options.ConfirmBeforeSubmit) return null;
        ConfirmRecipes(); // o formulário está completo e sem bloqueios: o que funcionou até aqui conta
        setTransientState(ApplyStates.ConfirmSubmit, "pronta para enviar: confira e aprove");
        if (onApprovalNeeded is not null) await onApprovalNeeded(await PageValuesAsync(ct));
        var decision = await ApplyRuntime.WaitApprovalAsync(currentRunId, options.ApprovalWait, ct);
        if (decision is true) { log("Envio aprovado por você"); setTransientState(ApplyStates.Running, "enviando"); return null; }
        if (decision is false) return await Outcome(ApplyStates.Manual, "você recusou o envio automático", ct);
        return await Outcome(ApplyStates.AwaitingApproval, "pronta para enviar; o prazo acabou: aprove na aba Candidaturas para ela ser preenchida de novo e pedir sua confirmação", ct);
    }

    /// <summary>Tudo o que a página mostra preenchido agora (inclusive o que o motor da extensão escreveu), para a aprovação do envio.</summary>
    private async Task<IReadOnlyList<(string Question, string Answer, string Source)>> PageValuesAsync(CancellationToken ct)
    {
        var page = await session.SnapshotAsync(ct);
        var sources = _filled.GroupBy(f => f.Question).ToDictionary(g => g.Key, g => g.Last().Source);
        return page.Elements
            .Where(e => e.Kind is not ("button" or "link") && (e.Value.Trim().Length > 0 || e.Checked))
            .Select(e => (e.Label, e.Kind == "checkbox" ? (e.Checked ? "marcado" : "") : e.Value, sources.GetValueOrDefault(e.Label, "page")))
            .ToList();
    }

    private long currentRunId;

    /// <summary>Id da execução (para a aprovação do envio).</summary>
    public ApplyAgent ForRun(long runId) { currentRunId = runId; return this; }

    private bool _submitClicked;
    private readonly object _submitGate = new();

    /// <summary>
    /// Interrompe só enquanto o envio não foi clicado: parar depois do clique deixaria o resultado desconhecido, e uma nova
    /// tentativa poderia enviar duas vezes. Devolve <c>false</c> quando a execução tem de terminar.
    /// </summary>
    public bool TryInterrupt(Action cancel)
    {
        lock (_submitGate)
        {
            if (_submitClicked) return false;
            cancel();
            return true;
        }
    }

    private string? _submittedFrom;
    private readonly HashSet<string> _formPages = new(StringComparer.Ordinal);

    private static string Path(string url) => url.Split('#')[0].Split('?')[0].TrimEnd('/');
    private bool _disputedNoApply;
    private readonly HashSet<string> _guestTried = new(StringComparer.Ordinal);
    private int _loginOverrides;

    private async Task<AgentOutcome> Outcome(string state, string detail, CancellationToken ct, string? url = null, IReadOnlyList<OpenQuestion>? questions = null, string domain = "",
        bool ineligible = false, bool retryWithSession = false)
    {
        byte[]? shot = null;
        try { shot = await session.ScreenshotAsync(ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        log($"{ApplyStates.Label(state)}: {detail}");
        if (state == ApplyStates.Stalled) await DumpStalledAsync(ct);
        if (state == ApplyStates.Submitted) ConfirmRecipes();
        if (_shadowSteps > 0) log($"Receitas (sombra): as receitas cobririam {_shadowCovered} de {_shadowSteps} passo(s) com ações; {_shadowDiverged} com diferença em relação à IA");
        return new AgentOutcome(state, detail, url ?? session.CurrentUrl, domain.Length > 0 ? domain : PageDetectors.RegistrableDomain(url ?? session.CurrentUrl), _model,
            questions ?? [], _filled.ToList(), shot, _submitClicked, ineligible, retryWithSession);
    }
}
