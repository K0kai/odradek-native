using System.Text.Json.Nodes;
using Dapper;
using Odradek.Core.Actions;
using Odradek.Core.Ai;
using Odradek.Core.Candidate;
using Odradek.Core.Data;
using Odradek.Core.Queue;

namespace Odradek.Core.Engines;

/// <summary>Dado da vaga ou da configuração que impede a triagem (o <c>ValueError</c> do Python): a vaga fica "blocked" com o motivo.</summary>
public sealed class TriageValidationException(string message) : Exception(message);

/// <summary>Resultado de <see cref="TriageService.AssessAsync"/>: a decisão mais o provedor, o modelo e o currículo que valeram.</summary>
public sealed record TriageDecision(JobAssessment.Outcome Outcome, string Provider, string Model, string ResumeLanguage, string ScoringVersion);

/// <summary>
/// Triagem automática de uma vaga (<c>process_auto_job</c>, <c>ai_assess_job</c>, <c>create_cover_letter</c> em <c>app.py</c>):
/// avalia, grava a decisão, gera a carta e move a vaga. A IA nunca envia e-mail sozinha.
/// </summary>
public sealed partial class TriageService(Database db, AiClient ai, Func<string, string>? secret = null)
{
    public const string DefaultJobSelectionPrompt = """
You are a fair, practical job-fit evaluator. Decide whether this candidate has a credible, evidence-backed path to succeed in THIS role, as a recruiter who wants good hires would: neither generous nor harsh.

- Start from the real day-to-day work (the duties), not from the wish-list. A requirement is mandatory only when the posting says so (required, mandatory, "X+ years"); everything else is a preference.
- Weigh gaps by importance. A missing core requirement matters; a missing secondary or "nice to have" tool is a modest gap, never an automatic rejection.
- Give credit for transferable and adjacent experience only when the profile proves the underlying capability (internal user support -> helpdesk, spreadsheet reporting -> data analysis), and name the bridge in one sentence.
- Portfolio projects cited in the profile are real evidence of skill with that technology, but they are not professional experience: never use them to satisfy "X years of experience".
- Treat different wording of the same skill as the same skill ("Postgres" and "PostgreSQL", "REST APIs" and "web services").
- Disregard requirements that contradict the posting itself (an internship asking for many years, a junior title demanding architect-level skills).
- For internships and entry-level roles, judge potential at the level the posting describes: an in-progress degree and the portfolio projects cited in the profile count as evidence of skill.
- Silence is not a restriction. If the posting says nothing about whether foreigners may apply, the work model or the location, do not treat that as a barrier. A restriction is real only when the posting states it; a language is required only when the posting states it.
- Remote does not mean open to anyone. A limit that includes the candidate, or a line only naming the job's base, is not a restriction.
- Visa sponsorship must be explicit; relocation help alone is not it.
- Always report real restrictions and authorization requirements: the program applies the candidate's settings.
- Never invent employers, degrees, skills, dates or experience that are absent from the candidate information.
""";

    public const string ExperiencePriorityRule = """
Experience coverage (CRITICAL — follow every time):
- Do NOT systematically ignore any role on the resume. If the candidate has
  multiple jobs, answers and letters should be able to draw on more than one
  when relevant — never write as if only a single employer existed.
- Choose what to emphasize by FIT to the question/job (stack, domain, impact),
  not by which role has more numbers and not by “always current” or “always oldest”.
- A strong past role (e.g. heavy automation impact) is worth mentioning when it
  supports the answer; the current role is worth mentioning when it shows what
  they do now / stack / employer. Prefer weaving both briefly over picking one
  and erasing the other.
- Still: never invent employers, dates, metrics, or skills. If space is tight
  (short form field), pick the single best-fitting fact — but across typical
  open answers and cover letters, avoid always defaulting to the same employer.
""";

    private readonly EventLogStore _log = new(db);
    private readonly Func<string, string> _secret = secret ?? (name => SecretStore.Get(name));

    private sealed class JobRow
    {
        public long Id { get; set; }
        public string? Title { get; set; }
        public string? Company { get; set; }
        public string? Location { get; set; }
        public string? Source { get; set; }
        public string? Url { get; set; }
        public string? Description { get; set; }
        public string? Language { get; set; }
        public string? SearchFilterId { get; set; }
        public string? SearchRemote { get; set; }
        public string? Status { get; set; }
    }

    private const string JobColumns = "id, title, company, location, source, url, description, language, search_filter_id, search_remote, status";

    public const string FinalProvidersKey = "triage_final_providers";

    /// <summary>Provedores de reserva cujo descarte vale sem esperar o principal (ids em <c>triage_final_providers</c>, separados por vírgula). Vazio: só abaixo de <c>triage_reserve_final_below</c>.</summary>
    public static HashSet<string> FinalProviders(IReadOnlyDictionary<string, string> cfg) =>
        (cfg.GetValueOrDefault(FinalProvidersKey) ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);

    private static AssessJob ToAssess(JobRow j) => new(j.Title ?? "", j.Company ?? "", j.Location ?? "", j.Description ?? "", j.Language ?? "", j.SearchRemote ?? "");

    // ------------------------------------------------------------ configuração

    public static string EffectivePrompt(IReadOnlyDictionary<string, string> cfg)
    {
        var custom = (cfg.GetValueOrDefault("job_selection_prompt") ?? "").Trim();
        return custom.Length > 0 ? custom : DefaultJobSelectionPrompt;
    }

    /// <summary>'transferable' quando a vaga veio do filtro Secundário (ids 'sec-', e 'tr-' do formato antigo).</summary>
    public static string JobTrack(string? searchFilterId)
    {
        var id = (searchFilterId ?? "").Trim();
        return id.StartsWith("sec-", StringComparison.Ordinal) || id.StartsWith("tr-", StringComparison.Ordinal) ? "transferable" : "core";
    }

    public static bool IsLinkedInJob(string? url, string? source, string? description, string? company)
    {
        var blob = string.Join(' ', url ?? "", source ?? "", description ?? "", company ?? "").ToLowerInvariant();
        return blob.Contains("linkedin.com", StringComparison.Ordinal) || (source ?? "").ToLowerInvariant().Contains("linkedin", StringComparison.Ordinal);
    }

    private (string Provider, string Model) ProviderAndModel(IReadOnlyDictionary<string, string> cfg) =>
        ((cfg.GetValueOrDefault("ai_provider") ?? "gemini").ToLowerInvariant(), (cfg.GetValueOrDefault("ai_model") ?? "gemini-3.5-flash-lite").Trim());

    // ------------------------------------------------------------ avaliação

    /// <summary>
    /// Triagem v2: requisitos × evidência verificada. Lança <see cref="TriageValidationException"/> ou <see cref="AiUnavailableException"/>.
    /// Com <paramref name="primaryOnly"/>, só o provedor principal decide (a confirmação de um descarte feito por modelo de reserva).
    /// </summary>
    public async Task<TriageDecision> AssessAsync(AssessJob job, IReadOnlyDictionary<string, string> cfg, string track = "core", CallJson? callJson = null,
        Action<string>? progress = null, CancellationToken ct = default, bool primaryOnly = false)
    {
        var say = progress ?? (_ => { });
        var language = job.Language;
        if (language is not ("pt" or "en")) throw new TriageValidationException("Idioma incerto; a IA não vai escolher um currículo por suposição.");
        Dictionary<string, string> summaries;
        using (var connection = db.Open()) summaries = ResumeData.Summaries(connection);
        var bundle = ResumeData.MergedProfile(db, language);
        var analyzed = summaries.Where(kv => kv.Value.Trim().Length > 0).Select(kv => kv.Key).ToHashSet();
        if (analyzed.Count == 0) throw new TriageValidationException("Faça upload e análise de pelo menos um currículo antes da triagem automática.");
        if (bundle is null)
            throw new AiUnavailableException("O perfil verificado do currículo ainda não foi gerado; a triagem tentará de novo após a reanálise.");
        var (profile, resumeNorm) = bundle.Value;

        var (provider, model) = ProviderAndModel(cfg);
        var lastModel = model;
        if (callJson is null)
        {
            var apiKey = _secret(provider);
            if (apiKey.Length == 0) throw new AiUnavailableException("Configure a chave da API de IA para ativar o julgamento automático.");
            var aiCall = new AiCall(provider, model, apiKey, AiPurpose.Decision);
            callJson = (prompt, schema, max, thinking, token, accept) =>
                ai.JsonAsync(prompt, schema, aiCall, maxOutputTokens: max, thinkingBudget: thinking, onModel: used => lastModel = used, ct: token, accept: accept, reserve: !primaryOnly);
        }
        say($"Avaliando com {provider}/{model}, trilha {track}, idioma da vaga {language}");
        var outcome = await JobAssessment.AssessAsync(job, cfg, profile, resumeNorm, callJson, language, EffectivePrompt(cfg), track, say, ct);
        // O currículo é escolhido pelo idioma da vaga (não pelo LLM); cai para o outro se ausente.
        var wanted = Collector.LanguageDetector.IsOther(job.Title + "\n" + job.Description) ? "en" : language;
        var resumeLanguage = analyzed.Contains(wanted) ? wanted : wanted == "pt" ? "en" : "pt";
        if (lastModel != model) say($"Modelo de fallback respondeu: {lastModel} (configurado: {model})");
        var (finalProvider, finalModel) = AiClient.SplitModelLabel(provider, lastModel); // "tokenharbor/x" → provedor tokenharbor, modelo x
        return new TriageDecision(outcome, finalProvider, finalModel, resumeLanguage, JobAssessment.ScoringVersion);
    }

    // ------------------------------------------------------------ carta

    /// <summary>Pede somente a carta; o modelo não recebe, cria ou altera o arquivo de currículo.</summary>
    public async Task<string> GenerateLetterAsync(string provider, string model, string language, AssessJob job, IReadOnlyDictionary<string, string> cfg,
        IReadOnlyList<string>? bridges = null, CancellationToken ct = default, string extra = "")
    {
        provider = provider.ToLowerInvariant().Trim();
        var languageName = language == "pt" ? "Portuguese" : "English";
        var facts = string.Join("\n", DeclaredFacts.Lines(cfg).Where(line => !DeclaredFacts.Denies(line))); // o que você não tem não vai para a carta
        var name = (cfg.GetValueOrDefault("candidate_name") ?? "").Trim();
        var bridgeBlock = "";
        if (bridges is { Count: > 0 })
            bridgeBlock = "Verified links between the candidate's real experience and this job's requirements "
                + "(use them to connect transferable experience explicitly; do not go beyond them):\n"
                + string.Join("\n", bridges.Take(8).Select(item => $"- {item}")) + "\n";
        var summary = cfg.GetValueOrDefault(language == "pt" ? "resume_summary_pt" : "resume_summary_en") ?? "";
        var prompt = $"""
Write a concise, specific cover letter in {languageName} for this job application.
Use only the candidate facts provided below. Never invent experience, qualifications, results, employers, dates, or skills. If facts are sparse, keep the letter brief and make no unsupported claims. Do not claim the candidate already applied. Return only the letter, with no subject line or commentary.

{ExperiencePriorityRule}

Candidate name: {(name.Length > 0 ? name : "[candidate name]")}
Candidate-provided facts:
{(facts.Length > 0 ? facts : "[No candidate facts provided.]")}
{bridgeBlock}Resume analysis summary (authoritative; do not invent beyond this):
{(summary.Length > 0 ? summary : "[No resume analysis provided.]")}{(extra.Length > 0 ? "\n\nVerified candidate material that is not in the resume (candidate facts too; use only what fits this job, and mention it explicitly when it covers a requirement):\n" + extra : "")}

Job title: {job.Title}
Company: {job.Company}
Location / eligibility: {job.Location}
Job description:
{Text.Take(Text.StripTags(job.Description), 10000)}

""";
        if (provider is not ("openai" or "gemini")) throw new TriageValidationException("Provedor de IA deve ser Gemini ou OpenAI.");
        var letter = await ai.TextAsync(prompt, new AiCall(provider, model, _secret(provider)), maxOutputTokens: 1400, temperature: 0.4, ct: ct);
        if (string.IsNullOrEmpty(letter)) throw new InvalidOperationException("A API não retornou uma carta de apresentação.");
        return letter;
    }

    /// <summary>Gera e grava a carta (substitui a anterior); a vaga "new"/"review" passa a "prepared". Devolve o id da carta.</summary>
    public async Task<long> CreateCoverLetterAsync(long jobId, string? resumeLanguage = null, IReadOnlyList<string>? bridges = null, CancellationToken ct = default)
    {
        var cfg = new SettingsStore(db).All();
        JobRow? job;
        Dictionary<string, string> summaries;
        using (var connection = db.Open())
        {
            job = connection.QueryFirstOrDefault<JobRow>($"SELECT {JobColumns} FROM jobs WHERE id=@jobId", new { jobId });
            summaries = ResumeData.Summaries(connection);
        }
        if (job is null) throw new TriageValidationException("Vaga não encontrada.");
        var language = !string.IsNullOrEmpty(resumeLanguage) ? resumeLanguage
            : job.Source != Collector.PostImport.Source && Collector.LanguageDetector.IsOther(job.Title + "\n" + job.Description) ? "en" // no post, o idioma foi confirmado por você
            : job.Language ?? "";
        if (language is not ("pt" or "en")) throw new TriageValidationException("Idioma da vaga incerto. Corrija o idioma antes de gerar a carta.");
        cfg["resume_summary_pt"] = summaries.GetValueOrDefault("pt", "");
        cfg["resume_summary_en"] = summaries.GetValueOrDefault("en", "");
        var (provider, model) = ProviderAndModel(cfg);
        var assess = ToAssess(job);
        var extra = SupportDocs.ContextBlock(db, $"{assess.Title} {Text.Take(Text.StripTags(assess.Description), 10000)}", SupportDocs.LetterBudget, language);
        var letter = await GenerateLetterAsync(provider, model, language, assess, cfg, bridges, ct, extra);
        var stamp = Clock.NowIso();
        long id;
        using (var connection = db.Open())
        using (var tx = connection.BeginTransaction())
        {
            connection.Execute(
                @"INSERT INTO cover_letters(job_id,language,provider,model,body,created_at,updated_at) VALUES(@jobId,@language,@provider,@model,@letter,@stamp,@stamp)
                  ON CONFLICT(job_id) DO UPDATE SET language=excluded.language,provider=excluded.provider,model=excluded.model,body=excluded.body,updated_at=excluded.updated_at",
                new { jobId, language, provider, model, letter, stamp }, tx);
            connection.Execute("UPDATE jobs SET status='prepared' WHERE id=@jobId AND status IN ('new','review')", new { jobId }, tx);
            id = connection.ExecuteScalar<long>("SELECT id FROM cover_letters WHERE job_id=@jobId", new { jobId }, tx);
            tx.Commit();
        }
        db.Bus.Publish(new JobsChanged([jobId]));
        return id;
    }

    // ------------------------------------------------------------ movimentos da vaga

    private void Execute(string sql, object args, long jobId)
    {
        using (var connection = db.Open()) connection.Execute(sql, args);
        db.Bus.Publish(new JobsChanged([jobId]));
    }

    /// <param name="queueForAutoApply">Falso quando a vaga só foi para você conferir (ressalva de local/experiência): quem decide é o usuário.</param>
    public void MarkWorthLooking(long jobId, int score, string reason, string detail, bool queueForAutoApply = true)
    {
        var note = Text.Take($"Vale a pena olhar (score {score}/100). {detail} Motivo da IA: {reason}", 900);
        using (var connection = db.Open())
        using (var tx = connection.BeginTransaction())
        {
            connection.Execute("UPDATE jobs SET status='worth', notes=@note WHERE id=@jobId", new { note, jobId }, tx);
            connection.Execute("UPDATE ai_decisions SET apply_channel='manual', apply_result=@result WHERE id=(SELECT MAX(id) FROM ai_decisions WHERE job_id=@jobId)",
                new { result = Text.Take(detail, 500), jobId }, tx);
            tx.Commit();
        }
        db.Bus.Publish(new JobsChanged([jobId]));
        _log.Add("info", "worth", $"Vaga #{jobId} enviada para 'Vale a pena olhar' — {detail}");
        if (queueForAutoApply) EnqueueBrowserApply(jobId);
    }

    /// <summary>Com a candidatura automática ligada, a vaga entra na fila do navegador (Filas → Candidaturas).</summary>
    private void EnqueueBrowserApply(long jobId)
    {
        try
        {
            if (new SettingsStore(db).Get("auto_apply_browser") != "1") return;
            if (new Apply.ApplyStore(db).Enqueue(jobId, "vaga aprovada na triagem") is { } runId)
            {
                _log.Add("info", "auto-apply", $"Vaga #{jobId} na fila da candidatura automática (#{runId}).");
                Apply.ApplyRuntime.Wake();
            }
        }
        catch (Exception ex) { _log.Add("warning", "auto-apply", $"Vaga #{jobId}: não entrou na fila da candidatura automática: {ex.Message}"); }
    }

    private void RecordBlocked(long jobId, string detail, long resumeId, long? coverLetterId)
    {
        using var connection = db.Open();
        connection.Execute(
            "INSERT INTO applications(job_id,channel,recipient,resume_id,cover_letter_id,status,detail,attempted_at) VALUES(@jobId,'none','',@resumeId,@coverLetterId,'blocked',@detail,@now)",
            new { jobId, resumeId, coverLetterId, detail = Text.Take(detail, 500), now = Clock.NowIso() });
    }

    // ------------------------------------------------------------ triagem completa

    /// <summary>Triagem com análise do currículo; a candidatura automática fica limitada a preparar a carta e mover a vaga.</summary>
    public async Task<string> ProcessAutoJobAsync(long jobId, Action<string>? progress = null, CancellationToken ct = default)
    {
        var say = progress ?? (_ => { });
        var cfg = new SettingsStore(db).All();
        JobRow? row;
        using (var connection = db.Open())
            row = connection.QueryFirstOrDefault<JobRow>($"SELECT {JobColumns} FROM jobs WHERE id=@jobId", new { jobId });
        if (row is null)
        {
            say($"Vaga #{jobId} não existe mais; nada a fazer");
            return "vaga removida";
        }
        var title = row.Title ?? "";
        say($"Vaga #{jobId}: {title} — {(string.IsNullOrEmpty(row.Company) ? "empresa n/d" : row.Company)} ({(string.IsNullOrEmpty(row.Location) ? "local n/d" : row.Location)})");
        _log.Add("info", "auto-apply", $"Triagem da vaga #{jobId}: {title}");
        var excluded = RegionFilter.ExcludedReason(row.Location, row.Title, row.Description);
        if (excluded.Length > 0) // sem chamar a IA: vagas da Índia já coletadas antes do filtro também saem da fila
        {
            Execute("UPDATE jobs SET status='ignored', notes=@note WHERE id=@jobId", new { note = $"Região excluída: {excluded}.", jobId }, jobId);
            _log.Add("info", "auto-apply", $"Vaga #{jobId} ignorada sem triagem: {excluded}.");
            say($"Ignorada sem chamar a IA — região excluída: {excluded}");
            return $"vaga {jobId}: região excluída";
        }
        var blockedTerm = TitleFilter.BlockedTerm(row.Title, cfg.GetValueOrDefault(TitleFilter.SettingKey)); // lista negra de títulos: também sem IA
        if (blockedTerm.Length > 0)
        {
            Execute("UPDATE jobs SET status='ignored', notes=@note WHERE id=@jobId", new { note = $"Título bloqueado: {blockedTerm}.", jobId }, jobId);
            _log.Add("info", "auto-apply", $"Vaga #{jobId} ignorada sem triagem: título contém \"{blockedTerm}\".");
            say($"Ignorada sem chamar a IA — título bloqueado: {blockedTerm}");
            return $"vaga {jobId}: título bloqueado";
        }

        // Um descarte feito por modelo de reserva é provisório: a vaga volta aqui só com o provedor principal, que confirma ou desfaz.
        var primaryProvider = ProviderAndModel(cfg).Provider;
        bool confirming;
        var finalProviders = FinalProviders(cfg);
        using (var connection = db.Open())
        {
            var last = connection.QueryFirstOrDefault<(string Provider, long Apply)?>("SELECT provider, should_apply FROM ai_decisions WHERE job_id=@jobId ORDER BY id DESC LIMIT 1", new { jobId });
            // O descarte de um provedor liberado em triage_final_providers já é definitivo: não espera o principal.
            confirming = last is { Apply: 0 } l && !string.Equals(l.Provider, primaryProvider, StringComparison.Ordinal) && !finalProviders.Contains(l.Provider);
        }
        if (confirming) say($"Descarte anterior feito por modelo de reserva: só o {primaryProvider} decide agora");
        var primaryModel = ProviderAndModel(cfg).Model;
        if (confirming && ai.PrimaryWait(primaryProvider, primaryModel) is { } parked)
        {
            // O principal está sem cota (o Gemini diz até quando): nem chama, e a fila guarda o item até lá sem gastar tentativas.
            var back = DateTime.Now.Add(parked);
            say($"O {primaryProvider} está sem cota até {back:dd/MM HH:mm}; a confirmação espera até lá");
            throw new AiUnavailableException($"Aguardando o {primaryProvider} (sem cota até {back:dd/MM HH:mm}) para confirmar o descarte.") { PausesQueue = false, RetryAfter = parked };
        }

        TriageDecision decision;
        try
        {
            decision = await AssessAsync(ToAssess(row), cfg, JobTrack(row.SearchFilterId), progress: say, ct: ct, primaryOnly: confirming);
        }
        catch (AiUnavailableException ex)
        {
            say($"IA indisponível: {ex.Message}"); // segue para a fila repetir com backoff
            // Confirmar um descarte de reserva só o provedor principal pode: se ele está sem cota, este item espera, mas a fila das vagas novas segue.
            if (confirming && ex.PausesQueue)
                throw new AiUnavailableException(ex.Message, ex)
                {
                    HttpStatus = ex.HttpStatus, RetryAfter = ai.PrimaryWait(primaryProvider, primaryModel) ?? ex.RetryAfter, DailyQuota = ex.DailyQuota, Transient = ex.Transient, PausesQueue = false,
                };
            throw;
        }
        catch (TriageValidationException ex)
        {
            Execute("UPDATE jobs SET status='blocked', notes=@note WHERE id=@jobId", new { note = ex.Message, jobId }, jobId);
            _log.Add("warning", "auto-apply", $"Vaga #{jobId}: {ex.Message}");
            say($"Bloqueada antes da IA: {ex.Message}");
            return $"vaga {jobId}: {ex.Message}";
        }

        // A aprovação já aplica o mínimo da trilha (core/transferível), bloqueios e revisão cética.
        var outcome = decision.Outcome;
        var qualifies = outcome.ShouldApply;
        var resumeLanguage = decision.ResumeLanguage;
        using (var connection = db.Open())
            connection.Execute(
                @"INSERT INTO ai_decisions(job_id,decided_at,match_score,should_apply,letter_required,reason,resume_language,apply_channel,apply_result,assessment_json,scoring_version,provider,model)
                  VALUES(@jobId,@now,@score,@apply,@letter,@reason,@resumeLanguage,'','',@assessment,@version,@provider,@model)",
                new
                {
                    jobId, now = Clock.NowIso(), score = outcome.MatchScore, apply = qualifies ? 1 : 0, letter = outcome.LetterRequired ? 1 : 0, reason = outcome.Reason,
                    resumeLanguage, assessment = outcome.Assessment.ToJsonString(Json.Options), version = decision.ScoringVersion, provider = decision.Provider, model = decision.Model,
                });
        db.Bus.Publish(new JobsChanged([jobId]));
        _log.Add("info", "auto-apply",
            $"Vaga #{jobId}: score {outcome.MatchScore}/100, aprovada={(qualifies ? "True" : "False")}, trilha={outcome.Track}, CV={resumeLanguage}. {outcome.Reason}");
        say($"Decisão: {(qualifies ? "APROVADA" : "DESCARTADA")} · score {outcome.MatchScore}/100 · trilha {outcome.Track} · CV {resumeLanguage} · modelo {decision.Provider}/{decision.Model}");
        say($"Raciocínio da IA: {outcome.Reason}");
        if (!qualifies)
        {
            // Nota alta e tudo atendido, com a recusa vindo só de local ou de tempo de experiência: não é descarte, é conferência.
            if (outcome.WorthReviewing)
            {
                var soft = string.Join("; ", (outcome.Assessment["decision"]?["soft_blocks"] as JsonArray)?.Select(node => node?.GetValue<string>() ?? "") ?? []);
                say("Vaga movida para 'Vale a pena olhar': a recusa é só de local ou de tempo de experiência");
                MarkWorthLooking(jobId, outcome.MatchScore, outcome.Reason,
                    $"Ressalva de local/tempo de experiência ({Text.Take(soft, 200)}). Confira se vale a pena e candidate-se pela extensão.", queueForAutoApply: false);
                return $"vaga {jobId}: vale a pena olhar — ressalva de local/experiência (score {outcome.MatchScore})";
            }
            // Nota muito baixa não precisa de segunda opinião: o Gemini aprova a partir de 60 (e quase nunca abaixo de 70), então confirmar um 12 ou um 0 só gasta cota.
            var finalBelow = int.TryParse(cfg.GetValueOrDefault("triage_reserve_final_below"), out var floor) ? floor : 40;
            if (!string.Equals(decision.Provider, primaryProvider, StringComparison.OrdinalIgnoreCase) && !finalProviders.Contains(decision.Provider.ToLowerInvariant()) && outcome.MatchScore >= finalBelow)
            {
                // Modelo de reserva não descarta sozinho: ele pode errar (ver "A auditoria que um modelo pequeno não fez"). A vaga espera em análise
                // e a fila repete só com o provedor principal. A decisão fica gravada para consulta.
                var by = $"{decision.Provider}/{decision.Model}";
                Execute("UPDATE jobs SET status='review', notes=@note WHERE id=@jobId",
                    new { note = Text.Take($"Descarte provisório de {by} (score {outcome.MatchScore}/100): aguardando o {primaryProvider} confirmar. {outcome.Reason}", 900), jobId }, jobId);
                _log.Add("info", "auto-apply", $"Vaga #{jobId}: descarte de {by} é provisório; aguardando o {primaryProvider} confirmar.");
                say($"Descarte feito por modelo de reserva ({by}): a vaga fica em análise até o {primaryProvider} confirmar");
                // Não trava a fila das outras vagas; com o principal sem cota, o item já fica guardado até ele voltar.
                throw new AiUnavailableException($"Descarte provisório de {by}: aguardando o {primaryProvider} confirmar.")
                {
                    PausesQueue = false, RetryAfter = ai.PrimaryWait(primaryProvider, primaryModel),
                };
            }
            Execute("UPDATE jobs SET status='ignored', notes=@note WHERE id=@jobId", new { note = $"IA: score {outcome.MatchScore}/100. {outcome.Reason}", jobId }, jobId);
            _log.Add("info", "auto-apply", $"Vaga #{jobId} ignorada (bloqueio, cobertura ou score abaixo do mínimo).");
            say("Vaga movida para descartadas (bloqueio, cobertura ou score abaixo do mínimo)");
            return $"IA descartou vaga {jobId} ({outcome.MatchScore}/100)";
        }

        ResumeRecord? resume;
        using (var connection = db.Open()) resume = ResumeData.Get(connection, resumeLanguage);
        if (resume is null || resume.AnalysisSummary.Trim().Length == 0)
        {
            Execute("UPDATE jobs SET status='blocked', notes=@note WHERE id=@jobId", new { note = $"Sem currículo analisado em {resumeLanguage}.", jobId }, jobId);
            say($"Bloqueada: currículo {resumeLanguage} sem análise");
            return $"vaga {jobId}: currículo {resumeLanguage} ausente";
        }

        long? coverId = null;
        if (cfg.GetValueOrDefault("auto_cover_letter") == "1")
        {
            say($"Gerando carta de apresentação ({resumeLanguage})");
            try
            {
                coverId = await CreateCoverLetterAsync(jobId, resumeLanguage, outcome.Bridges, ct);
            }
            catch (AiUnavailableException ex)
            {
                say($"IA indisponível ao gerar a carta: {ex.Message}");
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Execute("UPDATE jobs SET status='blocked', notes=@note WHERE id=@jobId", new { note = $"Falha ao gerar carta: {ex.Message}", jobId }, jobId);
                say($"Falha ao gerar a carta: {ex.Message}");
                return $"vaga {jobId}: falha na carta";
            }
            say("Carta de apresentação pronta");
        }
        else say("Carta não gerada (sob demanda): use \"Gerar carta\" no card da vaga");

        var score = outcome.MatchScore;

        // Candidaturas via página web ficam para o usuário no Chrome com a extensão.
        if (IsLinkedInJob(row.Url, row.Source, row.Description, row.Company))
        {
            say("Vaga do LinkedIn: movida para 'Vale a pena olhar' (candidatura manual pela extensão)");
            MarkWorthLooking(jobId, score, outcome.Reason, coverId is null ? "Vaga do LinkedIn. Abra no Chrome e use Odradek Autofill para preencher manualmente (a carta sai por \"Gerar carta\")."
                : "Vaga do LinkedIn — carta preparada. Abra no Chrome e use Odradek Autofill para preencher manualmente.");
            return $"vaga {jobId}: vale a pena olhar (LinkedIn, score {score})";
        }

        // A IA nunca envia e-mail sozinha: com contato detectado, a vaga espera a confirmação do usuário no card.
        var recipients = Emails.JobContacts(row.Description, row.Url, row.Company);
        if (recipients.Count == 0)
        {
            const string detail = "Nenhum e-mail de contato encontrado na vaga.";
            say($"{detail} Movida para 'Vale a pena olhar' (candidatura manual pela extensão)");
            RecordBlocked(jobId, detail, resume.Id, coverId);
            MarkWorthLooking(jobId, score, outcome.Reason, $"Envio por e-mail indisponível ({detail}) Abra a vaga no Chrome e use Odradek Autofill.");
            return $"vaga {jobId}: vale a pena olhar — {detail}";
        }
        var shown = string.Join(", ", recipients.Take(3));
        say($"E-mail de contato detectado ({shown}). Nada foi enviado: aguardando sua confirmação no card da vaga");
        MarkWorthLooking(jobId, score, outcome.Reason,
            $"E-mail de contato detectado ({shown}). {(coverId is null ? "Gere a carta, revise e confirme" : "Revise a carta e confirme")} o envio no card da vaga; nada foi enviado.");
        return $"vaga {jobId}: vale a pena olhar — e-mail de contato detectado, aguardando sua confirmação (score {score})";
    }

    /// <summary>Handler do tipo <c>job_apply</c> da fila.</summary>
    public QueueHandler ApplyHandler => async (job, ct) =>
    {
        var jobId = (long)JobAssessment.Number(job.Payload["job_id"]);
        if (jobId == 0) throw new NonRetryableException("job_id ausente no payload da fila.");
        return await ProcessAutoJobAsync(jobId, job.Progress, ct);
    };
}
