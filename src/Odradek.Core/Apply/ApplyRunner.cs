using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Dapper;
using Odradek.Core.Actions;
using Odradek.Core.Ai;
using Odradek.Core.Candidate;
using Odradek.Core.Data;
using Odradek.Core.Engines;

namespace Odradek.Core.Apply;

/// <summary>Configurações da candidatura automática (lidas a cada execução).</summary>
public sealed record ApplySettings(
    bool Enabled, bool ConfirmSubmit, bool Headless, int DailyCap, int LinkedInCap, int IndeedCap, int MinGapMinutes, bool AllowConsent, string BrowserPath,
    bool CaptchaAi = false, bool RescueAi = true, bool Recipes = true)
{
    public static ApplySettings Read(IReadOnlyDictionary<string, string> cfg)
    {
        string Get(string key) => (cfg.GetValueOrDefault(key) ?? "").Trim();
        int Int(string key, int fallback, int lo, int hi) => int.TryParse(Get(key), out var n) ? Math.Clamp(n, lo, hi) : fallback;
        return new ApplySettings(
            Get("auto_apply_browser") == "1", Get("apply_confirm_submit") != "0", Get("apply_browser_headless") == "1",
            Int("apply_daily_cap", 20, 0, 200), Int("apply_daily_cap_linkedin", 10, 0, 100), Int("apply_daily_cap_indeed", 10, 0, 100),
            Int("apply_min_gap_minutes", 3, 0, 120), Get("apply_accept_consent") == "1", Get("apply_browser_path"), Get("apply_captcha_ai") == "1",
            Get("apply_rescue_ai") != "0", Get("apply_recipes") != "0");
    }

    /// <summary>Limite diário do domínio (LinkedIn e Indeed têm o seu; os outros só o total).</summary>
    public int CapFor(string domain) => domain switch
    {
        "linkedin.com" => LinkedInCap,
        _ when domain.StartsWith("indeed.", StringComparison.Ordinal) || domain == "indeed.com" => IndeedCap,
        _ => int.MaxValue,
    };
}

/// <summary>
/// Executor das candidaturas automáticas: um navegador por vez, uma vaga por vez, respeitando o intervalo mínimo e os limites diários.
/// Execuções que esperam o usuário (login, pergunta, aprovação) saem da frente e voltam para a fila quando ele age.
/// </summary>
public sealed class ApplyRunner : IDisposable
{
    private readonly Database _db;
    private readonly ApplyStore _store;
    private readonly IApplyBrowserFactory? _browsers;
    private readonly AiClient _ai;
    private readonly Func<string, string> _secret;
    private readonly EventLogStore _log;
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly Func<ApplyAgentOptions, ApplyAgentOptions>? _tuneOptions;
    private readonly Func<long, CancellationToken, Task>? _ensureLetter;
    private readonly Func<long, CancellationToken, Task<(string Body, IReadOnlyList<string> Notes)>>? _tailorResume;
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private CancellationTokenSource? _current;
    // Um perfil de navegador, um processo por vez: a candidatura e a janela de login nunca abrem juntas.
    private readonly SemaphoreSlim _browserLock = new(1, 1);

    public ApplyRunner(Database db, AiClient ai, Func<string, string> secret, IApplyBrowserFactory? browsers, IApplyNotifier? notifier = null,
        Func<ApplyAgentOptions, ApplyAgentOptions>? tuneOptions = null, Func<long, CancellationToken, Task>? ensureLetter = null,
        Func<long, CancellationToken, Task<(string Body, IReadOnlyList<string> Notes)>>? tailorResume = null)
    {
        _ensureLetter = ensureLetter;
        _tailorResume = tailorResume;
        _db = db;
        _store = new ApplyStore(db);
        _ai = ai;
        _secret = secret;
        _browsers = browsers;
        Notifier = notifier ?? new NullApplyNotifier();
        _tuneOptions = tuneOptions;
        _log = new EventLogStore(db);
        ApplyRuntime.WakeRequested += Wake;
        ApplyRuntime.CookiesArrived += OnCookiesArrived;
    }

    /// <summary>Quem avisa o usuário (a janela troca depois de abrir).</summary>
    public IApplyNotifier Notifier { get; set; }

    public ApplyStore Store => _store;

    /// <summary>Há uma candidatura em andamento (a atualização automática espera ela terminar).</summary>
    public bool IsBusy => _current is not null;
    public bool BrowserAvailable => _browsers is not null;
    public string ProfileDir => Path.Combine(Paths.DataDir, "apply-browser");

    public void Wake() { if (_wake.CurrentCount == 0) _wake.Release(); }

    /// <summary>Chegou a sessão de um site: as execuções paradas esperando login nele voltam para a fila.</summary>
    private void OnCookiesArrived(string domain)
    {
        try
        {
            using var connection = _db.Open();
            // Onde copiar a sessão já não adiantou, cookies novos (anônimos) só repetiam a mesma tela: espera o navegador da automação.
            var ids = connection.Query<long>("SELECT id FROM apply_runs WHERE state='needs_login' AND domain=@domain AND instr(detail, @mark) = 0",
                new { domain, mark = PageDetectors.CopyUselessMark }).ToList();
            foreach (var id in ids)
            {
                _store.Retry(id, byUser: false);
                _store.AppendLog(id, $"Sessão nova de {domain} recebida do seu navegador; recomeçando");
            }
            if (ids.Count > 0) Wake();
        }
        catch (Exception) { /* a extensão manda de novo no próximo ciclo */ }
    }

    public void Start()
    {
        if (_loop is { IsCompleted: false }) return;
        var recovered = _store.RecoverInterrupted();
        if (recovered > 0) _log.Add("info", "auto-apply", $"{recovered} candidatura(s) interrompida(s) voltaram para a fila.");
        // Quem esperava login continua esperando depois de reiniciar: a extensão volta a mandar a sessão desses sites.
        using (var connection = _db.Open())
        {
            // Execuções antigas do Workday esperavam pelo domínio de todas as empresas: passam a esperar pela empresa delas.
            foreach (var (id, url) in connection.Query<(long, string)>("SELECT id, url FROM apply_runs WHERE state='needs_login' AND domain='myworkdayjobs.com'").ToList())
                connection.Execute("UPDATE apply_runs SET domain=@domain WHERE id=@id", new { domain = PageDetectors.SiteKey(url), id });
            foreach (var domain in connection.Query<string>("SELECT DISTINCT domain FROM apply_runs WHERE state='needs_login' AND domain != ''"))
                ApplyRuntime.Watch(domain);
        }
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _loop = Task.Run(() => LoopAsync(token));
    }

    public async Task StopAsync()
    {
        _stop?.Cancel();
        try { _current?.Cancel(); } catch (ObjectDisposedException) { }
        Wake();
        if (_loop is not null) { try { await _loop.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { } }
    }

    private long _currentRunId;
    private ApplyAgent? _currentAgent;
    private volatile bool _held;

    public bool Paused => QueuePause.IsPaused(_db, QueuePause.Apply);

    /// <summary>"Parar tudo": nenhuma candidatura começa, e a em andamento é interrompida (o navegador dela fecha).</summary>
    /// <returns><c>false</c> quando a em andamento já tinha clicado em enviar e por isso vai terminar.</returns>
    public bool Pause()
    {
        QueuePause.Set(_db, QueuePause.Apply, true);
        _released.Clear();
        _log.Add("info", "auto-apply", "Candidaturas paradas por você.");
        if (_current is not { } current) return true;
        void Interrupt()
        {
            _held = true;
            try { current.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (_currentAgent is { } agent) return agent.TryInterrupt(Interrupt);
        Interrupt();
        return true;
    }

    public void Unpause()
    {
        QueuePause.Set(_db, QueuePause.Apply, false);
        _released.Clear();
        _log.Add("info", "auto-apply", "Candidaturas retomadas.");
        Wake();
    }

    // Retomadas uma a uma com a fila parada. Só na memória: ao reabrir o app, voltam a esperar a fila.
    private readonly ConcurrentDictionary<long, bool> _released = new();

    public bool IsReleased(long runId) => _released.ContainsKey(runId);

    private long _stoppingRunId;

    /// <summary>"Parar esta": esta não começa (ou é interrompida) e as outras seguem.</summary>
    /// <returns><c>false</c> quando não há o que parar, ou ela já clicou em enviar e vai terminar.</returns>
    public bool StopOne(long runId)
    {
        _released.TryRemove(runId, out _);
        if (Interlocked.Read(ref _currentRunId) != runId || _current is not { } current)
        {
            if (!_store.Park(runId)) return false;
            _store.AppendLog(runId, "Parada por você");
            return true;
        }
        void Interrupt()
        {
            Interlocked.Exchange(ref _stoppingRunId, runId);
            _held = true;
            try { current.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (_currentAgent is { } agent) return agent.TryInterrupt(Interrupt);
        Interrupt();
        return true;
    }

    /// <summary>Cancela uma candidatura, interrompendo a em andamento. <c>false</c> quando ela já terminou ou já clicou em enviar.</summary>
    public bool CancelOne(long runId)
    {
        _released.TryRemove(runId, out _);
        if (Interlocked.Read(ref _currentRunId) != runId || _current is not { } current) return _store.Dismiss(runId);
        void Interrupt()
        {
            _store.Dismiss(runId);
            try { current.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (_currentAgent is { } agent) return agent.TryInterrupt(Interrupt);
        Interrupt();
        return true;
    }

    /// <summary>"Retomar esta": ela volta a andar; com a fila parada, só ela.</summary>
    public bool ResumeOne(long runId)
    {
        if (!_store.RunNext(runId)) return false;
        if (Paused) _released[runId] = true;
        _store.AppendLog(runId, "Retomada por você");
        Wake();
        return true;
    }

    /// <summary>Interrompe a execução em andamento se for a dada (cancelada pelo usuário).</summary>
    public void InterruptCurrentIf(long runId)
    {
        if (Interlocked.Read(ref _currentRunId) != runId) return;
        try { _current?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task LoopAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var wait = TimeSpan.FromMinutes(30);
            try
            {
                var settings = ApplySettings.Read(new SettingsStore(_db).All());
                var gapUntil = _store.LastFinished() is { } last ? last.AddMinutes(settings.MinGapMinutes) : DateTime.MinValue;
                // O intervalo espaça o que anda sozinho; o que você acabou de pedir ("Tentar de novo", login feito) não espera.
                var spacing = DateTime.UtcNow < gapUntil;
                if (Paused)
                {
                    var only = _released.Keys.ToArray();
                    if (only.Length == 0) { /* só o "Retomar" (que acorda) interessa */ }
                    else if (_store.ClaimNext(DateTime.UtcNow, only: only) is { } chosen)
                    {
                        await RunOneAsync(chosen, settings, stop);
                        // Voltou para a fila (IA fora do ar): continua liberada para a nova tentativa.
                        if (_store.Get(chosen.Id)?.State != ApplyStates.Pending) _released.TryRemove(chosen.Id, out _);
                        wait = TimeSpan.Zero;
                    }
                    else if (_store.NextDue(only) is { } soon) wait = Clamp(soon - DateTime.UtcNow + TimeSpan.FromSeconds(1));
                }
                else if (_store.ClaimNext(DateTime.UtcNow, userRetriesOnly: spacing) is { } run) { await RunOneAsync(run, settings, stop); wait = TimeSpan.Zero; }
                else if (spacing) wait = gapUntil - DateTime.UtcNow + TimeSpan.FromSeconds(1);
                else if (_store.NextDue() is { } due) wait = Clamp(due - DateTime.UtcNow + TimeSpan.FromSeconds(1));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.Add("error", "auto-apply", $"Falha no executor das candidaturas: {ex.Message}");
                wait = TimeSpan.FromMinutes(1);
            }
            if (wait <= TimeSpan.Zero) continue;
            try { await _wake.WaitAsync(Clamp(wait), stop); }
            catch (OperationCanceledException) { break; }
        }
    }

    private static TimeSpan Clamp(TimeSpan span) => span < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : span > TimeSpan.FromMinutes(30) ? TimeSpan.FromMinutes(30) : span;

    private sealed record JobInfo(long Id, string Title, string Company, string Url, string Description, string Status, string Language, string Location);

    /// <summary>Executa uma candidatura (público para o botão "tentar agora" e para os testes).</summary>
    public async Task RunOneAsync(ApplyRun run, ApplySettings settings, CancellationToken stop)
    {
        JobInfo? job;
        using (var connection = _db.Open())
            job = connection.QueryFirstOrDefault<JobInfo>("SELECT id AS Id, title AS Title, company AS Company, url AS Url, description AS Description, status AS Status, language AS Language, COALESCE(location, '') AS Location FROM jobs WHERE id=@id", new { id = run.JobId });
        if (job is null) { _store.SetState(run.Id, ApplyStates.Cancelled, "a vaga não existe mais"); return; }
        if (job.Status == "applied") { _store.SetState(run.Id, ApplyStates.Cancelled, "a vaga já está marcada como aplicada"); return; }
        if (_browsers is null) { _store.SetState(run.Id, ApplyStates.Failed, "navegador da candidatura indisponível nesta instalação"); return; }

        // Golpe: barrado antes de abrir o navegador. Pedir de novo libera o aviso de cobrança; a lista só libera tirando o item dela.
        var blocklist = new SettingsStore(_db).All().GetValueOrDefault(ScamGuard.SettingKey) ?? "";
        var reviewed = run.Log.Contains($"{ScamGuard.Marker}: a ", StringComparison.Ordinal);
        var blocked = ScamGuard.Listed(blocklist, job.Company, job.Url) is { Length: > 0 } listed ? $"\"{listed}\" está na sua lista de bloqueio"
            : !reviewed && ScamGuard.Request(job.Description) is { Length: > 0 } asked ? $"a vaga pede dinheiro ou dados bancários (\"{asked}\"). Só repita se tiver certeza" : "";
        if (blocked.Length > 0)
        {
            _store.AppendLog(run.Id, $"{ScamGuard.Marker}: {blocked}");
            _store.SetState(run.Id, ApplyStates.Manual, $"{ScamGuard.Marker}: {blocked}");
            return;
        }

        var domain = PageDetectors.RegistrableDomain(job.Url);
        var (today, todayDomain) = _store.SubmittedToday(domain, DateTime.Now);
        if (today >= settings.DailyCap || todayDomain >= settings.CapFor(domain))
        {
            var tomorrow = DateTime.Now.Date.AddDays(1).AddHours(8).AddMinutes(Random.Shared.Next(0, 90)).ToUniversalTime();
            _store.SetState(run.Id, ApplyStates.Pending, $"limite diário atingido ({(today >= settings.DailyCap ? "total" : domain)}); fica para amanhã", domain: domain, nextRunAt: tomorrow);
            return;
        }

        var cfg = new SettingsStore(_db).All();
        var provider = (cfg.GetValueOrDefault("ai_provider") is { Length: > 0 } p ? p : "gemini").Trim().ToLowerInvariant();
        var model = (cfg.GetValueOrDefault("ai_model") is { Length: > 0 } m ? m : "gemini-3.5-flash-lite").Trim();
        var apiKey = _secret(provider);
        if (apiKey.Length == 0) { _store.SetState(run.Id, ApplyStates.Failed, "IA sem chave configurada"); return; }
        var call = new AiCall(provider, model, apiKey);

        _store.SetState(run.Id, ApplyStates.Running, "abrindo a vaga", url: job.Url, domain: domain, questionJson: "");
        _store.AppendLog(run.Id, $"Tentativa {run.Attempts}: {job.Title} — {job.Company}");
        using var current = CancellationTokenSource.CreateLinkedTokenSource(stop);
        _held = false;
        Interlocked.Exchange(ref _stoppingRunId, 0);
        _current = current;
        Interlocked.Exchange(ref _currentRunId, run.Id);
        var ct = current.Token;
        var folder = Path.Combine(Paths.DataDir, "applications", job.Id.ToString());
        Directory.CreateDirectory(folder);
        try
        {
            if (Paused && !IsReleased(run.Id)) { _store.Hold(run.Id); return; } // parada entre a reivindicação e o começo
            if (_store.Get(run.Id)?.State == ApplyStates.Cancelled) return; // cancelada nesse mesmo intervalo
            await EnsureLetterAsync(job.Id, ct);
            string? tailored = null;
            if (run.TailoredResume)
            {
                // Pedida com o currículo sob medida: sem ele nada vai, nunca o do cadastro no lugar.
                try { tailored = await TailoredBodyAsync(job.Id, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _store.SetState(run.Id, ApplyStates.Failed, Text.Take($"currículo sob medida não gerado: {ex.Message}", 300));
                    return;
                }
            }
            var files = PrepareFiles(job, folder, cfg, tailored);
            var userAnswers = _store.UserAnswers();
            var facts = ApplyProfile.Facts(cfg, userAnswers, ApplyProfile.CoverLetter(_db, job.Id));
            var retryDelays = new ApplyAgentOptions().AiRetryDelays;
            var answers = new ApplyAnswers((question, token) => AiRetry.RunAsync(t => AskAssistantAsync(question, cfg, call, tailored, t),
                retryDelays, line => _store.AppendLog(run.Id, line), token), userAnswers, settings.AllowConsent)
            {
                Mentions = (question, skills) => ApplyAnswers.MentionsAny(AssistantContext(question, cfg), skills),
                HomeCountry = JobAssessment.InferCandidateCountry(cfg),
                HomeCities = JobAssessment.AcceptedCities(cfg),
                Residence = string.Join(", ", new[] { "candidate_city", "candidate_state", "candidate_country" }
                    .Select(key => cfg.GetValueOrDefault(key, "").Trim()).Where(part => part.Length > 0)),
            };
            answers.AddUserAnswers(ApplyRuntime.UnsavedFor(run.Id)); // as que você deu sem salvar (valem só para esta execução)
            var options = new ApplyAgentOptions
            {
                ConfirmBeforeSubmit = settings.ConfirmSubmit, AllowConsent = settings.AllowConsent,
                DiscardIneligible = DiscardsIneligible(job.Id, cfg),
                Blocklist = blocklist, RequestsReviewed = reviewed,
                PreviousAnswers = ApplyAgent.AssistantAnswers(_store.Logs(job.Id)),
            };
            if (_tuneOptions is not null) options = _tuneOptions(options);
            retryDelays = options.AiRetryDelays;

            await _browserLock.WaitAsync(ct);
            using var release = new LockRelease(_browserLock);
            await using var session = await _browsers.OpenAsync(new ApplyBrowserOptions(ProfileDir, settings.Headless, settings.BrowserPath.Length > 0 ? settings.BrowserPath : null), ct);
            var known = ApplyRuntime.Latest(domain);
            if (known.Count > 0) await session.AddCookiesAsync(known, ct);

            // Captcha pela IA: o modelo configurado (Gemini/OpenAI) e, como último recurso, os do TokenHarbor que aceitarem imagem.
            CaptchaSolver? captcha = settings.CaptchaAi && provider is "gemini" or "openai"
                ? new CaptchaSolver(async (prompt, png, schema, token) =>
                {
                    var used = model;
                    var reply = await _ai.VisionJsonAsync(prompt, png, "image/png", schema, call with { Purpose = AiPurpose.Decision }, onModel: label => used = label, ct: token);
                    var (usedProvider, usedModel) = AiClient.SplitModelLabel(provider, used);
                    return (reply, $"{usedProvider}/{usedModel}");
                }, line => _store.AppendLog(run.Id, line))
                : null;
            // Resgate: a mesma IA de visão, para a candidatura que ia travar (uma ação por vez, vendo a tela).
            ApplyRescue? rescue = settings.RescueAi && provider is "gemini" or "openai"
                ? new ApplyRescue(async (prompt, png, schema, token) =>
                {
                    var used = model;
                    var reply = await _ai.VisionJsonAsync(prompt, png, "image/png", schema, call with { Purpose = AiPurpose.Decision }, maxOutputTokens: 1024, onModel: label => used = label, ct: token);
                    var (usedProvider, usedModel) = AiClient.SplitModelLabel(provider, used);
                    return (reply, $"{usedProvider}/{usedModel}");
                }, line => _store.AppendLog(run.Id, line))
                : null;
            var recipes = settings.Recipes ? new ApplyRecipes(_store.Db) : null;
            var agent = new ApplyAgent(session,
                async (prompt, schema, token) =>
                {
                    var used = model;
                    var reply = await AiRetry.RunAsync(t => _ai.JsonAsync(prompt, schema, call, maxOutputTokens: 3000, temperature: 0.0, timeoutSeconds: 90, onModel: label => used = label, ct: t),
                        options.AiRetryDelays, line => _store.AppendLog(run.Id, line), token);
                    var (usedProvider, usedModel) = AiClient.SplitModelLabel(provider, used);
                    return (reply, $"{usedProvider}/{usedModel}");
                },
                answers, facts, files, options,
                line => _store.AppendLog(run.Id, line),
                (state, detail) =>
                {
                    _store.SetState(run.Id, state, detail, questionJson: state == ApplyStates.Running ? "" : null);
                    if (state == ApplyStates.ConfirmSubmit && _store.Get(run.Id) is { } fresh)
                        Notifier.Attention(fresh, $"\"{job.Title}\" está pronta para enviar. Confira e aprove em Filas → Candidaturas.");
                    if (state == ApplyStates.NeedsCaptcha && _store.Get(run.Id) is { } waiting)
                        Notifier.Attention(waiting, $"\"{job.Title}\": resolva o captcha na janela da automação que abriu; a candidatura continua sozinha.");
                },
                async filledSoFar =>
                {
                    var shot = await session.ScreenshotAsync(ct);
                    var path = Path.Combine(folder, "antes-do-envio.png");
                    await File.WriteAllBytesAsync(path, shot, ct);
                    _store.SetState(run.Id, ApplyStates.ConfirmSubmit, screenshot: path, filledJson: FilledJson(filledSoFar));
                }, captcha,
                questions =>
                {
                    _store.SetState(run.Id, ApplyStates.Question, $"{questions.Count} pergunta(s) para você; a página espera aberta", questionJson: ApplyStore.QuestionsJson(questions));
                    if (_store.Get(run.Id) is { } fresh)
                        Notifier.Attention(fresh, $"\"{job.Title}\" espera {questions.Count} resposta(s) sua(s) em Filas → Candidaturas; a página continua aberta.");
                }, rescue, recipes,
                (name, content) => File.WriteAllText(Path.Combine(folder, name), content)).ForRun(run.Id);
            _currentAgent = agent;
            current.Token.ThrowIfCancellationRequested();

            var outcome = await agent.RunAsync(new ApplyJob(job.Id, run.Id, job.Title, job.Company, job.Url, job.Description, job.Location), ct);
            Finish(run, job, outcome, folder);
        }
        catch (Exception) when (_held && !stop.IsCancellationRequested)
        {
            _store.Hold(run.Id);
            var onlyThis = Interlocked.Read(ref _stoppingRunId) == run.Id;
            if (onlyThis) _store.Park(run.Id);
            _store.AppendLog(run.Id, onlyThis ? "Interrompida: você parou esta candidatura" : "Interrompida: você parou a fila");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            _store.SetState(run.Id, ApplyStates.Pending, "interrompida (app fechando); recomeça depois");
            throw;
        }
        catch (OperationCanceledException)
        {
            if (_store.Get(run.Id)?.State != ApplyStates.Cancelled) _store.SetState(run.Id, ApplyStates.Cancelled, "interrompida por você");
        }
        catch (AiUnavailableException ex)
        {
            _store.AppendLog(run.Id, $"IA indisponível: recomeça do início às {DateTime.Now.AddMinutes(20):HH:mm}. {ex.Message}");
            _store.ForgiveAttempt(run.Id); // queda da IA não gasta o limite de tentativas por erro
            _store.SetState(run.Id, ApplyStates.Pending, $"IA indisponível ({ex.Message}); nova tentativa em 20 min", nextRunAt: DateTime.UtcNow.AddMinutes(20));
        }
        catch (Exception ex)
        {
            ex = new InvalidOperationException(FirstLine(ex.Message), ex); // o Playwright anexa um "Call log" de várias linhas
            _store.AppendLog(run.Id, $"Erro: {ex.Message}");
            if (run.Attempts - run.AttemptsAtRetry < 3) _store.SetState(run.Id, ApplyStates.Pending, $"erro ({Text.Take(ex.Message, 200)}); nova tentativa em 10 min", nextRunAt: DateTime.UtcNow.AddMinutes(10));
            else
            {
                _store.SetState(run.Id, ApplyStates.Failed, $"erro depois de {run.Attempts} tentativas: {Text.Take(ex.Message, 200)}");
                ApplyRuntime.ForgetUnsaved(run.Id);
                _store.MarkManual(job.Id, "a candidatura automática falhou");
            }
            _log.Add("warning", "auto-apply", $"Vaga #{job.Id}: candidatura automática falhou: {Text.Take(ex.Message, 300)}");
        }
        finally { _current = null; _currentAgent = null; Interlocked.Exchange(ref _currentRunId, 0); }
    }

    /// <summary>O login persistiu depois da sessão copiada e esta foi a primeira tentativa (desde o último pedido do usuário): vale tentar de novo sozinha.</summary>
    internal static bool RetriesLoginOnce(AgentOutcome outcome, ApplyRun run) =>
        outcome.State == ApplyStates.NeedsLogin && outcome.RetryWithSession && run.Attempts - run.AttemptsAtRetry < 2;

    private void Finish(ApplyRun run, JobInfo job, AgentOutcome outcome, string folder)
    {
        string? screenshot = null;
        if (outcome.Screenshot is { Length: > 0 } bytes)
        {
            screenshot = Path.Combine(folder, $"{outcome.State}-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            File.WriteAllBytes(screenshot, bytes);
        }
        var filled = FilledJson(outcome.Filled);
        var questions = outcome.Questions.Count > 0 ? ApplyStore.QuestionsJson(outcome.Questions) : "";
        _store.SetState(run.Id, outcome.State, outcome.Detail, url: outcome.Url, domain: outcome.Domain, questionJson: questions, filledJson: filled, screenshot: screenshot, model: outcome.Model);
        var fresh = _store.Get(run.Id)!;
        if (outcome.State is ApplyStates.Submitted or ApplyStates.Manual or ApplyStates.Cancelled or ApplyStates.Failed) ApplyRuntime.ForgetUnsaved(run.Id);
        switch (outcome.State)
        {
            case ApplyStates.Cancelled when outcome.Ineligible:
                _store.MarkIneligible(job.Id, outcome.Detail);
                _log.Add("info", "auto-apply", $"Vaga #{job.Id} descartada: {outcome.Detail}");
                Notifier.Attention(fresh, $"\"{job.Title}\" foi descartada: {outcome.Detail}.");
                break;
            case ApplyStates.Submitted:
                _store.RecordResult(run.Id, job.Id, "submitted", outcome.Url, outcome.Filled, outcome.Model);
                ApplyRuntime.Forget(outcome.Domain);
                _log.Add("success", "auto-apply", $"Vaga #{job.Id}: candidatura enviada automaticamente ({job.Title} — {job.Company}).");
                Notifier.Attention(fresh, $"Candidatura enviada: {job.Title} — {job.Company}.");
                break;
            case ApplyStates.Manual:
                if (outcome.SubmitClicked) _store.RecordResult(run.Id, job.Id, "submission-unknown", outcome.Url, outcome.Filled, outcome.Model);
                _store.MarkManual(job.Id, outcome.Detail);
                _log.Add("warning", "auto-apply", $"Vaga #{job.Id}: aplicar manualmente — {outcome.Detail}");
                Notifier.Attention(fresh, $"Aplicar manualmente \"{job.Title}\": {outcome.Detail}. Clique para abrir no seu navegador.", ManualUrl(job.Url, outcome.Url));
                break;
            case ApplyStates.NeedsLogin when PageDetectors.NeverCopy(outcome.Domain).Count > 0:
                // A sessão do usuário não é copiada para esses sites (o LinkedIn invalida um token usado em dois navegadores):
                // o login é feito uma vez no navegador da automação e fica salvo no perfil dele.
                _log.Add("info", "auto-apply", $"Vaga #{job.Id}: {outcome.Domain} espera o login feito uma vez no navegador da automação.");
                Notifier.Attention(fresh, $"{outcome.Domain} espera o login feito uma vez no navegador da automação. Clique e use \"Entrar no navegador da automação\" para \"{job.Title}\".");
                break;
            case ApplyStates.NeedsLogin when RetriesLoginOnce(outcome, run):
                // O site pediu login mesmo com a sessão copiada. Uma segunda tentativa, já com essa sessão no perfil do navegador,
                // costuma passar (o Gupy fazia isso toda vez); só depois dela o login passa a ser do usuário.
                _store.AppendLog(run.Id, $"{outcome.Domain} pediu login mesmo com a sua sessão; tentando mais uma vez sozinha");
                _store.SetState(run.Id, ApplyStates.Pending, $"{outcome.Domain} pediu login com a sessão copiada; nova tentativa", nextRunAt: DateTime.UtcNow);
                Wake();
                break;
            case ApplyStates.NeedsLogin when outcome.Detail.Contains("não aceitou", StringComparison.Ordinal) || PageDetectors.PerCompanyAccount(outcome.Domain):
                // Entrar de novo no navegador do usuário não adianta: o login tem de ser feito uma vez no navegador da automação.
                Notifier.Attention(fresh, $"{outcome.Domain} pede login próprio. Clique e use \"Entrar no navegador da automação\" para \"{job.Title}\".");
                break;
            case ApplyStates.NeedsLogin:
                Notifier.Attention(fresh, $"Faça login em {outcome.Domain} no seu navegador (clique para abrir). \"{job.Title}\" recomeça sozinha depois.", outcome.Url);
                break;
            case ApplyStates.Question:
                Notifier.Attention(fresh, $"\"{job.Title}\" tem {outcome.Questions.Count} pergunta(s) para você em Filas → Candidaturas.");
                break;
            case ApplyStates.AwaitingApproval:
                Notifier.Attention(fresh, $"\"{job.Title}\" está pronta para enviar: aprove em Filas → Candidaturas.");
                break;
            case ApplyStates.Stalled:
                // Travou: a vaga volta para você (a execução fica na lista, com "Tentar de novo").
                _store.MarkManual(job.Id, $"a candidatura automática travou ({outcome.Detail})");
                _log.Add("warning", "auto-apply", $"Vaga #{job.Id}: candidatura automática travou — {outcome.Detail}");
                Notifier.Attention(fresh, $"A candidatura de \"{job.Title}\" travou: {outcome.Detail}. Clique para continuar no seu navegador.", ManualUrl(job.Url, outcome.Url));
                break;
        }
    }

    /// <summary>
    /// A restrição por local do formulário descarta a vaga quando o filtro geográfico está ligado e não é só aviso, e a vaga não
    /// passou por oferecer visto (aí o candidato aceita se mudar).
    /// </summary>
    private bool DiscardsIneligible(long jobId, IReadOnlyDictionary<string, string> cfg)
    {
        if (!JobAssessment.GeoEnabled(cfg) || (cfg.GetValueOrDefault(JobAssessment.RestrictionWarningKey) ?? "").Trim() == "1") return false;
        if (!JobAssessment.AcceptsVisaSponsorship(cfg)) return true;
        using var connection = _db.Open();
        var assessment = connection.ExecuteScalar<string?>("SELECT assessment_json FROM ai_decisions WHERE job_id=@jobId ORDER BY id DESC LIMIT 1", new { jobId }) ?? "";
        return !assessment.Contains("\"visa_sponsorship\":\"offered\"", StringComparison.Ordinal);
    }

    private static string FirstLine(string message) => (message ?? "").Split('\n', 2)[0].Trim();

    private sealed class LockRelease(SemaphoreSlim gate) : IDisposable { public void Dispose() => gate.Release(); }

    /// <summary>
    /// Abre o navegador da automação na tela, no endereço de login do site, para o usuário entrar uma vez (sites que não aceitam a sessão
    /// copiada do navegador dele, como às vezes o LinkedIn). Quando ele fecha a janela, as candidaturas que esperavam login nesse site recomeçam.
    /// </summary>
    public async Task<string> OpenLoginWindowAsync(string url, CancellationToken ct = default)
    {
        if (_browsers is null) return "Navegador da candidatura indisponível nesta instalação.";
        if (!await _browserLock.WaitAsync(TimeSpan.FromSeconds(2), ct)) return "Uma candidatura está em andamento; tente de novo quando ela terminar.";
        var domain = PageDetectors.SiteKey(url);
        try
        {
            var settings = ApplySettings.Read(new SettingsStore(_db).All());
            await using (var session = await _browsers.OpenAsync(new ApplyBrowserOptions(ProfileDir, Headless: false, settings.BrowserPath.Length > 0 ? settings.BrowserPath : null, Visible: true), ct))
            {
                await session.GotoAsync(LoginUrlFor(url), ct);
                await session.WaitForCloseAsync(TimeSpan.FromMinutes(20), ct);
            }
        }
        finally { _browserLock.Release(); }
        int resumed;
        using (var connection = _db.Open())
        {
            var ids = connection.Query<long>("SELECT id FROM apply_runs WHERE state='needs_login' AND domain=@domain", new { domain }).ToList();
            foreach (var id in ids) { _store.Retry(id); _store.AppendLog(id, $"Login feito no navegador da automação ({domain}); recomeçando"); }
            resumed = ids.Count;
        }
        Wake();
        return resumed > 0 ? $"Janela fechada: {resumed} candidatura(s) de {domain} recomeçando." : "Janela fechada; o login fica salvo no navegador da automação.";
    }

    /// <summary>Página de login conhecida do site (no LinkedIn e no Indeed); nos outros, o próprio endereço, que já pede login.</summary>
    public static string LoginUrlFor(string url) => PageDetectors.RegistrableDomain(url) switch
    {
        "linkedin.com" => "https://www.linkedin.com/login",
        "indeed.com" => "https://secure.indeed.com/auth",
        _ => url,
    };

    /// <summary>
    /// Onde continuar à mão: a página em que a execução parou (formulário de ATS costuma abrir direto por ela); no LinkedIn e no Indeed,
    /// cuja candidatura é um modal que não se reabre por endereço, a vaga.
    /// </summary>
    public static string ManualUrl(string jobUrl, string stoppedAt)
    {
        if (!Uri.TryCreate(stoppedAt, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return jobUrl;
        var domain = PageDetectors.RegistrableDomain(stoppedAt);
        return domain is "linkedin.com" || domain.StartsWith("indeed.", StringComparison.Ordinal) ? PageDetectors.CanonicalJobUrl(jobUrl) : stoppedAt;
    }

    private static string FilledJson(IEnumerable<(string Question, string Answer, string Source)> filled) =>
        new JsonArray(filled.Select(f => (JsonNode?)new JsonObject { ["question"] = f.Question, ["answer"] = f.Answer, ["source"] = f.Source }).ToArray()).ToJsonString();

    /// <summary>Currículo (no idioma escolhido na triagem) e carta da vaga em arquivos, com nomes curtos como os da extensão.</summary>
    /// <summary>
    /// A carta não é mais gerada ao aprovar (<c>auto_cover_letter</c>): só quando a candidatura vai mesmo rodar e a vaga ainda não tem uma.
    /// Se a geração falhar, a candidatura segue sem carta (o formulário que pedir uma cai no fluxo normal de perguntas).
    /// </summary>
    private async Task EnsureLetterAsync(long jobId, CancellationToken ct)
    {
        if (_ensureLetter is null || ApplyProfile.CoverLetter(_db, jobId).Trim().Length > 0) return;
        try { await _ensureLetter(jobId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.Add("warning", "apply", $"Vaga #{jobId}: carta não gerada ({ex.Message}); a candidatura segue sem ela."); }
    }

    /// <summary>Texto do currículo sob medida: o já gravado para a vaga, com as suas edições, ou um novo.</summary>
    private async Task<string> TailoredBodyAsync(long jobId, CancellationToken ct)
    {
        if (_tailorResume is null) throw new InvalidOperationException("gerador de currículo indisponível");
        var (body, notes) = await _tailorResume(jobId, ct);
        if (notes.Count > 0) _log.Add("info", "apply", $"Vaga #{jobId}: currículo sob medida com {notes.Count} ponto(s) para conferir: {Text.Take(string.Join(" | ", notes), 800)}");
        return string.IsNullOrWhiteSpace(body) ? throw new InvalidOperationException("o texto veio vazio") : body;
    }

    public static string TailoredFileName(string first, long jobId, string language, string body)
    {
        var version = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body)))[..4].ToLowerInvariant();
        return $"{string.Join('_', new[] { "CV", first, $"{jobId}-{version}", language.ToUpperInvariant() }.Where(s => s.Length > 0))}.pdf";
    }

    private ApplyFiles PrepareFiles(JobInfo job, string folder, IReadOnlyDictionary<string, string> cfg, string? tailored)
    {
        using var connection = _db.Open();
        var language = connection.ExecuteScalar<string?>("SELECT resume_language FROM ai_decisions WHERE job_id=@id AND resume_language != '' ORDER BY id DESC LIMIT 1", new { id = job.Id })
            ?? (job.Language == "en" ? "en" : "pt");
        var other = Collector.LanguageDetector.IsOther(job.Title + "\n" + job.Description);
        if (other) language = "en";
        var first = new string(((cfg.GetValueOrDefault("candidate_name") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "")
            .Normalize(System.Text.NormalizationForm.FormD).Where(char.IsAsciiLetterOrDigit).ToArray());
        string? resumePath = null;
        if (tailored is not null)
        {
            // Nome único por vaga e por texto: o site guarda o arquivo pelo nome, e um refeito com o mesmo nome não era enviado.
            // O currículo sob medida sai no idioma da vaga.
            var lang = !other && job.Language is "en" or "pt" ? job.Language : language;
            resumePath = Path.Combine(folder, TailoredFileName(first, job.Id, lang, tailored));
            File.WriteAllBytes(resumePath, LetterExport.ResumePdf(tailored));
        }
        else foreach (var lang in new[] { language, language == "pt" ? "en" : "pt" })
        {
            if (ResumeActions.ReadPdf(connection, lang) is not { } pdf) continue;
            resumePath = Path.Combine(folder, $"{string.Join('_', new[] { "CV", first, lang.ToUpperInvariant() }.Where(s => s.Length > 0))}.pdf");
            File.WriteAllBytes(resumePath, pdf);
            break;
        }
        string? letterPath = null;
        if (LetterExport.LoadBody(_db, job.Id) is { Length: > 0 } body)
        {
            letterPath = Path.Combine(folder, $"{string.Join('_', new[] { "Cover_Letter", first }.Where(s => s.Length > 0))}.pdf");
            File.WriteAllBytes(letterPath, LetterExport.Pdf(body));
        }
        return new ApplyFiles(resumePath, letterPath, tailored is not null);
    }

    /// <summary>Uma pergunta de formulário para o Assistente, com o mesmo contexto e as mesmas regras do painel.</summary>
    private string AssistantContext(string question, IReadOnlyDictionary<string, string> cfg)
    {
        Dictionary<string, (string Summary, string AnalysisJson)> resumes;
        using (var connection = _db.Open())
            resumes = connection.Query<(string Language, string? Summary, string? Json)>("SELECT language, analysis_summary AS Summary, analysis_json AS Json FROM resumes")
                .ToDictionary(r => r.Language, r => (r.Summary ?? "", r.Json ?? ""));
        var extra = SupportDocs.ContextBlock(_db, question, SupportDocs.AssistantBudget);
        return Assistant.BuildContext(cfg, lang => resumes.TryGetValue(lang, out var row) ? row : null, extra);
    }

    private async Task<(string Text, string Model)> AskAssistantAsync(string question, IReadOnlyDictionary<string, string> cfg, AiCall call, string? tailored, CancellationToken ct)
    {
        var context = AssistantContext(question, cfg);
        var prompt = Assistant.BuildPrompt(Text.Take(question, Assistant.MaxQuestionChars), context) + FitToRole(tailored);
        var used = call.Model;
        var text = await _ai.TextAsync(prompt, call, maxOutputTokens: 900, temperature: 0.2, timeoutSeconds: 90, onModel: label => used = label, ct: ct);
        var (provider, model) = AiClient.SplitModelLabel(call.Provider, used);
        return (text ?? "", $"{provider}/{model}");
    }

    /// <summary>
    /// Só na candidatura: a resposta se ajusta à vaga (sem despejar a experiência técnica numa vaga de outra área) e, com currículo sob
    /// medida, conta a mesma história dele. Omite e reescreve; nunca nega o que o candidato tem.
    /// </summary>
    public static string FitToRole(string? tailoredResume) => """


This answer goes into the application for the job named in the question.
- Write it in the language of the form field itself (the last part of the question), whatever the language of the context.
- Whether the candidate is comfortable, willing or agrees to do something (cold calls, contract terms, schedule, travel) is their decision: unless the context states it, reply "MISSING:" or "FALTA:" and nothing else, even for a yes/no field.
When it describes experience or abilities:
- Use only what resembles the daily work of that job. Leave out unrelated projects, technology lists and seniority the job does not ask for.
- If the job is not a software or technical job, describe technical work by what it did for the business, in plain words, not by how it was built.
- 2 to 4 sentences, unless the question asks for more.
- Where the context lacks the experience asked about, give the closest transferable example without claiming the missing one.
- Leaving out is fine; denying is not. A direct question about a skill, degree, job title or tool is answered truthfully from the whole context. These rules never override the rules above about missing information and invention.
""" + (string.IsNullOrWhiteSpace(tailoredResume) ? "" : """


The resume attached to this application follows. Present experience the way it does, with the same emphasis. It adds no fact beyond the candidate context.

""" + Text.Take(tailoredResume, 6000));

    public void Dispose()
    {
        ApplyRuntime.WakeRequested -= Wake;
        ApplyRuntime.CookiesArrived -= OnCookiesArrived;
        _stop?.Cancel();
        _stop?.Dispose();
    }
}
