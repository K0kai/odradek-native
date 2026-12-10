using System.Text.Json.Nodes;
using Odradek.Core.Candidate;
using Odradek.Core.Engines;

namespace Odradek.Core.Tests;

public class DossierMergeTests
{
    private static JsonObject Analysis(string json) => (JsonObject)JsonNode.Parse(json)!;

    private const string English = """
        {"headline":"Full-stack developer","professional_profile":"Full-stack developer with PHP and Laravel experience.",
         "experience":[{"role":"Web intern","employer":"Codificar Sistemas","period":"2026-07 – 2026-12",
           "responsibilities":["Upgraded the backend from Laravel 8 to 13 and PHP 8.3.","Fixed a critical file upload flaw.","Handled 300 items per batch, cutting two to three days of manual work to one."]}],
         "technical_skills":["PHP","Laravel","C#"],"tools":["Docker"],"projects":["Odradek: C#, Avalonia"],"languages":["English fluent"]}
        """;

    private const string Portuguese = """
        {"headline":"Desenvolvedor full stack","professional_profile":"Desenvolvedor full stack com PHP e Laravel.",
         "experience":[{"role":"Estagiário","employer":"Codificar Sistemas","period":"2026-07 – 2026-12",
           "responsibilities":["Upgrade do backend de Laravel 8 para 13 e PHP 8.3","Correção de falha crítica de upload"]}],
         "technical_skills":["PHP","Laravel"],"tools":["Docker"],"projects":["Odradek"],"languages":["Inglês fluente"]}
        """;

    [Fact]
    public void The_fuller_resume_leads_and_a_translated_copy_adds_nothing()
    {
        var merged = DossierMerge.Compose(Analysis(Portuguese), "pt", Analysis(English), "en");
        Assert.Equal("en", merged.PrimaryLanguage);
        Assert.Contains("300 items per batch", merged.Primary);
        Assert.Equal("", merged.Addendum);
        // a ordem dos argumentos não muda o resultado
        var swapped = DossierMerge.Compose(Analysis(English), "en", Analysis(Portuguese), "pt");
        Assert.Equal(("en", ""), (swapped.PrimaryLanguage, swapped.Addendum));
    }

    [Fact]
    public void A_fact_only_the_other_resume_has_is_kept_in_the_addendum()
    {
        var richerPortuguese = Analysis(Portuguese);
        ((JsonArray)richerPortuguese["experience"]![0]!["responsibilities"]!).Add("Reduziu o tempo de deploy de 40 para 12 minutos com pipeline em GitHub Actions");
        ((JsonArray)richerPortuguese["technical_skills"]!).Add("Kotlin");
        var merged = DossierMerge.Compose(richerPortuguese, "pt", Analysis(English), "en");
        Assert.Contains("40 para 12 minutos", merged.Addendum);
        Assert.Contains("Kotlin", merged.Addendum);
        Assert.DoesNotContain("Laravel 8 para 13", merged.Addendum); // o que o outro já diz não volta
    }

    [Fact]
    public void A_role_that_exists_in_only_one_resume_is_kept_whole()
    {
        var other = Analysis(Portuguese);
        ((JsonArray)other["experience"]!).Add(JsonNode.Parse("""{"role":"Analista","employer":"Archer Logistics","period":"2024-11 – 2026-02","responsibilities":["Automatizou a gestão de contêineres"]}"""));
        var merged = DossierMerge.Compose(other, "pt", Analysis(English), "en");
        Assert.Contains("Archer Logistics", merged.Addendum);
        Assert.Contains("Automatizou a gestão de contêineres", merged.Addendum);
    }

    [Fact]
    public void Prose_without_any_language_neutral_term_is_kept_unless_the_main_resume_has_at_least_as_many_items()
    {
        var other = Analysis(Portuguese);
        var fewer = Analysis(English);
        ((JsonArray)fewer["experience"]![0]!["responsibilities"]!).Clear();
        ((JsonArray)fewer["experience"]![0]!["responsibilities"]!).Add("Fixed a critical upload flaw.");
        foreach (var skill in Enumerable.Range(1, 40).Select(i => $"Framework{i}")) ((JsonArray)fewer["technical_skills"]!).Add(skill); // o EN continua sendo o principal
        ((JsonArray)other["experience"]![0]!["responsibilities"]!).Add("Melhorou a acessibilidade dos aplicativos");
        var merged = DossierMerge.Compose(other, "pt", fewer, "en");
        // o principal tem menos itens que o outro: a frase sem termo comparável não pode ser dada como coberta
        Assert.Contains("Melhorou a acessibilidade", merged.Addendum);
    }

    [Fact]
    public void Language_neutral_terms_are_numbers_acronyms_and_names()
    {
        var anchors = DossierMerge.Anchors("Upgrade do backend de Laravel 8 para 13 e PHP 8.3 em C#/.NET com GitHub Actions");
        Assert.Contains("laravel", anchors);
        Assert.Contains("8", anchors);
        Assert.Contains("php", anchors);
        Assert.Contains("github", anchors);
        Assert.DoesNotContain("upgrade", anchors);
        Assert.DoesNotContain("backend", anchors);
    }

    [Fact]
    public void The_assistant_context_uses_the_merge_only_when_asked_and_when_both_resumes_have_an_analysis()
    {
        var rows = new Dictionary<string, (string, string)> { ["pt"] = ("", Portuguese), ["en"] = ("", English) };
        Func<string, (string, string)?> resume = lang => rows.TryGetValue(lang, out var row) ? row : null;
        var plain = Assistant.BuildContext(new Dictionary<string, string>(), resume);
        var merged = Assistant.BuildContext(new Dictionary<string, string>(), resume, mergeResumes: true);
        Assert.Contains("Resume dossier (PT)", plain);
        Assert.Contains("Resume dossier (EN)", plain);
        Assert.DoesNotContain("Resume dossier (PT)", merged);
        Assert.Contains("Resume dossier (EN):", merged);
        Assert.True(merged.Length < plain.Length);

        rows.Remove("en");
        Assert.Contains("Resume dossier (PT)", Assistant.BuildContext(new Dictionary<string, string>(), resume, mergeResumes: true));
    }
}
