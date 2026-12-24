using System.Text.Json.Nodes;
using Odradek.Core.Candidate;

namespace Odradek.Core.Tests;

public class DeclaredFactsTests
{
    private static Dictionary<string, string> Cfg(string pt) => new() { ["candidate_facts_pt"] = pt, ["candidate_facts_en"] = "" };

    [Theory]
    [InlineData("Não tenho CNH B")]
    [InlineData("CNH B: não")]
    [InlineData("Sem CNH")]
    [InlineData("I do not have a driver's license")]
    public void A_fact_that_denies_something_is_never_evidence(string line)
    {
        Assert.True(DeclaredFacts.Denies(line));
        Assert.Null(DeclaredFacts.AddTo([], Cfg(line))["declared_facts"]);
    }

    [Theory]
    [InlineData("Tenho disponibilidade para viagens")]
    [InlineData("Sem restrição para viagens")]
    [InlineData("Não tenho restrição para viagens")]
    [InlineData("Não me importo de viajar")]
    [InlineData("Disponível para trabalhar no exterior")]
    public void A_positive_fact_becomes_citable_evidence_and_shows_in_the_profile_text(string line)
    {
        var profile = DeclaredFacts.AddTo([], Cfg($"- {line}\nNão tenho CNH B"));
        var index = ResumeProfile.EvidenceIndex(profile);
        Assert.Equal(line, index["F1"].Text);
        Assert.Equal(DeclaredFacts.Source, index["F1"].Source);
        Assert.Single((JsonArray)profile["declared_facts"]!);
        Assert.Contains($"[F1] {line}", ResumeProfile.CompactProfileText(profile, 8000));
    }

    [Fact]
    public async Task A_requirement_only_a_declared_fact_answers_counts_in_the_score()
    {
        // Caso real (vaga 269): "Disponibilidade para viagens" contava zero porque só o currículo valia como evidência.
        const string Fact = "Tenho disponibilidade para viagens";
        var raw = new JsonObject
        {
            ["requirements"] = new JsonArray(new JsonObject
            {
                ["id"] = "Q1", ["text"] = "Disponibilidade para viagens", ["kind"] = "must", ["category"] = "other",
                ["job_quote"] = "Disponibilidade para viagens", ["realism"] = "core",
            }),
            ["matches"] = new JsonArray(new JsonObject
            {
                ["requirement_id"] = "Q1", ["status"] = "met", ["evidence_ids"] = new JsonArray("F1"), ["resume_quote"] = Fact, ["bridge"] = "",
            }),
            ["role_family_fit"] = "same",
        };
        var job = new AssessJob("Analista de Suporte", "Acme", "Belo Horizonte, MG", "Requisitos: Disponibilidade para viagens", "pt", "");
        var prompts = new List<string>();
        async Task<JsonObject> Requirement(string facts)
        {
            var outcome = await JobAssessment.AssessAsync(job, Cfg(facts), [], NormalizedText.Of("currículo sem isso"),
                (prompt, _, _, _, _, _) => { prompts.Add(prompt); return Task.FromResult((JsonObject)raw.DeepClone()); }, "pt", "");
            return (JsonObject)outcome.Assessment["requirements"]![0]!;
        }

        var with = await Requirement(Fact);
        Assert.Equal("met", with["status"]!.GetValue<string>());
        Assert.Equal(JobAssessment.DeclaredFactNote, with["note"]!.GetValue<string>());
        Assert.Contains($"[F1] {Fact}", prompts[0]);
        Assert.Equal("unmet", (await Requirement(""))["status"]!.GetValue<string>());
    }

    [Fact]
    public void The_stored_profile_is_not_changed()
    {
        var stored = new JsonObject();
        DeclaredFacts.AddTo(stored, Cfg("Tenho disponibilidade para viagens"));
        Assert.Null(stored["declared_facts"]);
    }
}
