using System.Text.Json.Nodes;
using Odradek.Core.Candidate;

namespace Odradek.Core.Tests;

/// <summary>Opção "restrição de candidatos por local: só avisar".</summary>
public class RestrictionWarningTests
{
    private const string JobText = "Remote role. US Only. Build services in C#.";

    private static Dictionary<string, string> Cfg(string warn = "1", string geo = "1") => new()
    {
        ["candidate_country"] = "Brasil", ["candidate_city"] = "Belo Horizonte", ["geo_eligibility_enabled"] = geo, [JobAssessment.RestrictionWarningKey] = warn,
    };

    private static JsonObject Stated(string workplace = "remote", string country = "US") => new()
    {
        ["min_years"] = 0.0, ["workplace"] = workplace, ["job_country"] = country, ["job_city"] = "", ["foreign_eligibility"] = "restricted",
        ["eligibility_quote"] = "US Only", ["required_languages"] = new JsonArray(),
    };

    private static AssessJob Job(string location = "US Only") => new("Developer", "Acme", location, JobText, "en");

    private static JobAssessment.Verified Verified(JsonObject stated) => new()
    {
        Stated = stated, RoleFamilyFit = "same",
        Requirements =
        [
            new JsonObject { ["id"] = "Q1", ["text"] = "C# experience", ["kind"] = "must", ["category"] = "skill", ["realism"] = "core", ["status"] = "met" },
            new JsonObject { ["id"] = "Q2", ["text"] = "Live in the US", ["kind"] = "must", ["category"] = "location", ["realism"] = "core", ["status"] = "unmet" },
        ],
    };

    private static List<string> Strings(JsonNode? node) => node is JsonArray array ? array.Select(i => i!.GetValue<string>()).ToList() : [];

    [Theory]
    [InlineData("US", "US Only")]
    [InlineData("Brasil", "São Paulo, SP")]
    public void Any_restriction_becomes_a_warning(string country, string location)
    {
        var decision = JobAssessment.Decide(Verified(Stated(country: country)), [], Cfg(), "core", Job(location), "en");
        Assert.Empty(Strings(decision["blocks"]));
        Assert.Equal(["restrição de candidatos por local (só aviso): \"US Only\""], Strings(decision["warnings"]));
        Assert.Equal(1.0, decision["must_cov"]!.GetValue<double>());
    }

    [Theory]
    [InlineData("0", "1")]
    [InlineData("1", "0")]
    public void Without_the_option_there_is_no_warning(string warn, string geo)
    {
        var decision = JobAssessment.Decide(Verified(Stated()), [], Cfg(warn, geo), "core", Job(), "en");
        Assert.Null(decision["warnings"]);
        Assert.Equal(0.5, decision["must_cov"]!.GetValue<double>());
        Assert.Equal(geo == "1" ? 1 : 0, Strings(decision["blocks"]).Count);
    }

    [Fact]
    public void Work_model_and_authorization_blocks_remain()
    {
        var stated = Stated("onsite");
        stated["authorization"] = "candidate_lacks";
        var decision = JobAssessment.Decide(Verified(stated), [], Cfg(), "core", Job(), "en");
        Assert.Equal(["exige autorização de trabalho que o candidato não tem", "vaga no exterior não remota"], Strings(decision["blocks"]));
        Assert.NotNull(decision["warnings"]);
    }

    [Fact]
    public async Task The_skeptic_cannot_reject_for_the_warned_restriction_and_the_reason_shows_it()
    {
        // um cenário de referência aprovado, que chega à revisão cética; a ele se soma a restrição e uma objeção bloqueante sobre ela
        var cases = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "assessment_cases.json")))!;
        var item = cases["cases"]!.AsArray().OfType<JsonObject>().First(c => c["expected"]!["should_apply"]!.GetValue<bool>() && c["calls"]!.AsArray().Count == 2);
        var job = item["job"]!.AsObject();
        var restriction = "Applicants must live in the US";
        var assess = (JsonObject)item["raw_assess"]!.DeepClone();
        assess["stated"]!["foreign_eligibility"] = "restricted";
        assess["stated"]!["eligibility_quote"] = restriction;
        var skeptic = new JsonObject
        {
            ["objections"] = new JsonArray(new JsonObject
                { ["kind"] = "new_issue", ["requirement_id"] = "", ["severity"] = "blocker", ["job_quote"] = restriction, ["reason"] = "candidate lives in Brazil" }),
        };
        var assessJob = new AssessJob(job["title"]!.GetValue<string>(), job["company"]!.GetValue<string>(), job["location"]!.GetValue<string>(),
            $"{job["description"]!.GetValue<string>()} {restriction}.",job["language"]!.GetValue<string>(), job["search_remote"]!.GetValue<string>());
        var language = item["language"]!.GetValue<string>();

        async Task<(JobAssessment.Outcome Outcome, List<string> Prompts)> Run(string warn)
        {
            var cfg = item["cfg"]!.AsObject().ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<string>());
            cfg["geo_eligibility_enabled"] = "1";
            cfg[JobAssessment.RestrictionWarningKey] = warn;
            var prompts = new List<string>();
            CallJson call = (prompt, _, _, _, _, _) =>
            {
                prompts.Add(prompt);
                return Task.FromResult((JsonObject)(prompts.Count == 1 ? assess : skeptic).DeepClone());
            };
            var outcome = await JobAssessment.AssessAsync(assessJob, cfg, (JsonObject)cases["profile"]!.DeepClone(),
                NormalizedText.Of(cases["resume_norm_text"]!.GetValue<string>()), call, language, "", item["track"]!.GetValue<string>());
            return (outcome, prompts);
        }

        var on = await Run("1");
        Assert.Equal(2, on.Prompts.Count);
        Assert.Contains("as a warning only", on.Prompts[1]);
        Assert.True(on.Outcome.ShouldApply, on.Outcome.Reason);
        Assert.Empty(on.Outcome.Assessment["objections"]!.AsArray());
        Assert.Contains(restriction, on.Outcome.Reason.Split(". ")[0]);

        var off = await Run("0");
        Assert.False(off.Outcome.ShouldApply);
        Assert.Single(off.Prompts);
    }
}
