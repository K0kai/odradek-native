using System.Text.Json.Nodes;
using Odradek.Core.Candidate;
using Odradek.Core.Data;

namespace Odradek.Core.Tests;

/// <summary>Exigências comportamentais ("boa comunicação") não têm prova no currículo: o modelo infere quando há base, e sem base elas saem da conta.</summary>
public class SoftSkillTests
{
    private static readonly JsonObject Cases = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "assessment_cases.json")))!;
    private const string Quote = "Boa comunicação e trabalho em equipe";

    private static async Task<JobAssessment.Outcome> RunAsync(JsonObject match, string category = "soft_skill")
    {
        var item = Cases["cases"]!.AsArray().OfType<JsonObject>().Single(c => c["name"]!.GetValue<string>() == "main_approved_no_objection");
        var job = item["job"]!.AsObject();
        var cfg = item["cfg"]!.AsObject().ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<string>());
        var assess = (JsonObject)item["raw_assess"]!.DeepClone();
        assess["requirements"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "Q7", ["text"] = Quote, ["kind"] = "must", ["category"] = category, ["job_quote"] = Quote, ["realism"] = "core", ["realism_basis_quote"] = "", ["realism_reason"] = "",
        });
        match["requirement_id"] = "Q7";
        assess["matches"]!.AsArray().Add(match);
        var skeptic = (JsonObject)item["raw_skeptic"]!.DeepClone();
        var calls = 0;
        CallJson call = (_, _, _, _, _, _) => Task.FromResult((JsonObject)(calls++ == 0 ? assess : skeptic).DeepClone());
        return await JobAssessment.AssessAsync(
            new AssessJob(job["title"]!.GetValue<string>(), job["company"]!.GetValue<string>(), job["location"]!.GetValue<string>(),
                job["description"]!.GetValue<string>() + $"<li>{Quote}</li>", job["language"]!.GetValue<string>(), job["search_remote"]!.GetValue<string>()),
            cfg, (JsonObject)Cases["profile"]!.DeepClone(), NormalizedText.Of(Cases["resume_norm_text"]!.GetValue<string>()), call,
            item["language"]!.GetValue<string>(), "Prefer remote roles.", item["track"]!.GetValue<string>(), _ => { });
    }

    private static JsonObject Q7(JobAssessment.Outcome outcome) => outcome.Assessment["requirements"]!.AsArray().OfType<JsonObject>().Single(r => r["id"]!.GetValue<string>() == "Q7");

    private static bool Counted(JobAssessment.Outcome outcome) =>
        outcome.Assessment["decision"]!["must_ids"]!.AsArray().Any(i => i!.GetValue<string>() == "Q7");

    [Fact]
    public async Task A_soft_skill_inferred_from_a_role_with_a_bridge_counts_as_credit_without_a_verbatim_quote()
    {
        var outcome = await RunAsync(new JsonObject
        {
            ["status"] = "transferable", ["evidence_ids"] = new JsonArray("R1"), ["resume_quote"] = "texto que não está no currículo", ["bridge"] = "Trabalha em equipe de sistemas.",
        });
        Assert.Equal("transferable", Q7(outcome)["status"]!.GetValue<string>());
        Assert.True(Counted(outcome));
    }

    [Fact]
    public async Task A_soft_skill_without_evidence_is_not_verifiable_and_stays_out_of_the_coverage_instead_of_counting_against()
    {
        var outcome = await RunAsync(new JsonObject { ["status"] = "met", ["evidence_ids"] = new JsonArray(), ["resume_quote"] = "", ["bridge"] = "" });
        Assert.Equal("unknown", Q7(outcome)["status"]!.GetValue<string>());
        Assert.False(Counted(outcome));
        Assert.DoesNotContain("comunicação", outcome.Reason, StringComparison.OrdinalIgnoreCase); // não aparece como "faltando"
    }

    [Fact]
    public async Task The_same_gap_in_a_technical_requirement_still_counts_against()
    {
        var outcome = await RunAsync(new JsonObject { ["status"] = "met", ["evidence_ids"] = new JsonArray(), ["resume_quote"] = "", ["bridge"] = "" }, category: "skill");
        Assert.Equal("unmet", Q7(outcome)["status"]!.GetValue<string>());
        Assert.True(Counted(outcome));
    }
}
