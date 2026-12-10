using Dapper;
using Odradek.Core.Collector;

namespace Odradek.Core.Tests;

/// <summary>
/// A mesma vaga repostada (outro ID do LinkedIn), copiada em outro site ou trazida pelo Apify com outro local não é gravada de novo,
/// então não gasta outra triagem da IA nem gera outra candidatura (a Virtustant recebeu três candidaturas para a mesma vaga).
/// </summary>
public class SameJobTests
{
    private static readonly string Text = string.Join(" ", Enumerable.Range(0, 80).Select(i => $"palavra{i}")) +
        " We build solar energy software with C# and React, remote from Brazil.";

    private static CollectedJob Job(string url, string title = "Software Developer – Solar Energy", string company = "Virtustant",
        string location = "Brasil", string? description = null, string sourceId = "") =>
        new("LinkedIn:Recomendadas", sourceId, title, company, location, description ?? $"<p>{Text}</p>", url, null);

    [Fact]
    public void A_linkedin_repost_with_a_new_id_is_not_saved_again_and_its_id_becomes_known()
    {
        using var t = new TempDb();
        var first = JobStore.Insert(t.Db, Job("https://www.linkedin.com/jobs/view/4493041088/", sourceId: "4493041088"));
        Assert.NotNull(first);
        Assert.Null(JobStore.Insert(t.Db, Job("https://www.linkedin.com/jobs/view/4494553507/", sourceId: "4494553507")));
        // O Apify traz o mesmo anúncio com "Brazil", travessão diferente e HTML diferente.
        Assert.Null(JobStore.Insert(t.Db, Job("https://br.linkedin.com/jobs/view/software-developer-solar-e-4500000001",
            title: "Software Developer - Solar Energy", location: "Brazil", description: $"<div><b>{Text}</b></div>")));
        using var c = t.Db.Open();
        Assert.Equal(1, c.ExecuteScalar<int>("SELECT count(*) FROM jobs"));
        Assert.Contains("4494553507", LinkedInImport.KnownIds(t.Db)); // a importação não lê essa página de novo
    }

    [Fact]
    public void The_same_title_at_the_same_company_with_another_text_is_another_job()
    {
        using var t = new TempDb();
        Assert.NotNull(JobStore.Insert(t.Db, Job("https://www.linkedin.com/jobs/view/1/")));
        var other = string.Join(" ", Enumerable.Range(0, 80).Select(i => $"outra{i}"));
        Assert.NotNull(JobStore.Insert(t.Db, Job("https://www.linkedin.com/jobs/view/2/", description: other)));
    }

    [Fact]
    public void A_shared_company_text_does_not_merge_different_roles()
    {
        using var t = new TempDb();
        Assert.NotNull(JobStore.Insert(t.Db, Job("https://remotive.com/1", title: "Senior React Full-stack Developer", company: "Lemon.io")));
        Assert.NotNull(JobStore.Insert(t.Db, Job("https://remotive.com/2", title: "Senior Magento Developer", company: "Lemon.io")));
    }

    [Fact]
    public void Short_texts_only_match_in_the_same_place()
    {
        Assert.True(JobStore.SameText("Dev C#", "Dev C#", "São Paulo", "Sao Paulo"));
        Assert.False(JobStore.SameText("Dev C#", "Dev C#", "São Paulo", "Recife"));
        Assert.False(JobStore.SameText("Dev C# pleno", "Dev C# sênior", "São Paulo", "São Paulo"));
    }

    [Fact]
    public void Company_and_title_are_compared_without_case_accents_or_punctuation()
    {
        Assert.Equal(JobStore.SameKey("Lemon.io", "Estágio em TI"), JobStore.SameKey("lemon io", "estagio em ti"));
        Assert.Equal("", JobStore.SameKey("", "Dev"));
    }
}
