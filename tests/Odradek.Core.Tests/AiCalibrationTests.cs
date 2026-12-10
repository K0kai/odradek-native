using System.Text.Json.Nodes;
using Odradek.Core.Ai;

namespace Odradek.Core.Tests;

/// <summary>As travas de saída do provedor calibrado: requisito repetido ou enorme, "partial" demais e objeções em excesso na revisão cética.</summary>
public class AiCalibrationTests
{
    private static readonly JsonObject AssessSchema = JsonNode.Parse("""{"type":"object","properties":{"requirements":{"type":"array"},"matches":{"type":"array"}}}""")!.AsObject();
    private static readonly JsonObject SkepticSchema = JsonNode.Parse("""{"type":"object","properties":{"objections":{"type":"array"}}}""")!.AsObject();

    private static JsonObject Reply(string[] texts, string status = "met")
    {
        var requirements = new JsonArray();
        var matches = new JsonArray();
        for (var i = 0; i < texts.Length; i++)
        {
            requirements.Add(new JsonObject { ["id"] = $"Q{i + 1}", ["text"] = texts[i] });
            matches.Add(new JsonObject { ["requirement_id"] = $"Q{i + 1}", ["status"] = status });
        }
        return new JsonObject { ["requirements"] = requirements, ["matches"] = matches };
    }

    [Fact]
    public void The_prompt_text_follows_the_stage_the_schema_asks_for()
    {
        Assert.Equal(AiCalibration.Assess, AiCalibration.For(AssessSchema));
        Assert.Equal(AiCalibration.Skeptic, AiCalibration.For(SkepticSchema));
        Assert.Equal("", AiCalibration.For(JsonNode.Parse("""{"type":"object","properties":{"ok":{"type":"boolean"}}}""")!.AsObject()));
    }

    [Fact]
    public void A_repeated_requirement_is_rejected_even_when_the_case_and_punctuation_differ()
    {
        var reason = AiCalibration.OutputProblem(AssessSchema, Reply(["C# e .NET", "PostgreSQL", "c# e .net."]));
        Assert.Contains("repetido", reason);
    }

    [Fact]
    public void A_list_far_longer_than_a_posting_is_rejected()
    {
        var many = Enumerable.Range(1, 25).Select(i => $"Requisito número {i}").ToArray();
        Assert.Contains("25 requisitos", AiCalibration.OutputProblem(AssessSchema, Reply(many)));
        Assert.Null(AiCalibration.OutputProblem(AssessSchema, Reply(many[..24])));
    }

    [Fact]
    public void Hedging_with_partial_on_most_requirements_is_rejected_but_a_few_partials_are_not()
    {
        string[] five = ["A tecnologia", "B tecnologia", "C tecnologia", "D tecnologia", "E tecnologia"];
        Assert.Contains("parcial", AiCalibration.OutputProblem(AssessSchema, Reply(five, "partial")));
        var mixed = Reply(five);
        mixed["matches"]![0]!["status"] = "partial";
        mixed["matches"]![1]!["status"] = "partial";
        Assert.Null(AiCalibration.OutputProblem(AssessSchema, mixed)); // 40%
        Assert.Null(AiCalibration.OutputProblem(AssessSchema, Reply(["A", "B"], "partial"))); // poucos itens para julgar
    }

    [Fact]
    public void A_well_formed_audit_and_other_calls_pass_untouched()
    {
        Assert.Null(AiCalibration.OutputProblem(AssessSchema, Reply(["C#", "SQL", "Inglês"])));
        Assert.Null(AiCalibration.OutputProblem(SkepticSchema, new JsonObject { ["objections"] = new JsonArray() }));
    }

    [Fact]
    public void The_skeptic_keeps_only_the_three_strongest_objections_in_severity_order()
    {
        JsonObject Obj(string severity, string reason) => new() { ["severity"] = severity, ["reason"] = reason };
        var reply = new JsonObject { ["objections"] = new JsonArray(Obj("minor", "m1"), Obj("major", "M1"), Obj("minor", "m2"), Obj("blocker", "B1"), Obj("major", "M2"), Obj("major", "M3")) };
        AiCalibration.Repair(SkepticSchema, reply);
        Assert.Equal(["B1", "M1", "M2"], reply["objections"]!.AsArray().Select(o => o!["reason"]!.ToString()));
        var small = new JsonObject { ["objections"] = new JsonArray(Obj("minor", "a"), Obj("major", "b")) };
        AiCalibration.Repair(SkepticSchema, small);
        Assert.Equal(["a", "b"], small["objections"]!.AsArray().Select(o => o!["reason"]!.ToString())); // até 3 ficam como vieram
    }

    [Fact]
    public async Task Only_a_calibrated_provider_has_its_answer_repaired_and_checked()
    {
        const string defective = """{"requirements":[{"id":"Q1","text":"SQL"},{"id":"Q2","text":"sql"}],"matches":[]}""";
        string Chat(string content) => System.Text.Json.JsonSerializer.Serialize(new { choices = new[] { new { message = new { content }, finish_reason = "stop" } }, usage = new { prompt_tokens = 1, completion_tokens = 1 } });
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [] };

        var plain = new AiProviderRuntime(AiProviders.Preset("mistral")! with { Enabled = true }, "KEY");
        var ok = new AiClient(new HttpClient(new FakeAiHandler().Reply(200, Chat(defective))), null, null, options, () => [plain]);
        var reply = await ok.JsonAsync("p", AssessSchema, new AiCall("mistral", "mistral-small-latest", "KEY"));
        Assert.Equal(2, reply["requirements"]!.AsArray().Count);

        var calibrated = new AiProviderRuntime(AiProviders.Preset("mistral")! with { Enabled = true, Calibrate = true }, "KEY");
        var strict = new AiClient(new HttpClient(new FakeAiHandler().Reply(200, Chat(defective))), null, null, options, () => [calibrated]);
        var error = await Assert.ThrowsAsync<AiResponseException>(() => strict.JsonAsync("p", AssessSchema, new AiCall("mistral", "mistral-small-latest", "KEY")));
        Assert.Contains("repetido", error.Message);
    }
}
