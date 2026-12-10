using Dapper;
using Odradek.Core.Actions;
using Odradek.Core.Data;

namespace Odradek.Core.Tests;

/// <summary>"Aprovar vaga" / "Descartar vaga" na fila de IA: você decide a triagem no lugar da IA, sem chamada nenhuma.</summary>
public class QueueDecideTests
{
    [Fact]
    public void Approving_moves_the_job_to_worth_and_closes_the_item_keeping_the_provisional_reason()
    {
        using var t = new TempDb();
        var job = t.AddJob(status: "review", title: "Junior Golang Developer");
        using (var c = t.Db.Open()) c.Execute("UPDATE jobs SET notes='Descarte provisório de openrouter/openrouter/free (score 89/100): aguardando o gemini confirmar.' WHERE id=@job", new { job });
        var queue = new QueueActions(t.Db);
        var item = queue.Enqueue("job_apply", [new("job_id", job)], $"apply:{job}");
        using (var c = t.Db.Open()) c.Execute("UPDATE queue_jobs SET status='retry_wait', attempts=14 WHERE id=@item", new { item }); // guardado esperando o Gemini

        var message = queue.Decide(item, approve: true);

        Assert.Equal("Vaga aprovada; está em 'Vale a pena olhar': Junior Golang Developer.", message);
        Assert.Equal("worth", t.Scalar<string>("SELECT status FROM jobs WHERE id=@job", new { job }));
        Assert.StartsWith("Aprovada por você na fila (sem IA). Antes: Descarte provisório de openrouter", t.Scalar<string>("SELECT notes FROM jobs WHERE id=@job", new { job }));
        Assert.Equal("succeeded", t.Scalar<string>("SELECT status FROM queue_jobs WHERE id=@item", new { item }));
        Assert.Contains(t.Changes, change => change is JobsChanged j && j.Ids.Contains(job));
        Assert.Null(queue.Decide(item, approve: false)); // já decidido: não muda de novo
        Assert.Equal("worth", t.Scalar<string>("SELECT status FROM jobs WHERE id=@job", new { job }));
    }

    [Fact]
    public void Discarding_ignores_the_job_and_a_running_or_unrelated_item_is_left_alone()
    {
        using var t = new TempDb();
        var job = t.AddJob(status: "new", title: "Backend .NET");
        var busy = t.AddJob(status: "review", title: "Em execução");
        var queue = new QueueActions(t.Db);
        var item = queue.Enqueue("job_apply", [new("job_id", job)]);
        var running = queue.Enqueue("job_apply", [new("job_id", busy)]);
        using (var c = t.Db.Open()) c.Execute("UPDATE queue_jobs SET status='running' WHERE id=@running", new { running });
        var other = queue.Enqueue("resume_analysis", [new("language", "pt")]);

        Assert.Equal("Vaga descartada: Backend .NET.", queue.Decide(item, approve: false));
        Assert.Equal("ignored", t.Scalar<string>("SELECT status FROM jobs WHERE id=@job", new { job }));
        Assert.Equal("Descartada por você na fila (sem IA).", t.Scalar<string>("SELECT notes FROM jobs WHERE id=@job", new { job }));

        Assert.Null(queue.Decide(running, approve: true));
        Assert.Equal("review", t.Scalar<string>("SELECT status FROM jobs WHERE id=@busy", new { busy }));
        Assert.Null(queue.Decide(other, approve: true));
    }

    [Fact]
    public void A_job_that_already_left_triage_is_not_overwritten()
    {
        using var t = new TempDb();
        var job = t.AddJob(status: "applied");
        var queue = new QueueActions(t.Db);
        var item = queue.Enqueue("job_apply", [new("job_id", job)]);
        Assert.Null(queue.Decide(item, approve: false));
        Assert.Equal("applied", t.Scalar<string>("SELECT status FROM jobs WHERE id=@job", new { job }));
        Assert.Equal("pending", t.Scalar<string>("SELECT status FROM queue_jobs WHERE id=@item", new { item }));
    }

    [Fact]
    public void Approving_with_browser_auto_apply_on_queues_the_application()
    {
        using var t = new TempDb();
        new SettingsStore(t.Db).Set("auto_apply_browser", "1");
        var job = t.AddJob(status: "review", title: "Desenvolvedor .NET");
        var queue = new QueueActions(t.Db);
        var item = queue.Enqueue("job_apply", [new("job_id", job)]);
        Assert.Equal("Vaga aprovada e enviada para a candidatura automática: Desenvolvedor .NET.", queue.Decide(item, approve: true));
        Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM apply_runs WHERE job_id=@job AND state='pending'", new { job }));
    }
}
