using Dapper;
using Odradek.Core.Actions;
using Odradek.Core.Data;

namespace Odradek.Core.Tests;

/// <summary>Resumo do dia da Visão geral: dia de Brasília, candidaturas desfeitas e o carimbo de ignorada do gatilho.</summary>
public class DailySummaryTests
{
    // 2026-12-10 15:00 em Brasília (UTC-3).
    private static readonly DateTime Now = new(2026, 12, 10, 18, 0, 0, DateTimeKind.Utc);

    private static void Set(TempDb t, long id, string column, string value)
    {
        using var c = t.Db.Open();
        c.Execute($"UPDATE jobs SET {column}=@value WHERE id=@id", new { value, id });
    }

    [Fact]
    public void Found_uses_the_Brasilia_day()
    {
        using var t = new TempDb();
        t.AddJob(seen: "2026-12-10T12:00:00+00:00");  // hoje
        t.AddJob(seen: "2026-12-11T02:00:00+00:00");  // 23:00 de hoje em Brasília
        t.AddJob(seen: "2026-12-10T02:00:00+00:00");  // 23:00 de ontem em Brasília
        t.AddJob(seen: "2026-12-08T12:00:00+00:00");  // anteontem
        var daily = new PanelQueries(t.Db).Daily(Now);
        Assert.Equal("2026-12-10", daily.Day);
        Assert.Equal(2, daily.Today.Found);
        Assert.Equal(1, daily.Yesterday.Found);
    }

    [Fact]
    public void Applied_counts_only_jobs_still_applied()
    {
        using var t = new TempDb();
        var kept = t.AddJob(status: "applied");
        var undone = t.AddJob(status: "ignored"); // marcada como candidatada e depois ignorada: applied_at fica, mas não conta
        var old = t.AddJob(status: "applied");
        Set(t, kept, "applied_at", "2026-12-10T13:00:00+00:00");
        Set(t, undone, "applied_at", "2026-12-10T13:00:00+00:00");
        Set(t, old, "applied_at", "2026-12-09T13:00:00+00:00");
        var daily = new PanelQueries(t.Db).Daily(Now);
        Assert.Equal(1, daily.Today.Applied);
        Assert.Equal(1, daily.Yesterday.Applied);
    }

    [Fact]
    public void Trigger_stamps_ignored_at_on_every_path_and_only_on_the_change()
    {
        using var t = new TempDb();
        var manual = t.AddJob(status: "worth");
        var triage = t.AddJob(status: "review");
        new JobActions(t.Db).SetStatus(manual, "ignored");
        using (var c = t.Db.Open()) c.Execute("UPDATE jobs SET status='ignored', notes='IA: score 10/100.' WHERE id=@triage", new { triage });
        foreach (var id in new[] { manual, triage })
        {
            var stamp = t.Scalar<string>("SELECT ignored_at FROM jobs WHERE id=@id", new { id });
            Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\+00:00$", stamp);
        }

        // Regravar 'ignored' não muda a data; outro status não carimba.
        Set(t, manual, "ignored_at", "2026-12-01T10:00:00+00:00");
        using (var c = t.Db.Open()) c.Execute("UPDATE jobs SET status='ignored' WHERE id=@manual", new { manual });
        Assert.Equal("2026-12-01T10:00:00+00:00", t.Scalar<string>("SELECT ignored_at FROM jobs WHERE id=@manual", new { manual }));
        var saved = t.AddJob(status: "worth");
        new JobActions(t.Db).SetStatus(saved, "saved");
        Assert.Equal("", t.Scalar<string>("SELECT ignored_at FROM jobs WHERE id=@saved", new { saved }));
    }

    [Fact]
    public void Ignored_counts_by_stamp_and_splits_AI_discards()
    {
        using var t = new TempDb();
        var byAi = t.AddJob(status: "ignored");
        var byUser = t.AddJob(status: "ignored");
        var restored = t.AddJob(status: "worth"); // ignorada hoje e depois restaurada: não conta
        var yesterday = t.AddJob(status: "ignored");
        Set(t, byAi, "ignored_at", "2026-12-10T14:00:00+00:00");
        Set(t, byUser, "ignored_at", "2026-12-10T15:00:00+00:00");
        Set(t, restored, "ignored_at", "2026-12-10T15:00:00+00:00");
        Set(t, yesterday, "ignored_at", "2026-12-09T15:00:00+00:00");
        using (var c = t.Db.Open())
            c.Execute("INSERT INTO ai_decisions(job_id,decided_at,match_score,should_apply,letter_required,reason) VALUES(@byAi,'2026-12-10T14:00:00+00:00',20,0,0,'r')", new { byAi });
        var daily = new PanelQueries(t.Db).Daily(Now);
        Assert.Equal(2, daily.Today.Ignored);
        Assert.Equal(1, daily.Today.IgnoredByAi);
        Assert.Equal(1, daily.Yesterday.Ignored);
    }
}
