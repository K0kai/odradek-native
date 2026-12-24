using Dapper;
using Odradek.Core.Ai;
using Odradek.Core.Candidate;
using Odradek.Core.Data;

namespace Odradek.Core.Engines;

/// <summary>
/// Medição em sombra: nas horas ociosas, um provedor de reserva (por exemplo o Codex) avalia vagas que o provedor principal já decidiu, e só a decisão é gravada
/// (<c>ai_shadow</c>); a vaga, a fila e as decisões reais não mudam. Em poucos dias dá pares suficientes para fixar a nota de corte de cada reserva e para medir
/// qualquer ajuste de prompt com dados de verdade. Vale só para os provedores listados em <c>ai_shadow_providers</c>, com um limite de vagas por dia
/// (<c>ai_shadow_daily_limit</c>), uma chamada por vez, e para quando a fila está trabalhando.
/// </summary>
public sealed class ShadowService(Database db, AiClient ai, TriageService triage)
{
    public const string ProvidersKey = "ai_shadow_providers", DailyLimitKey = "ai_shadow_daily_limit";
    private const int DefaultDailyLimit = 20, ReportEvery = 10, ErrorPauseMinutes = 30;
    private static readonly TimeSpan Busy = TimeSpan.FromSeconds(60), Next = TimeSpan.FromSeconds(5);

    private readonly Dictionary<string, DateTime> _pausedUntil = new();
    private readonly EventLogStore _log = new(db);

    public async Task RunAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(45), ct).ContinueWith(_ => { }); // o app termina de abrir antes
        while (!ct.IsCancellationRequested)
        {
            var wait = Busy;
            try { if (await StepAsync(ct)) wait = Next; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception exc)
            {
                _log.Add("warning", "shadow", $"Medição em sombra: {exc.Message}");
                wait = TimeSpan.FromMinutes(5);
            }
            try { await Task.Delay(wait, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    public static List<string> Providers(IReadOnlyDictionary<string, string> cfg) =>
        (cfg.GetValueOrDefault(ProvidersKey) ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant()).Distinct().ToList();

    /// <summary>Julga uma vaga com o próximo provedor que puder. Devolve se alguma vaga foi julgada (para o laço não esperar à toa).</summary>
    public async Task<bool> StepAsync(CancellationToken ct)
    {
        var cfg = new SettingsStore(db).All();
        var providers = Providers(cfg);
        if (providers.Count == 0) return false;
        if (QueueBusy()) return false;
        var primary = (cfg.GetValueOrDefault("ai_provider") ?? "gemini").ToLowerInvariant();
        var limit = int.TryParse(cfg.GetValueOrDefault(DailyLimitKey), out var l) && l > 0 ? l : DefaultDailyLimit;
        foreach (var id in providers.Where(p => p != primary))
        {
            if (_pausedUntil.TryGetValue(id, out var until) && until > DateTime.UtcNow) continue;
            var runtime = ai.ProviderRuntime(id);
            if (runtime is null || runtime.Entry.Models.Count == 0) continue;
            if (CountToday(id) >= limit) continue;
            if (PickJob(id, primary) is not { } pick) continue;
            await JudgeAsync(pick, runtime, primary, cfg, ct);
            return true;
        }
        return false;
    }

    private sealed record Pick(long JobId, int Score, bool Approved, string? Filter);

    private bool QueueBusy()
    {
        using var connection = db.Open();
        // Também o que espera a vez ou a repetição (um item em retry fica "pending"): entre uma tentativa e outra a fila não está ociosa, e a medição
        // gastava a cota das reservas (codex, tokenharbor, openrouter) justo quando a triagem precisava delas. Item parado por você não conta.
        return connection.ExecuteScalar<long>("SELECT COUNT(*) FROM queue_jobs WHERE status='running' OR (status='pending' AND next_run_at < @held)",
            new { held = QueuePause.HeldAt }) > 0;
    }

    private long CountToday(string provider)
    {
        using var connection = db.Open();
        return connection.ExecuteScalar<long>("SELECT COUNT(*) FROM ai_shadow WHERE provider=@provider AND created_at >= @since",
            new { provider, since = DateTime.UtcNow.Date.ToString("yyyy-MM-dd") });
    }

    /// <summary>Próxima vaga que o principal decidiu e este provedor ainda não viu (erro só se repete depois de 6 horas). Equilibra: 1 aprovada para cada 2 descartadas, porque as aprovadas são poucas e valem mais.</summary>
    private Pick? PickJob(string provider, string primary)
    {
        using var connection = db.Open();
        var counts = connection.Query<(int Apply, long N)>("SELECT reference_apply, COUNT(*) FROM ai_shadow WHERE provider=@provider AND error='' GROUP BY reference_apply", new { provider })
            .ToDictionary(r => r.Apply, r => r.N);
        var wantApproved = counts.GetValueOrDefault(1) * 2 <= counts.GetValueOrDefault(0);
        var retryCutoff = DateTime.UtcNow.AddHours(-6).ToString("yyyy-MM-ddTHH:mm:ss");
        foreach (var approved in new[] { wantApproved, !wantApproved })
        {
            var pick = connection.QueryFirstOrDefault<(long, int, int, string?)?>(
                @"SELECT d.job_id, d.match_score, d.should_apply, j.search_filter_id
                  FROM ai_decisions d JOIN jobs j ON j.id=d.job_id
                  WHERE d.provider=@primary AND d.should_apply=@approved
                    AND d.id=(SELECT MAX(x.id) FROM ai_decisions x WHERE x.job_id=d.job_id AND x.provider=@primary)
                    AND length(j.description) > 300 AND j.language IN ('pt','en')
                    AND NOT EXISTS (SELECT 1 FROM ai_shadow s WHERE s.job_id=d.job_id AND s.provider=@provider AND (s.error='' OR s.created_at > @retryCutoff))
                  ORDER BY RANDOM() LIMIT 1", new { primary, approved = approved ? 1 : 0, provider, retryCutoff });
            if (pick is { } p) return new Pick(p.Item1, p.Item2, p.Item3 == 1, p.Item4);
        }
        return null;
    }

    private async Task JudgeAsync(Pick pick, AiProviderRuntime runtime, string primary, IReadOnlyDictionary<string, string> cfg, CancellationToken ct)
    {
        var entry = runtime.Entry;
        var model = entry.Models[0];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int? score = null, apply = null;
        string reason = "", json = "", error = "";
        try
        {
            AssessJob job;
            using (var connection = db.Open())
            {
                var row = connection.QueryFirst<(string? Title, string? Company, string? Location, string? Description, string? Language, string? SearchRemote)>(
                    "SELECT title AS Title, company AS Company, location AS Location, description AS Description, language AS Language, search_remote AS SearchRemote FROM jobs WHERE id=@id", new { id = pick.JobId });
                job = new AssessJob(row.Title ?? "", row.Company ?? "", row.Location ?? "", row.Description ?? "", row.Language ?? "", row.SearchRemote ?? "");
            }
            var call = new AiCall(entry.Id, model, runtime.Key.Length > 0 ? runtime.Key : "cli", AiPurpose.Decision, Pinned: true);
            var decision = await triage.AssessAsync(job, cfg, TriageService.JobTrack(pick.Filter), (prompt, schema, max, thinking, token, accept) =>
                ai.JsonAsync(prompt, schema, call, maxOutputTokens: max, thinkingBudget: thinking, timeoutSeconds: 300, ct: token, accept: accept, reserve: false), ct: ct);
            score = decision.Outcome.MatchScore;
            apply = decision.Outcome.ShouldApply ? 1 : 0;
            reason = Text.Take(decision.Outcome.Reason, 900);
            json = decision.Outcome.Assessment.ToJsonString();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exc)
        {
            error = Text.Take(exc.Message.Replace('\n', ' '), 400);
            // Limite da conta, chave ou provedor fora do ar: insistir só gasta cota; volta mais tarde.
            if (exc is AiUnavailableException and not AiResponseException) _pausedUntil[entry.Id] = DateTime.UtcNow.AddMinutes(ErrorPauseMinutes);
        }
        using (var connection = db.Open())
            connection.Execute(
                @"INSERT INTO ai_shadow(job_id, provider, model, created_at, seconds, match_score, should_apply, reference_provider, reference_score, reference_apply, reason, assessment_json, error)
                  VALUES(@JobId, @Provider, @Model, @Now, @Seconds, @score, @apply, @primary, @RefScore, @RefApply, @reason, @json, @error)",
                new { pick.JobId, Provider = entry.Id, Model = model, Now = Clock.NowIso(), Seconds = clock.Elapsed.TotalSeconds, score, apply, primary, RefScore = pick.Score, RefApply = pick.Approved ? 1 : 0, reason, json, error });
        var done = ShadowReport.Build(db).FirstOrDefault(s => s.Provider == entry.Id);
        if (done is not null && done.Jobs % ReportEvery == 0) _log.Add("info", "shadow", ShadowReport.Line(done));
    }
}
