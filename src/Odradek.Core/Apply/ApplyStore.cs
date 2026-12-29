using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Odradek.Core.Data;

namespace Odradek.Core.Apply;

/// <summary>Uma candidatura automática (linha de <c>apply_runs</c>).</summary>
public sealed record ApplyRun(
    long Id, long JobId, string State, string Detail, string Url, string Domain, long Steps, long Attempts, string QuestionJson, string FilledJson,
    string ScreenshotPath, string Model, bool SubmitApproved, string Log, string NextRunAt, string CreatedAt, string UpdatedAt, string? FinishedAt,
    string Title = "", string Company = "", long Priority = 0, long AttemptsAtRetry = 0, string JobStatus = "", bool TailoredResume = false)
{
    public IReadOnlyList<OpenQuestion> Questions => ApplyStore.ParseQuestions(QuestionJson);
}

/// <summary>
/// Estados de uma candidatura. O executor só pega <see cref="Pending"/>; os de espera aguardam o usuário (login, pergunta, aprovação do envio)
/// e voltam a pendente quando ele age; os finais não mudam mais.
/// </summary>
public static class ApplyStates
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string NeedsLogin = "needs_login";
    public const string NeedsCaptcha = "needs_captcha";
    public const string Question = "question";
    public const string ConfirmSubmit = "confirm_submit";
    public const string AwaitingApproval = "awaiting_approval";
    public const string Stalled = "stalled";
    public const string Submitted = "submitted";
    public const string Manual = "manual";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static readonly string[] Waiting = [NeedsLogin, Question, AwaitingApproval, Stalled];
    public static readonly string[] Final = [Submitted, Manual, Failed, Cancelled];
    public static readonly string[] Active = [Pending, Running, NeedsCaptcha, ConfirmSubmit, NeedsLogin, Question, AwaitingApproval, Stalled];

    public static string Label(string state) => state switch
    {
        Pending => "Na fila",
        Running => "Preenchendo",
        NeedsLogin => "Precisa de login",
        NeedsCaptcha => "Captcha: resolva na janela",
        Question => "Pergunta para você",
        ConfirmSubmit => "Confirme o envio",
        AwaitingApproval => "Aguardando aprovação do envio",
        Stalled => "Travou",
        Submitted => "Enviada",
        Manual => "Aplicar manualmente",
        Failed => "Falhou",
        Cancelled => "Cancelada",
        _ => state,
    };
}

/// <summary>Leitura e gravação das candidaturas automáticas, das respostas do usuário e do resultado na vaga.</summary>
public sealed class ApplyStore(Database db)
{
    private const string Columns = """
        r.id AS Id, r.job_id AS JobId, r.state AS State, r.detail AS Detail, r.url AS Url, r.domain AS Domain, r.steps AS Steps, r.attempts AS Attempts,
        r.question_json AS QuestionJson, r.filled_json AS FilledJson, r.screenshot_path AS ScreenshotPath, r.model AS Model,
        r.submit_approved AS SubmitApproved, r.log AS Log, r.next_run_at AS NextRunAt, r.created_at AS CreatedAt, r.updated_at AS UpdatedAt,
        r.finished_at AS FinishedAt, COALESCE(j.title,'') AS Title, COALESCE(j.company,'') AS Company, r.priority AS Priority, r.attempts_at_retry AS AttemptsAtRetry,
        COALESCE(j.status,'') AS JobStatus, r.tailored_resume AS TailoredResume
        """;

    public const int MaxLogChars = 16_000;

    public Database Db => db;

    /// <summary>Linha crua (o Dapper converte INTEGER em bool só por propriedade, não pelo construtor do record).</summary>
    private sealed class Row
    {
        public long Id { get; set; }
        public long JobId { get; set; }
        public string State { get; set; } = "";
        public string Detail { get; set; } = "";
        public string Url { get; set; } = "";
        public string Domain { get; set; } = "";
        public long Steps { get; set; }
        public long Attempts { get; set; }
        public string QuestionJson { get; set; } = "";
        public string FilledJson { get; set; } = "";
        public string ScreenshotPath { get; set; } = "";
        public string Model { get; set; } = "";
        public long SubmitApproved { get; set; }
        public string Log { get; set; } = "";
        public string NextRunAt { get; set; } = "";
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
        public string? FinishedAt { get; set; }
        public string Title { get; set; } = "";
        public string Company { get; set; } = "";
        public long Priority { get; set; }
        public long AttemptsAtRetry { get; set; }
        public string JobStatus { get; set; } = "";
        public long TailoredResume { get; set; }

        public ApplyRun ToRun() => new(Id, JobId, State, Detail, Url, Domain, Steps, Attempts, QuestionJson, FilledJson, ScreenshotPath, Model,
            SubmitApproved != 0, Log, NextRunAt, CreatedAt, UpdatedAt, FinishedAt, Title, Company, Priority, AttemptsAtRetry, JobStatus, TailoredResume != 0);
    }

    private void Changed(long? id) => db.Bus.Publish(new ApplyRunsChanged(id));

    // ------------------------------------------------------------ fila

    /// <summary>Cria a candidatura da vaga, ou devolve a ativa que já existe. <c>null</c> quando a vaga não existe ou já foi aplicada.</summary>
    public long? Enqueue(long jobId, string reason = "", bool tailoredResume = false)
    {
        long created;
        using (var connection = db.Open())
        using (var tx = connection.BeginTransaction())
        {
            var status = connection.ExecuteScalar<string?>("SELECT status FROM jobs WHERE id=@jobId", new { jobId }, tx);
            if (status is null or "applied") return null;
            if (Collector.PostImport.IsPostUrl(connection.ExecuteScalar<string?>("SELECT url FROM jobs WHERE id=@jobId", new { jobId }, tx))) return null; // sem página para preencher
            var existing = connection.ExecuteScalar<long?>(
                $"SELECT id FROM apply_runs WHERE job_id=@jobId AND state IN ({InList(ApplyStates.Active)}) ORDER BY id DESC LIMIT 1", new { jobId }, tx);
            if (existing is { } id) return id;
            var now = Clock.NowIso();
            created = connection.ExecuteScalar<long>(
                "INSERT INTO apply_runs(job_id,state,detail,next_run_at,created_at,updated_at,tailored_resume) VALUES(@jobId,'pending',@reason,@now,@now,@now,@tailoredResume) RETURNING id",
                new { jobId, reason = Text.Take(reason, 300), now, tailoredResume }, tx);
            tx.Commit();
        }
        Changed(created);
        return created;
    }

    /// <summary>Os registros de todas as candidaturas da vaga.</summary>
    public List<string> Logs(long jobId)
    {
        using var connection = db.Open();
        return connection.Query<string>("SELECT log FROM apply_runs WHERE job_id=@jobId", new { jobId }).ToList();
    }

    private static string InList(IEnumerable<string> states) => string.Join(",", states.Select(s => $"'{s}'"));

    public ApplyRun? Get(long id)
    {
        using var connection = db.Open();
        return connection.QueryFirstOrDefault<Row>($"SELECT {Columns} FROM apply_runs r LEFT JOIN jobs j ON j.id=r.job_id WHERE r.id=@id", new { id })?.ToRun();
    }

    /// <summary>As mais recentes primeiro, com as que pedem algo ao usuário no topo.</summary>
    public List<ApplyRun> List(int limit = 200)
    {
        using var connection = db.Open();
        return connection.Query<Row>(
            $"""
            SELECT {Columns} FROM apply_runs r LEFT JOIN jobs j ON j.id=r.job_id
            ORDER BY CASE WHEN r.state IN ({InList(ApplyStates.Waiting)},'{ApplyStates.NeedsCaptcha}','{ApplyStates.ConfirmSubmit}') THEN 0
                          WHEN r.state IN ('{ApplyStates.Running}','{ApplyStates.Pending}') THEN 1 ELSE 2 END, r.id DESC
            LIMIT @limit
            """, new { limit }).Select(r => r.ToRun()).ToList();
    }

    /// <summary>Pega a próxima pendente já vencida e a marca como em execução.</summary>
    /// <param name="userRetriesOnly">Só as que o usuário acabou de pedir (elas não esperam o intervalo entre envios).</param>
    /// <param name="only">Com a fila parada, as únicas execuções que podem começar.</param>
    public ApplyRun? ClaimNext(DateTime utcNow, bool userRetriesOnly = false, IReadOnlyCollection<long>? only = null)
    {
        long? id;
        var now = Clock.ToIso(utcNow);
        using (var connection = db.Open())
        using (var tx = connection.BeginTransaction())
        {
            // O que o usuário acabou de destravar (respondeu, aprovou, pediu de novo) passa na frente das que só esperavam a vez.
            id = connection.ExecuteScalar<long?>("SELECT id FROM apply_runs WHERE state='pending' AND next_run_at <= @now AND priority >= @least" + (only is null ? "" : " AND id IN @only") + " ORDER BY priority DESC, next_run_at, id LIMIT 1",
                new { now, least = userRetriesOnly ? 1 : 0, only }, tx);
            if (id is null) return null;
            connection.Execute("UPDATE apply_runs SET state='running', attempts=attempts+1, priority=0, updated_at=@now WHERE id=@id", new { id, now }, tx);
            tx.Commit();
        }
        Changed(id);
        return Get(id.Value);
    }

    /// <summary>Quando a próxima pendente vence (para o executor dormir até lá).</summary>
    public DateTime? NextDue(IReadOnlyCollection<long>? only = null)
    {
        using var connection = db.Open();
        var sql = "SELECT MIN(next_run_at) FROM apply_runs WHERE state='pending'" + (only is null ? "" : " AND id IN @only");
        return Clock.TryParse(connection.ExecuteScalar<string?>(sql, new { only }), out var due) ? due : null;
    }

    /// <summary>"Parar esta": continua na fila, mas não começa até você retomar.</summary>
    public bool Park(long id)
    {
        int rows;
        using (var connection = db.Open())
            rows = connection.Execute("UPDATE apply_runs SET next_run_at=@held, priority=0, detail='', updated_at=@now WHERE id=@id AND state='pending'",
                new { id, held = QueuePause.HeldAt, now = Clock.NowIso() });
        if (rows > 0) Changed(id);
        return rows > 0;
    }

    /// <summary>A execução pedida agora pelo usuário: vence já e passa na frente, sem o intervalo entre envios.</summary>
    public bool RunNext(long id)
    {
        int rows;
        using (var connection = db.Open())
            rows = connection.Execute("UPDATE apply_runs SET next_run_at=@now, priority=1, detail='retomada por você', updated_at=@now WHERE id=@id AND state='pending'",
                new { id, now = Clock.NowIso() });
        if (rows > 0) Changed(id);
        return rows > 0;
    }

    /// <summary>Execuções que ficaram "running" (app fechado no meio) voltam para a fila.</summary>
    public int RecoverInterrupted()
    {
        using var connection = db.Open();
        var now = Clock.NowIso();
        return connection.Execute(
            $"UPDATE apply_runs SET state='pending', next_run_at=@now, updated_at=@now, detail='Interrompida (app reiniciado); recomeça do início.' WHERE state IN ('{ApplyStates.Running}','{ApplyStates.NeedsCaptcha}','{ApplyStates.ConfirmSubmit}')",
            new { now });
    }

    public void SetState(long id, string state, string? detail = null, string? url = null, string? domain = null, long? steps = null, string? questionJson = null,
        string? filledJson = null, string? screenshot = null, string? model = null, DateTime? nextRunAt = null)
    {
        var now = Clock.NowIso();
        using (var connection = db.Open())
            connection.Execute(
                """
                UPDATE apply_runs SET state=@state, detail=COALESCE(@detail,detail), url=COALESCE(@url,url), domain=COALESCE(@domain,domain),
                  steps=COALESCE(@steps,steps), question_json=COALESCE(@questionJson,question_json), filled_json=COALESCE(@filledJson,filled_json),
                  screenshot_path=COALESCE(@screenshot,screenshot_path), model=COALESCE(@model,model), next_run_at=COALESCE(@next,next_run_at),
                  updated_at=@now, finished_at=CASE WHEN @final THEN @now ELSE finished_at END
                WHERE id=@id
                """,
                new
                {
                    id, state, detail = detail is null ? null : Text.Take(detail, 600), url, domain, steps, questionJson, filledJson, screenshot, model,
                    next = nextRunAt is { } n ? Clock.ToIso(n) : null, now, final = ApplyStates.Final.Contains(state),
                });
        Changed(id);
    }

    /// <summary>Acrescenta uma linha ao histórico da execução (o mais antigo sai quando passa do limite).</summary>
    public void AppendLog(long id, string line)
    {
        var stamp = DateTime.Now.ToString("HH:mm:ss");
        using (var connection = db.Open())
        {
            var log = connection.ExecuteScalar<string?>("SELECT log FROM apply_runs WHERE id=@id", new { id }) ?? "";
            log = $"{log}{(log.Length > 0 ? "\n" : "")}{stamp} {Text.Take(line.Replace('\n', ' '), 400)}";
            if (log.Length > MaxLogChars) log = log[^MaxLogChars..];
            connection.Execute("UPDATE apply_runs SET log=@log, updated_at=@now WHERE id=@id", new { log, id, now = Clock.NowIso() });
        }
        Changed(id);
    }

    /// <summary>A tentativa não conta no limite de falhas (o que parou não foi um erro da candidatura).</summary>
    public void ForgiveAttempt(long id)
    {
        using var connection = db.Open();
        connection.Execute("UPDATE apply_runs SET attempts_at_retry=attempts_at_retry+1 WHERE id=@id", new { id });
    }

    // ------------------------------------------------------------ ações do usuário

    /// <summary>Volta uma execução em espera (ou que travou) para a fila, para recomeçar agora.</summary>
    /// <param name="byUser">
    /// Pedido do usuário (respondeu, aprovou, "Tentar de novo"): passa na frente da fila, não espera o intervalo entre envios e ganha
    /// de novo as tentativas automáticas.
    /// </param>
    public bool Retry(long id, bool approveSubmit = false, bool byUser = true)
    {
        int rows;
        using (var connection = db.Open())
            rows = connection.Execute(
                $"UPDATE apply_runs SET state='pending', detail=@detail, next_run_at=@now, updated_at=@now, finished_at=NULL, priority=@priority, attempts_at_retry=CASE WHEN @byUser THEN attempts ELSE attempts_at_retry END, submit_approved=CASE WHEN @approve THEN 1 ELSE submit_approved END WHERE id=@id AND state IN ({InList(ApplyStates.Waiting)},'{ApplyStates.Failed}','{ApplyStates.Manual}')",
                // O motivo da parada anterior sai junto: na fila com "precisa de login" parecia que nada tinha mudado.
                new { id, now = Clock.NowIso(), approve = approveSubmit, byUser, priority = byUser ? 1 : 0, detail = byUser ? "pedida de novo por você" : "chegou a sessão do site" });
        if (rows > 0) Changed(id);
        return rows > 0;
    }

    /// <summary>
    /// A fila foi parada com esta execução em andamento. O que já esperava você (pergunta, aprovação) continua esperando; o resto
    /// volta para a fila. A tentativa interrompida não conta no limite de falhas.
    /// </summary>
    public void Hold(long id)
    {
        var state = Get(id)?.State;
        if (state is null || ApplyStates.Final.Contains(state)) return;
        var (next, detail) = state switch
        {
            ApplyStates.Question => (ApplyStates.Question, "fila parada por você; responda quando quiser"),
            ApplyStates.ConfirmSubmit or ApplyStates.AwaitingApproval => (ApplyStates.AwaitingApproval, "fila parada por você; aprove quando quiser"),
            _ => (ApplyStates.Pending, "parada por você; recomeça quando a fila for retomada"),
        };
        using (var connection = db.Open())
            connection.Execute("UPDATE apply_runs SET state=@next, detail=@detail, next_run_at=@now, updated_at=@now, attempts_at_retry=attempts_at_retry+1 WHERE id=@id",
                new { id, next, detail, now = Clock.NowIso() });
        Changed(id);
    }

    public bool Cancel(long id)
    {
        int rows;
        using (var connection = db.Open())
            rows = connection.Execute($"UPDATE apply_runs SET state='cancelled', updated_at=@now, finished_at=@now WHERE id=@id AND state NOT IN ({InList(ApplyStates.Final)})",
                new { id, now = Clock.NowIso() });
        if (rows > 0) Changed(id);
        return rows > 0;
    }

    /// <summary>
    /// Tira de vez das pendências, inclusive o que já voltou para você ("Aplicar manualmente", "Falhou"), que <see cref="Cancel"/> não muda.
    /// </summary>
    public bool Dismiss(long id)
    {
        int rows;
        using (var connection = db.Open())
            rows = connection.Execute(
                $"UPDATE apply_runs SET state='cancelled', updated_at=@now, finished_at=COALESCE(finished_at,@now) WHERE id=@id AND state NOT IN ('{ApplyStates.Submitted}','{ApplyStates.Cancelled}')",
                new { id, now = Clock.NowIso() });
        if (rows > 0) Changed(id);
        return rows > 0;
    }

    /// <summary>Se a resposta a esta pergunta fica salva quando o usuário não decide: as incomuns (<see cref="SensitiveFields.IsOneOff"/>) não.</summary>
    public static bool SaveByDefault(string question) => !SensitiveFields.IsOneOff(question);

    /// <summary>
    /// Entrega as respostas do usuário e devolve a execução à fila. As salvas (reaproveitadas em toda candidatura futura) são as que não estão em
    /// <paramref name="notSaved"/>; sem esse conjunto vale <see cref="SaveByDefault"/>. As não salvas só servem a esta execução.
    /// </summary>
    /// <returns>true = a candidatura estava esperando com a página aberta e continua de onde parou; false = ela recomeça na fila.</returns>
    public bool Answer(long id, IReadOnlyDictionary<string, string> answersByQuestion, IReadOnlySet<string>? notSaved = null)
    {
        bool Keep(string question) => !question.Contains(ApplyAnswers.UnseenQuestion, StringComparison.Ordinal)
            && (notSaved is null ? SaveByDefault(question) : !notSaved.Contains(question));
        foreach (var (question, answer) in answersByQuestion)
            if (answer.Trim().Length > 0 && Keep(question)) SaveUserAnswer(question, answer.Trim());
        if (ApplyRuntime.DeliverAnswers(id, answersByQuestion)) return true;
        // As que não ficam salvas esperam na memória só até esta execução recomeçar e usá-las.
        ApplyRuntime.HoldUnsaved(id, answersByQuestion.Where(a => a.Value.Trim().Length > 0 && !Keep(a.Key)).ToDictionary(a => a.Key, a => a.Value.Trim()));
        Retry(id);
        return false;
    }

    /// <summary>Resposta do usuário a uma pergunta de formulário (<c>ai_answer_cache</c> com provider "user").</summary>
    public void SaveUserAnswer(string question, string answer)
    {
        var norm = NormalizeQuestion(question);
        if (norm.Length == 0) return;
        Upsert(norm, question, answer);
        // Pergunta pessoal (gênero, raça...): a resposta vale para o mesmo assunto em qualquer site, com a redação das opções que ele tiver.
        if (SensitiveFields.PersonalCategory(question) is { } category)
        {
            var general = PersonalKey(category);
            Upsert(NormalizeQuestion(general), general, answer);
        }
    }

    /// <summary>A pergunta de uma resposta pessoal "geral" (vale entre sites): <c>personal:gender</c>.</summary>
    public const string PersonalPrefix = "personal:";
    public static string PersonalKey(string category) => PersonalPrefix + category;

    private void Upsert(string norm, string question, string answer)
    {
        var now = Clock.NowIso();
        using var connection = db.Open();
        connection.Execute(
            """
            INSERT INTO ai_answer_cache(question_norm,question_raw,kind,answer,provider,model,hits,created_at,updated_at)
            VALUES(@norm,@question,'user',@answer,'user','',0,@now,@now)
            ON CONFLICT(question_norm) DO UPDATE SET answer=excluded.answer, question_raw=excluded.question_raw, kind='user', provider='user', updated_at=excluded.updated_at
            """, new { norm, question = Text.Take(question, 1000), answer = Text.Take(answer, 4000), now });
    }

    public List<(long Id, string Question, string Answer)> UserAnswers()
    {
        using var connection = db.Open();
        return connection.Query<(long, string, string)>("SELECT id, question_raw, answer FROM ai_answer_cache WHERE provider='user' ORDER BY updated_at DESC LIMIT 300").ToList();
    }

    /// <summary>Uma resposta salva do usuário, como a tela de respostas salvas a mostra.</summary>
    public sealed record SavedAnswer(long Id, string Question, string Answer, long Hits, string UpdatedAt)
    {
        /// <summary>A resposta "geral" de uma pergunta pessoal (vale em qualquer site), não uma pergunta de formulário.</summary>
        public bool IsGeneral => Question.StartsWith(PersonalPrefix, StringComparison.Ordinal);
    }

    /// <summary>Tudo o que o usuário deixou salvo (a resposta mais recente primeiro).</summary>
    public List<SavedAnswer> SavedAnswers()
    {
        using var connection = db.Open();
        return connection.Query<SavedAnswer>("SELECT id AS Id, question_raw AS Question, answer AS Answer, hits AS Hits, updated_at AS UpdatedAt FROM ai_answer_cache WHERE provider='user' ORDER BY updated_at DESC, id DESC").ToList();
    }

    /// <summary>Apaga uma resposta salva; a pergunta volta a ser feita ao usuário.</summary>
    public bool DeleteSavedAnswer(long id)
    {
        using var connection = db.Open();
        return connection.Execute("DELETE FROM ai_answer_cache WHERE id=@id AND provider='user'", new { id }) > 0;
    }

    /// <summary>Apaga todas as respostas salvas do usuário.</summary>
    public int DeleteAllSavedAnswers()
    {
        using var connection = db.Open();
        return connection.Execute("DELETE FROM ai_answer_cache WHERE provider='user'");
    }

    public static string NormalizeQuestion(string question) => Text.NormalizeText(question).Trim().TrimEnd('?', ':', '*', ' ');

    // ------------------------------------------------------------ limites

    /// <summary>Candidaturas enviadas hoje (horário local), no total e só para o domínio dado.</summary>
    public (int Total, int Domain) SubmittedToday(string domain, DateTime localNow)
    {
        var start = Clock.ToIso(localNow.Date.ToUniversalTime());
        using var connection = db.Open();
        var total = connection.ExecuteScalar<int>("SELECT COUNT(*) FROM apply_runs WHERE state='submitted' AND finished_at >= @start", new { start });
        var same = connection.ExecuteScalar<int>("SELECT COUNT(*) FROM apply_runs WHERE state='submitted' AND finished_at >= @start AND domain=@domain", new { start, domain });
        return (total, same);
    }

    /// <summary>Quando foi enviada a última candidatura (o intervalo mínimo espaça envios; uma que voltou para o usuário não conta).</summary>
    public DateTime? LastFinished()
    {
        using var connection = db.Open();
        return Clock.TryParse(connection.ExecuteScalar<string?>("SELECT MAX(finished_at) FROM apply_runs WHERE state='submitted'"), out var at) ? at : null;
    }

    // ------------------------------------------------------------ resultado

    /// <summary>
    /// Grava o resultado como o contrato do Qpid (reserva + resultado, com <c>automatic=true</c>) e na tabela <c>applications</c>.
    /// Só <c>submitted</c> (mensagem de sucesso observada na página) muda a vaga para "Aplicada".
    /// </summary>
    public void RecordResult(long runId, long jobId, string state, string url, IReadOnlyList<(string Question, string Answer, string Source)> filled, string model)
    {
        var now = Clock.NowIso();
        var attempt = $"odradek-auto-{runId}-{Guid.NewGuid():N}"; // 20 a 80 caracteres, como as reservas do Qpid
        var evidence = state == "submitted" ? "success-message-and-form-finished" : "interrupted";
        var safeUrl = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}" : "";
        var payload = new JsonObject
        {
            ["version"] = 1, ["attempt_id"] = attempt, ["state"] = state, ["evidence"] = evidence, ["url"] = safeUrl, ["automatic"] = true, ["source"] = "odradek-auto",
        };
        using (var connection = db.Open())
        using (var tx = connection.BeginTransaction())
        {
            // Uma reserva ativa do Qpid para a mesma vaga impede outra (índice único); o resultado continua valendo para a vaga.
            connection.Execute(
                "INSERT INTO qpid_application_attempts(attempt_id,job_id,state,payload,created_at) SELECT @attempt,@jobId,@state,@payload,@now WHERE NOT EXISTS (SELECT 1 FROM qpid_application_attempts WHERE job_id=@jobId AND state != 'failed-before-click')",
                new { attempt, jobId, state, payload = payload.ToJsonString(), now }, tx);
            connection.Execute("INSERT INTO qpid_application_results(attempt_id,job_id,state,payload,created_at) VALUES(@attempt,@jobId,@state,@payload,@now)",
                new { attempt, jobId, state, payload = payload.ToJsonString(), now }, tx);
            var resumeId = connection.ExecuteScalar<long?>("SELECT id FROM resumes ORDER BY id LIMIT 1", transaction: tx);
            var letterId = connection.ExecuteScalar<long?>("SELECT id FROM cover_letters WHERE job_id=@jobId", new { jobId }, tx);
            connection.Execute(
                "INSERT INTO applications(job_id,channel,recipient,resume_id,cover_letter_id,status,detail,attempted_at) VALUES(@jobId,'browser',@host,@resumeId,@letterId,@status,@detail,@now)",
                new { jobId, host = uri?.Host ?? "", resumeId, letterId, status = state == "submitted" ? "sent" : "manual", detail = Text.Take($"Candidatura automática ({model}): {state}", 500), now }, tx);
            foreach (var (question, answer, source) in filled)
                connection.Execute("INSERT INTO form_answers(job_id,question,answer,provider,model,created_at) VALUES(@jobId,@question,@answer,@source,@model,@now)",
                    new { jobId, question = Text.Take(question, 1000), answer = Text.Take(answer, 4000), source, model, now }, tx);
            if (state == "submitted")
                connection.Execute("UPDATE jobs SET status='applied', applied_at=COALESCE(applied_at,@now) WHERE id=@jobId", new { now, jobId }, tx);
            tx.Commit();
        }
        db.Bus.Publish(new JobsChanged([jobId]));
    }

    /// <summary>O formulário não aceita o candidato (onde ele mora): a vaga é descartada, com o motivo na anotação.</summary>
    public void MarkIneligible(long jobId, string reason)
    {
        using (var connection = db.Open())
            connection.Execute(
                "UPDATE jobs SET status=CASE WHEN status='applied' THEN status ELSE 'ignored' END, notes=substr('Descartada: ' || @reason || char(10) || notes, 1, 30000) WHERE id=@jobId",
                new { jobId, reason = Text.Take(reason, 300) });
        db.Bus.Publish(new JobsChanged([jobId]));
    }

    /// <summary>A vaga volta para "Vale a pena olhar" com o motivo na anotação, para o usuário se candidatar pela extensão.</summary>
    public void MarkManual(long jobId, string reason)
    {
        using (var connection = db.Open())
            connection.Execute(
                "UPDATE jobs SET status=CASE WHEN status='applied' THEN status ELSE 'worth' END, notes=substr('Aplicar manualmente: ' || @reason || char(10) || notes, 1, 30000) WHERE id=@jobId",
                new { jobId, reason = Text.Take(reason, 300) });
        db.Bus.Publish(new JobsChanged([jobId]));
    }

    // ------------------------------------------------------------ JSON

    public static string QuestionsJson(IEnumerable<OpenQuestion> questions) =>
        new JsonArray(questions.Select(q => (JsonNode?)new JsonObject
        {
            ["id"] = q.ElementId, ["question"] = q.Question, ["options"] = new JsonArray(q.Options.Select(o => (JsonNode?)o).ToArray()), ["required"] = q.Required, ["multiple"] = q.Multiple, ["max_length"] = q.MaxLength,
        }).ToArray()).ToJsonString();

    public static IReadOnlyList<OpenQuestion> ParseQuestions(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (JsonNode.Parse(json) as JsonArray ?? []).OfType<JsonObject>().Select(q => new OpenQuestion(
                Text.PyStr(q["id"]), Text.PyStr(q["question"]),
                (q["options"] as JsonArray ?? []).Select(o => Text.PyStr(o)).Where(o => o.Length > 0).ToList(),
                q["required"] is JsonValue r && r.TryGetValue<bool>(out var required) && required,
                q["multiple"] is JsonValue m && m.TryGetValue<bool>(out var multiple) && multiple,
                q["max_length"] is JsonValue l && l.TryGetValue<int>(out var max) ? max : 0)).ToList();
        }
        catch (JsonException) { return []; }
    }
}
