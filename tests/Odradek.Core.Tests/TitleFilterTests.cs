using Dapper;
using Odradek.Core.Actions;
using Odradek.Core.Collector;
using Odradek.Core.Data;

namespace Odradek.Core.Tests;

public class TitleFilterTests
{
    [Fact]
    public void Terms_match_whole_words_and_phrases_without_accents_or_case()
    {
        const string list = "pizzaiolo, garçom, corretor de imóveis, vendas";
        Assert.Equal("pizzaiolo", TitleFilter.BlockedTerm("PIZZAIOLO - Belo Horizonte", list));
        Assert.Equal("garcom", TitleFilter.BlockedTerm("Garçom (turno noite)", list));
        Assert.Equal("corretor de imoveis", TitleFilter.BlockedTerm("Corretor de Imóveis Júnior", list));
        Assert.Equal("vendas", TitleFilter.BlockedTerm("Analista de Vendas", list));
        Assert.Equal("", TitleFilter.BlockedTerm("Desenvolvedor VendasSoft", list)); // palavra inteira
        Assert.Equal("", TitleFilter.BlockedTerm("Corretor de seguros", list)); // frase inteira
        Assert.Equal("", TitleFilter.BlockedTerm("Desenvolvedor .NET", ""));
        Assert.Equal("", TitleFilter.BlockedTerm(null, list));
    }

    [Fact]
    public void Terms_accept_commas_semicolons_and_line_breaks_and_ignore_blanks_and_repeats()
    {
        Assert.Equal(["barman", "op de loja"], TitleFilter.Terms(" Barman,, op de loja ;\nBARMAN \r\n"));
    }

    [Fact]
    public void Append_adds_only_new_terms()
    {
        Assert.Equal("barman, pizzaiolo", TitleFilter.Append("barman", "Pizzaiolo"));
        Assert.Equal("barman", TitleFilter.Append("barman", "BARMAN"));
        Assert.Equal("pizzaiolo", TitleFilter.Append("", "pizzaiolo"));
    }

    [Fact]
    public void The_default_list_ships_with_every_term_valid()
    {
        var defaults = Defaults.Settings.Single(s => s.Key == TitleFilter.SettingKey).Value;
        Assert.Contains("pizzaiolo", TitleFilter.Terms(defaults));
        Assert.Equal("", TitleFilter.BlockedTerm("Desenvolvedor Back-end C#", defaults));
        Assert.Equal("", TitleFilter.BlockedTerm("Analista de Suporte Técnico", defaults));
    }

    [Fact]
    public void Queue_ignore_cancels_the_item_and_marks_the_job_without_touching_others()
    {
        using var t = new TempDb();
        var pizza = t.AddJob(status: "review", title: "Pizzaiolo");
        var dev = t.AddJob(status: "review", title: "Desenvolvedor C#");
        var queue = new QueueActions(t.Db);
        var pizzaItem = queue.Enqueue("job_apply", [new("job_id", pizza)], $"apply:{pizza}");
        var devItem = queue.Enqueue("job_apply", [new("job_id", dev)], $"apply:{dev}");

        Assert.Single(queue.ActiveTriageItems("pizza"));
        Assert.Equal(2, queue.ActiveTriageItems().Count);
        Assert.Equal(1, queue.IgnoreBlockedTitles());

        Assert.Equal("cancelled", t.Scalar<string>("SELECT status FROM queue_jobs WHERE id=@pizzaItem", new { pizzaItem }));
        Assert.Equal("Título bloqueado: pizzaiolo.", t.Scalar<string>("SELECT last_error FROM queue_jobs WHERE id=@pizzaItem", new { pizzaItem }));
        Assert.Equal("ignored", t.Scalar<string>("SELECT status FROM jobs WHERE id=@pizza", new { pizza }));
        Assert.Equal("Título bloqueado: pizzaiolo.", t.Scalar<string>("SELECT notes FROM jobs WHERE id=@pizza", new { pizza }));
        Assert.Equal("pending", t.Scalar<string>("SELECT status FROM queue_jobs WHERE id=@devItem", new { devItem }));
        Assert.Equal("review", t.Scalar<string>("SELECT status FROM jobs WHERE id=@dev", new { dev }));
        Assert.Contains(t.Changes, change => change is JobsChanged j && j.Ids.Contains(pizza));
        Assert.Equal(0, queue.IgnoreBlockedTitles()); // idempotente
    }

    [Fact]
    public void Queue_ignore_by_choice_uses_the_given_note_and_skips_running_items()
    {
        using var t = new TempDb();
        var first = t.AddJob(status: "review", title: "Atendente de loja");
        var second = t.AddJob(status: "review", title: "Atendente de loja II");
        var queue = new QueueActions(t.Db);
        var a = queue.Enqueue("job_apply", [new("job_id", first)]);
        var b = queue.Enqueue("job_apply", [new("job_id", second)]);
        using (var c = t.Db.Open()) c.Execute("UPDATE queue_jobs SET status='running' WHERE id=@b", new { b });

        Assert.Equal(1, queue.IgnoreJobs([a, b], _ => "Ignorada manualmente em lote: título contém \"loja\"."));
        Assert.Equal("ignored", t.Scalar<string>("SELECT status FROM jobs WHERE id=@first", new { first }));
        Assert.Equal("review", t.Scalar<string>("SELECT status FROM jobs WHERE id=@second", new { second }));
        Assert.Equal("running", t.Scalar<string>("SELECT status FROM queue_jobs WHERE id=@b", new { b }));
    }

    [Fact]
    public void Saving_a_changed_blocklist_clears_matching_items_from_the_queue_and_says_so()
    {
        using var t = new TempDb();
        var job = t.AddJob(status: "review", title: "Operador de empilhadeira");
        new QueueActions(t.Db).Enqueue("job_apply", [new("job_id", job)]);
        var message = new SettingsActions(t.Db).Save(new Dictionary<string, string> { ["title_blocklist"] = "pizzaiolo, empilhadeira" });
        Assert.Contains("1 vaga(s) da fila ignorada(s) pela lista negra de títulos.", message);
        Assert.Equal("ignored", t.Scalar<string>("SELECT status FROM jobs WHERE id=@job", new { job }));
        // Salvar o mesmo valor de novo não mexe em nada.
        Assert.DoesNotContain("lista negra", new SettingsActions(t.Db).Save(new Dictionary<string, string> { ["title_blocklist"] = "pizzaiolo, empilhadeira" }));
    }

    [Fact]
    public void Indeed_import_drops_a_blocked_title_and_keeps_the_rest()
    {
        using var t = new TempDb();
        var summary = IndeedImport.Run(t.Db, [
            new IndeedCard("aaaaaaaaaaaaaaa1", "Pizzaiolo", "Padaria", "Belo Horizonte, MG", "<p>x</p>", "", "br.indeed.com"),
            new IndeedCard("aaaaaaaaaaaaaaa2", "Desenvolvedor C#", "Acme", "Belo Horizonte, MG", "<p>C#</p>", "", "br.indeed.com"),
        ]);
        Assert.Equal(1, summary.Dropped);
        Assert.Equal(1, summary.Inserted);
        Assert.Equal(1, t.Scalar<int>("SELECT COUNT(*) FROM jobs"));
    }

    [Fact]
    public void Apify_batch_drops_blocked_titles_together_with_the_region_rule()
    {
        var batch = new List<CollectedJob>
        {
            new("s", "1", "Barman", "A", "Brazil", "x", "https://x/1", null),
            new("s", "2", "Backend Dev", "B", "Brazil", "x", "https://x/2", null),
            new("s", "3", "Dev", "C", "Bengaluru, India", "x", "https://x/3", null),
        };
        var (kept, dropped) = ApifyItems.DropExcludedRegion(batch, "barman");
        Assert.Equal(2, dropped);
        Assert.Equal("2", kept.Single().SourceId);
    }
}
