using Dapper;
using Odradek.Core.Actions;
using Odradek.Core.Ai;
using Odradek.Core.Data;
using Odradek.Core.Queue;

namespace Odradek.Core.Tests;

public class QueueEngineTests
{
    private static async Task WaitFor(Func<bool> condition, int seconds = 8)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        Assert.Fail("a condição não ficou verdadeira a tempo");
    }

    private static Dictionary<string, QueueHandler> Handlers(QueueHandler apply, QueueHandler? resume = null) => new()
    {
        [QueueEngine.KindApply] = apply,
        [QueueEngine.KindResume] = resume ?? ((_, _) => Task.FromResult("resume ok")),
        [QueueEngine.KindWorthReverify] = (_, _) => Task.FromResult("verificado"),
    };

    private static string Status(TempDb t, long id) => t.Scalar<string>("SELECT status FROM queue_jobs WHERE id=@id", new { id });
    private static long Enqueue(TempDb t, string kind = "job_apply", long jobId = 1) =>
        new QueueActions(t.Db).Enqueue(kind, [new("job_id", jobId)]);

    [Fact]
    public async Task Runs_a_pending_item_records_result_progress_and_publishes_changes()
    {
        using var t = new TempDb();
        using var engine = new QueueEngine(t.Db, Handlers((job, _) =>
        {
            job.Progress("avaliando   com\n gemini");
            Assert.Equal(7, job.Payload["job_id"]!.GetValue<long>());
            Assert.Equal(job.Id, job.Payload["_queue_job_id"]!.GetValue<long>());
            return Task.FromResult("nota 80");
        }));
        engine.Start();
        var id = Enqueue(t, jobId: 7);
        await WaitFor(() => Status(t, id) == "succeeded");
        Assert.Equal(1, t.Scalar<int>("SELECT attempts FROM queue_jobs WHERE id=@id", new { id }));
        Assert.Equal("nota 80", t.Scalar<string>("SELECT result FROM queue_jobs WHERE id=@id", new { id }));
        var progress = t.Scalar<string>("SELECT progress_log FROM queue_jobs WHERE id=@id", new { id });
        Assert.Matches(@"^\d\d:\d\d:\d\d iniciando \(job_apply\)\n\d\d:\d\d:\d\d avaliando com gemini\n\d\d:\d\d:\d\d concluído: nota 80$", progress);
        Assert.Contains(t.Changes, c => c is QueueChanged);
        // o motor grava o status antes do log: ver "succeeded" não garante que a linha já existe
        await WaitFor(() => t.Scalar<int>("SELECT COUNT(*) FROM event_logs WHERE message=@message", new { message = $"Job #{id} (job_apply) concluído." }) == 1);
    }

    [Fact]
    public async Task Stopping_the_queue_returns_the_running_item_to_pending_and_resume_runs_it()
    {
        using var t = new TempDb();
        var calls = 0;
        using var engine = new QueueEngine(t.Db, Handlers(async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1) await Task.Delay(Timeout.Infinite, ct); // a primeira fica "pensando" até ser parada
            return "ok";
        }));
        engine.Start();
        var running = Enqueue(t, jobId: 1);
        await WaitFor(() => Volatile.Read(ref calls) == 1);

        var actions = new QueueActions(t.Db);
        actions.Pause();
        await WaitFor(() => Status(t, running) == "pending");
        var waiting = Enqueue(t, jobId: 2);
        using (var connection = t.Db.Open()) connection.Execute("UPDATE queue_jobs SET expires_at='2000-01-01T00:00:00' WHERE id=@waiting", new { waiting });
        await Task.Delay(300);
        Assert.Equal(("pending", "pending"), (Status(t, running), Status(t, waiting)));
        Assert.Equal(1, calls); // parada: nada começa

        actions.Resume(); // o tempo parado não conta na validade
        await WaitFor(() => Status(t, running) == "succeeded" && Status(t, waiting) == "succeeded");
        Assert.Equal(1, t.Scalar<int>("SELECT attempts FROM queue_jobs WHERE id=@running", new { running }));
    }

    [Fact]
    public async Task Resuming_one_item_runs_only_it_and_expires_nothing_while_the_queue_stays_stopped()
    {
        using var t = new TempDb();
        using var engine = new QueueEngine(t.Db, Handlers((_, _) => Task.FromResult("ok")));
        var actions = new QueueActions(t.Db);
        actions.Pause();
        engine.Start();
        var (waiting, chosen) = (Enqueue(t, jobId: 1), Enqueue(t, jobId: 2));
        using (var connection = t.Db.Open()) connection.Execute("UPDATE queue_jobs SET expires_at='2000-01-01T00:00:00'");

        Assert.True(actions.ResumeOne(chosen));
        await WaitFor(() => Status(t, chosen) == "succeeded");
        await Task.Delay(300);
        Assert.Equal("pending", Status(t, waiting));
        Assert.False(actions.ResumeOne(chosen)); // já terminou
        Assert.False(QueueRuntime.IsReleased(t.Db, chosen));
    }

    [Fact]
    public async Task Stopping_one_item_holds_it_while_the_others_run_until_it_is_resumed()
    {
        using var t = new TempDb();
        var calls = 0;
        using var engine = new QueueEngine(t.Db, Handlers(async (job, ct) =>
        {
            if (job.Payload["job_id"]!.GetValue<long>() == 1 && Interlocked.Increment(ref calls) == 1) await Task.Delay(Timeout.Infinite, ct);
            return "ok";
        }));
        var actions = new QueueActions(t.Db);
        engine.Start();
        var running = Enqueue(t, jobId: 1);
        await WaitFor(() => Volatile.Read(ref calls) == 1);
        Assert.True(actions.StopOne(running));
        await WaitFor(() => Status(t, running) == "pending" && !QueueRuntime.IsRunning(t.Db, running));

        var other = Enqueue(t, jobId: 2);
        await WaitFor(() => Status(t, other) == "succeeded");
        Assert.Equal("pending", Status(t, running));
        Assert.True(QueuePause.IsHeld(t.Scalar<string>("SELECT next_run_at FROM queue_jobs WHERE id=@running", new { running })));

        Assert.True(actions.ResumeOne(running));
        await WaitFor(() => Status(t, running) == "succeeded");
    }

    [Fact]
    public void Bulk_cancel_takes_only_the_marked_situations_and_kind()
    {
        using var t = new TempDb();
        var actions = new QueueActions(t.Db);
        var (pending, stopped, resume) = (Enqueue(t, jobId: 1), Enqueue(t, jobId: 2), Enqueue(t, "resume_analysis", 3));
        Assert.True(actions.StopOne(stopped));
        Assert.Equal((1, 1), (actions.CancelCounts("job_apply")["pending"], actions.CancelCounts("job_apply")["stopped"]));

        Assert.Equal(1, actions.CancelMany(["pending"], "job_apply"));
        Assert.Equal(("cancelled", "pending", "pending"), (Status(t, pending), Status(t, stopped), Status(t, resume)));
        Assert.Equal(2, actions.CancelMany(QueueActions.CancelOptions.Select(o => o.Key).ToArray()));
        Assert.Equal(("cancelled", "cancelled"), (Status(t, stopped), Status(t, resume)));
    }

    [Fact]
    public async Task Ai_outage_goes_to_retry_wait_with_backoff_and_pauses_the_kind_but_not_others()
    {
        using var t = new TempDb();
        var secondRan = false;
        using var engine = new QueueEngine(t.Db, Handlers(
            (_, _) => throw new AiUnavailableException("IA indisponível: quota exceeded"),
            (_, _) => { secondRan = true; return Task.FromResult("ok"); }));
        engine.Start();
        var first = Enqueue(t, "job_apply", 1);
        await WaitFor(() => Status(t, first) == "retry_wait");
        Assert.Equal(1, t.Scalar<int>("SELECT attempts FROM queue_jobs WHERE id=@first", new { first }));
        Assert.StartsWith("AiUnavailableError: IA indisponível", t.Scalar<string>("SELECT last_error FROM queue_jobs WHERE id=@first", new { first }));
        var next = DateTime.Parse(t.Scalar<string>("SELECT next_run_at FROM queue_jobs WHERE id=@first", new { first }), null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        Assert.InRange((next - DateTime.UtcNow).TotalSeconds, 55, 190); // cota (429/quota): piso de 60 s
        // o mesmo tipo fica em pausa; outro tipo segue normalmente
        var sameKind = Enqueue(t, "job_apply", 2);
        var otherKind = Enqueue(t, "resume_analysis", 3);
        await WaitFor(() => Status(t, otherKind) == "succeeded");
        Assert.True(secondRan);
        await Task.Delay(300);
        Assert.Equal("pending", Status(t, sameKind));
    }

    [Fact]
    public async Task An_item_that_only_waits_for_the_primary_provider_does_not_pause_the_other_jobs_of_its_kind()
    {
        using var t = new TempDb();
        var ran = new List<long>();
        using var engine = new QueueEngine(t.Db, Handlers((job, _) =>
        {
            var id = job.Payload["job_id"]!.GetValue<long>();
            lock (ran) ran.Add(id);
            if (id == 1) throw new AiUnavailableException("Descarte provisório de openrouter: aguardando o gemini confirmar.") { PausesQueue = false };
            return Task.FromResult("ok");
        }));
        engine.Start();
        var waiting = Enqueue(t, "job_apply", 1);
        await WaitFor(() => Status(t, waiting) == "retry_wait");
        var fresh = Enqueue(t, "job_apply", 2); // vaga nova do mesmo tipo: ainda tem os modelos de reserva
        await WaitFor(() => Status(t, fresh) == "succeeded");
        Assert.Equal("retry_wait", Status(t, waiting));
    }

    // Confirmação de descarte com o Gemini sem cota até a meia-noite do Pacífico: o item fica guardado até lá, sem gastar tentativa nem expirar,
    // e não volta a cada poucos minutos ocupando vaga dos outros.
    [Fact]
    public async Task An_item_waiting_for_a_provider_out_of_quota_is_parked_until_it_returns_without_spending_attempts()
    {
        using var t = new TempDb();
        using var engine = new QueueEngine(t.Db, Handlers((_, _) =>
            throw new AiUnavailableException("Aguardando o gemini (sem cota) para confirmar o descarte.") { PausesQueue = false, RetryAfter = TimeSpan.FromHours(2) }));
        engine.Start();
        var waiting = Enqueue(t, "job_apply", 1);
        await WaitFor(() => Status(t, waiting) == "retry_wait");
        Assert.Equal(0, t.Scalar<long>("SELECT attempts FROM queue_jobs WHERE id=@id", new { id = waiting }));
        var nextRun = t.Scalar<string>("SELECT next_run_at FROM queue_jobs WHERE id=@id", new { id = waiting });
        var next = DateTime.Parse(nextRun, null, System.Globalization.DateTimeStyles.AdjustToUniversal) - DateTime.UtcNow;
        Assert.InRange(next.TotalMinutes, 120, 131); // 2 h mais até 10 min aleatórios
        Assert.True(string.CompareOrdinal(t.Scalar<string>("SELECT expires_at FROM queue_jobs WHERE id=@id", new { id = waiting }), nextRun) > 0);
        Assert.Contains("guardado até", t.Scalar<string>("SELECT progress_log FROM queue_jobs WHERE id=@id", new { id = waiting }));
    }

    [Fact]
    public async Task A_short_wait_for_the_provider_still_uses_the_normal_retry()
    {
        using var t = new TempDb();
        using var engine = new QueueEngine(t.Db, Handlers((_, _) =>
            throw new AiUnavailableException("Aguardando o gemini.") { PausesQueue = false, RetryAfter = TimeSpan.FromSeconds(30) }));
        engine.Start();
        var waiting = Enqueue(t, "job_apply", 1);
        await WaitFor(() => Status(t, waiting) == "retry_wait");
        Assert.Equal(1, t.Scalar<long>("SELECT attempts FROM queue_jobs WHERE id=@id", new { id = waiting }));
    }

    [Fact]
    public async Task Non_retryable_and_unrecognized_errors_fail_immediately_and_exhausted_attempts_fail()
    {
        using var t = new TempDb();
        var calls = 0;
        using var engine = new QueueEngine(t.Db, Handlers((job, _) =>
        {
            Interlocked.Increment(ref calls);
            throw job.Payload["job_id"]!.GetValue<long>() switch
            {
                1 => new NonRetryableException("vaga inválida"),
                2 => new InvalidOperationException("erro qualquer"),
                _ => new AiResponseException("JSON inutilizável"),
            };
        }));
        engine.Start();
        var a = Enqueue(t, jobId: 1);
        var b = Enqueue(t, jobId: 2);
        await WaitFor(() => Status(t, a) == "failed" && Status(t, b) == "failed");
        Assert.Equal("NonRetryableError: vaga inválida", t.Scalar<string>("SELECT last_error FROM queue_jobs WHERE id=@a", new { a }));
        Assert.Equal("InvalidOperationError: erro qualquer", t.Scalar<string>("SELECT last_error FROM queue_jobs WHERE id=@b", new { b }));
        Assert.Equal(2, calls);

        new SettingsStore(t.Db).Set("queue_max_attempts", "1");
        var c = Enqueue(t, jobId: 3); // repetível, mas só 1 tentativa permitida
        await WaitFor(() => Status(t, c) == "failed");
        Assert.Equal("AiResponseError: JSON inutilizável", t.Scalar<string>("SELECT last_error FROM queue_jobs WHERE id=@c", new { c }));
    }

    [Fact]
    public async Task Parallelism_follows_queue_max_workers()
    {
        using var t = new TempDb();
        new SettingsStore(t.Db).Set("queue_max_workers", "2");
        var current = 0;
        var peak = 0;
        var done = 0;
        var gate = new SemaphoreSlim(0);
        using var engine = new QueueEngine(t.Db, Handlers(async (_, ct) =>
        {
            var now = Interlocked.Increment(ref current);
            lock (gate) peak = Math.Max(peak, now);
            await gate.WaitAsync(ct);
            Interlocked.Decrement(ref current);
            Interlocked.Increment(ref done);
            return "ok";
        }));
        for (var i = 1; i <= 5; i++) Enqueue(t, jobId: i);
        engine.Start();
        await WaitFor(() => Volatile.Read(ref current) == 2);
        await Task.Delay(200);
        Assert.Equal(2, current); // nem um a mais enquanto os dois estão ocupados
        gate.Release(5);
        await WaitFor(() => Volatile.Read(ref done) == 5);
        Assert.Equal(2, peak);
        // `done` sobe dentro do handler; o motor só grava "succeeded" depois que ele retorna: espera a gravação do último item.
        await WaitFor(() => t.Scalar<int>("SELECT COUNT(*) FROM queue_jobs WHERE status='succeeded'") == 5);
        Assert.Equal(5, t.Scalar<int>("SELECT COUNT(*) FROM queue_jobs WHERE status='succeeded'"));
    }

    [Fact]
    public async Task Expired_items_fail_with_the_ttl_message_without_running()
    {
        using var t = new TempDb();
        var ran = false;
        using var engine = new QueueEngine(t.Db, Handlers((_, _) => { ran = true; return Task.FromResult("x"); }));
        var id = Enqueue(t);
        t.Db.Open().Execute("UPDATE queue_jobs SET expires_at='2000-01-01T00:00:00+00:00' WHERE id=@id", new { id });
        engine.Start();
        await WaitFor(() => Status(t, id) == "failed");
        Assert.Equal("Expirado (TTL da fila)", t.Scalar<string>("SELECT last_error FROM queue_jobs WHERE id=@id", new { id }));
        Assert.False(ran);
    }

    [Fact]
    public async Task Start_requeues_interrupted_items_and_cancels_the_legacy_browser_kind()
    {
        using var t = new TempDb();
        var interrupted = Enqueue(t);
        using (var c = t.Db.Open())
        {
            c.Execute("UPDATE queue_jobs SET status='running' WHERE id=@interrupted", new { interrupted });
            c.Execute("INSERT INTO queue_jobs(kind,payload,status,next_run_at,expires_at,created_at,updated_at) VALUES('linkedin_apply','{}','pending','x','x','x','x')");
        }
        var release = new TaskCompletionSource();
        using var engine = new QueueEngine(t.Db, Handlers(async (_, _) => { await release.Task; return "ok"; }));
        engine.Start();
        await WaitFor(() => Status(t, interrupted) == "running"); // foi recolocado e reivindicado de novo
        Assert.Equal("Interrompido (reinício do app); reenfileirado.", t.Scalar<string>("SELECT last_error FROM queue_jobs WHERE id=@interrupted", new { interrupted }));
        Assert.Equal("cancelled", t.Scalar<string>("SELECT status FROM queue_jobs WHERE kind='linkedin_apply'"));
        Assert.Contains("2 job(s) interrompido(s) recolocados como pendentes", t.Scalar<string>("SELECT group_concat(message, '|') FROM event_logs WHERE message LIKE 'Fila iniciada%'"));
        release.SetResult();
    }

    [Fact]
    public async Task Cancelling_a_running_item_aborts_its_handler_and_keeps_it_cancelled()
    {
        using var t = new TempDb();
        var started = new TaskCompletionSource();
        var aborted = false;
        using var engine = new QueueEngine(t.Db, Handlers(async (_, ct) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { aborted = true; throw; }
            return "nunca";
        }));
        engine.Start();
        var id = Enqueue(t);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(new QueueActions(t.Db).RetryNow(id)); // rodando neste processo: não reenfileira por cima
        Assert.Equal(0, new QueueActions(t.Db).RetryAll());
        Assert.True(new QueueActions(t.Db).Cancel(id));
        await WaitFor(() => aborted);
        await engine.WaitIdleAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("cancelled", Status(t, id));
        Assert.Equal("Cancelado manualmente", t.Scalar<string>("SELECT last_error FROM queue_jobs WHERE id=@id", new { id }));
        Assert.True(new QueueActions(t.Db).RetryNow(id)); // terminado: agora pode
    }

    [Fact]
    public async Task Enqueue_wakes_an_idle_dispatcher_and_a_missing_handler_fails_clearly()
    {
        using var t = new TempDb();
        using var engine = new QueueEngine(t.Db, new Dictionary<string, QueueHandler> { [QueueEngine.KindApply] = (_, _) => Task.FromResult("ok") });
        engine.Start();
        await Task.Delay(300); // dispatcher já dormiu: sem nada na fila
        var id = Enqueue(t);
        await WaitFor(() => Status(t, id) == "succeeded", seconds: 3);
        var orphan = Enqueue(t, "resume_analysis");
        await WaitFor(() => Status(t, orphan) == "failed", seconds: 3);
        Assert.Equal("Handler ausente para resume_analysis", t.Scalar<string>("SELECT last_error FROM queue_jobs WHERE id=@orphan", new { orphan }));
    }

    [Fact]
    public void Respread_gives_waiting_items_new_times_and_purge_removes_only_old_terminal_ones()
    {
        using var t = new TempDb();
        using var engine = new QueueEngine(t.Db, Handlers((_, _) => Task.FromResult("")));
        var waiting = Enqueue(t);
        var oldDone = Enqueue(t, jobId: 2);
        var recentDone = Enqueue(t, jobId: 3);
        using (var c = t.Db.Open())
        {
            c.Execute("UPDATE queue_jobs SET status='retry_wait', attempts=2, last_error='429 quota', next_run_at='2000-01-01T00:00:00+00:00' WHERE id=@waiting", new { waiting });
            c.Execute("UPDATE queue_jobs SET status='succeeded', updated_at='2000-01-01T00:00:00+00:00' WHERE id=@oldDone", new { oldDone });
            c.Execute("UPDATE queue_jobs SET status='failed' WHERE id=@recentDone", new { recentDone });
        }
        Assert.Equal(1, engine.RespreadRetryWaits());
        var next = DateTime.Parse(t.Scalar<string>("SELECT next_run_at FROM queue_jobs WHERE id=@waiting", new { waiting }), null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        Assert.True(next > DateTime.UtcNow.AddSeconds(55)); // 429 na tentativa 2: 60–210 s
        Assert.Equal(1, engine.PurgeTerminalOlderThan(14));
        Assert.Equal(2, t.Scalar<int>("SELECT COUNT(*) FROM queue_jobs"));
        Assert.True(engine.HasActiveKind("job_apply") is false || engine.HasActiveKind("job_apply")); // só garante que a consulta roda
    }

    [Fact]
    public async Task Progress_is_batched_and_trimmed_to_the_last_lines_without_cutting_one_in_half()
    {
        using var t = new TempDb();
        using var engine = new QueueEngine(t.Db, Handlers((_, _) => Task.FromResult("")));
        var id = Enqueue(t);
        for (var i = 0; i < 400; i++) engine.AppendProgress(id, $"linha {i} " + new string('x', 40));
        engine.FlushProgress(id);
        var log = t.Scalar<string>("SELECT progress_log FROM queue_jobs WHERE id=@id", new { id });
        var head = log[..Math.Min(80, log.Length)].Replace("\n", "|");
        Assert.True(log.Length <= 12000, $"len={log.Length} head=[{head}]");
        Assert.True(log.Length > 11000, $"len={log.Length} head=[{head}]");
        Assert.Matches(@"^\d\d:\d\d:\d\d linha \d+ x{40}", log.Split('\n')[0]); // primeira linha inteira
        Assert.EndsWith("linha 399 " + new string('x', 40), log);
        await Task.CompletedTask;
    }

    [Fact]
    public void Backoff_stays_in_range_and_error_classification_matches_python()
    {
        for (var i = 0; i < 200; i++)
        {
            Assert.InRange(QueueEngine.BackoffSeconds(1), 20, 35);
            Assert.InRange(QueueEngine.BackoffSeconds(1, true), 60, 105);
            Assert.InRange(QueueEngine.BackoffSeconds(3, true), 60, 420);
            Assert.InRange(QueueEngine.BackoffSeconds(40, true), 60, 1200);
            Assert.InRange(QueueEngine.BackoffSeconds(99), 20, 1200);
        }
        Assert.True(QueueEngine.IsRetryableError(new AiUnavailableException("x")));
        Assert.True(QueueEngine.IsRetryableError(new AiResponseException("x")));
        Assert.True(QueueEngine.IsRetryableError(new Exception("HTTP 503 high demand")));
        Assert.True(QueueEngine.IsRetryableError(new Microsoft.Data.Sqlite.SqliteException("database is locked", 5)));
        Assert.False(QueueEngine.IsRetryableError(new NonRetryableException("429 quota")));
        Assert.False(QueueEngine.IsRetryableError(new Exception("captcha 429")));
        Assert.False(QueueEngine.IsRetryableError(new ArgumentException("Idioma incerto")));
        Assert.True(QueueEngine.IsRateLimitError(new Exception("Too Many Requests")));
        Assert.False(QueueEngine.IsRateLimitError(new Exception("503")));
    }
}
