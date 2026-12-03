using Odradek.Core.Data;

namespace Odradek.Core.Tests;

/// <summary>A lista de vagas do painel: um status, ou todos de uma vez.</summary>
public class JobListTests
{
    [Fact]
    public void The_all_option_lists_every_status_and_still_honours_the_other_filters()
    {
        using var t = new TempDb();
        var worth = t.AddJob("worth", score: 90);
        var applied = t.AddJob("applied", score: 40);
        var ignored = t.AddJob("ignored", seen: "2026-10-01T12:00:00+00:00");
        var queries = new PanelQueries(t.Db);

        var all = queries.Jobs(1, 50, PanelQueries.AllStatuses);
        Assert.Equal(3, all.Total);
        Assert.Equal(new HashSet<long> { worth, applied, ignored }, all.Items.Select(j => j.Id).ToHashSet());
        Assert.Equal(["worth", "applied", "ignored"], all.Items.OrderBy(j => new[] { worth, applied, ignored }.ToList().IndexOf(j.Id)).Select(j => j.Status)); // cada vaga mantém o próprio status
        Assert.Equal(PanelQueries.AllStatuses, all.Filters.Status);

        Assert.Equal([worth], queries.Jobs(1, 50, PanelQueries.AllStatuses, minMatch: 80).Items.Select(j => j.Id)); // nota mínima
        Assert.Equal([ignored], queries.Jobs(1, 50, PanelQueries.AllStatuses, dateTo: "2026-10-31").Items.Select(j => j.Id)); // intervalo de datas
        Assert.Equal(1, queries.Jobs(1, 50, "applied").Total); // um status específico continua filtrando
        Assert.Equal(1, queries.Jobs(1, 50, "não existe").Total); // inválido continua caindo em "Vale a pena olhar"
    }

    [Fact]
    public void Text_search_matches_every_word_across_title_company_and_location()
    {
        using var t = new TempDb();
        var dotnet = t.AddJob("worth", title: "Senior .NET Developer", location: "Lisbon, Portugal");
        var java = t.AddJob("worth", title: "Java Developer", location: "Remote - Brazil");
        var applied = t.AddJob("applied", title: "Senior .NET Developer");
        var queries = new PanelQueries(t.Db);

        Assert.Equal([dotnet], queries.Jobs(1, 50, "worth", q: "lisbon").Items.Select(j => j.Id)); // local, sem diferenciar maiúsculas
        Assert.Equal(2, queries.Jobs(1, 50, "worth", q: "ACME developer").Total); // empresa + título: todas as palavras
        Assert.Equal([java], queries.Jobs(1, 50, "worth", q: "java brazil").Items.Select(j => j.Id));
        Assert.Equal(0, queries.Jobs(1, 50, "worth", q: "java lisbon").Total); // uma palavra que não casa elimina a vaga
        Assert.Equal(0, queries.Jobs(1, 50, "worth", q: "100%").Total); // % e _ valem como texto, não como curinga
        Assert.Equal([applied], queries.Jobs(1, 50, "applied", q: "senior").Items.Select(j => j.Id)); // continua respeitando o status
        Assert.Equal("java brazil", queries.Jobs(1, 50, "worth", q: "  Java   BRAZIL ").Filters.Query);
    }
}
