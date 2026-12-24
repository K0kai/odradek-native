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
        const string repeated = """{"requirements":[{"id":"Q1","text":"SQL"},{"id":"Q2","text":"sql"}],"matches":[]}""";
        const string hedged = """{"requirements":[{"id":"Q1","text":"A"},{"id":"Q2","text":"B"},{"id":"Q3","text":"C"},{"id":"Q4","text":"D"},{"id":"Q5","text":"E"}],"matches":[""" +
                              """{"requirement_id":"Q1","status":"partial"},{"requirement_id":"Q2","status":"partial"},{"requirement_id":"Q3","status":"partial"},{"requirement_id":"Q4","status":"partial"},{"requirement_id":"Q5","status":"met"}]}""";
        string Chat(string content) => System.Text.Json.JsonSerializer.Serialize(new { choices = new[] { new { message = new { content }, finish_reason = "stop" } }, usage = new { prompt_tokens = 1, completion_tokens = 1 } });
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [] };

        var plain = new AiProviderRuntime(AiProviders.Preset("mistral")! with { Enabled = true }, "KEY");
        var ok = new AiClient(new HttpClient(new FakeAiHandler().Reply(200, Chat(repeated))), null, null, options, () => [plain]);
        var reply = await ok.JsonAsync("p", AssessSchema, new AiCall("mistral", "mistral-small-latest", "KEY"));
        Assert.Equal(2, reply["requirements"]!.AsArray().Count);

        var calibrated = new AiProviderRuntime(AiProviders.Preset("mistral")! with { Enabled = true, Calibrate = true }, "KEY");
        var repairing = new AiClient(new HttpClient(new FakeAiHandler().Reply(200, Chat(repeated))), null, null, options, () => [calibrated]);
        var fixedReply = await repairing.JsonAsync("p", AssessSchema, new AiCall("mistral", "mistral-small-latest", "KEY"));
        Assert.Single(fixedReply["requirements"]!.AsArray()); // o repetido é juntado, sem gastar outra chamada

        var strict = new AiClient(new HttpClient(new FakeAiHandler().Reply(200, Chat(hedged))), null, null, options, () => [calibrated]);
        var error = await Assert.ThrowsAsync<AiResponseException>(() => strict.JsonAsync("p", AssessSchema, new AiCall("mistral", "mistral-small-latest", "KEY")));
        Assert.Contains("parcial", error.Message);
    }

    private static JsonObject Req(string id, string text, string kind = "must", string category = "skill", string quote = "") =>
        new() { ["id"] = id, ["text"] = text, ["kind"] = kind, ["category"] = category, ["job_quote"] = quote.Length > 0 ? quote : text };

    private static JsonObject Match(string id, string status) => new() { ["requirement_id"] = id, ["status"] = status, ["evidence_ids"] = new JsonArray("S1") };

    private static List<string> Ids(JsonObject reply, string key = "requirements") =>
        reply[key]!.AsArray().Select(r => (r!["id"] ?? r["requirement_id"])!.ToString()).ToList();

    [Fact]
    public void A_near_repeated_requirement_is_merged_and_keeps_the_best_judgement()
    {
        var reply = new JsonObject
        {
            ["requirements"] = new JsonArray(Req("Q1", "Experiência com C# e .NET", "nice"), Req("Q2", "PostgreSQL"), Req("Q3", "experiência com C# e .NET.")),
            ["matches"] = new JsonArray(Match("Q1", "partial"), Match("Q2", "met"), Match("Q3", "met")),
        };
        AiCalibration.Repair(AssessSchema, reply);
        Assert.Equal(["Q1", "Q2"], Ids(reply));
        Assert.Equal("must", reply["requirements"]![0]!["kind"]!.ToString()); // um dos dois era obrigatório
        Assert.Equal(["Q1", "Q2"], Ids(reply, "matches"));
        Assert.Equal("met", reply["matches"]!.AsArray().First(m => m!["requirement_id"]!.ToString() == "Q1")!["status"]!.ToString());
    }

    [Fact]
    public void Different_requirements_that_share_words_are_not_merged()
    {
        var reply = new JsonObject
        {
            ["requirements"] = new JsonArray(Req("Q1", "Experiência com SQL"), Req("Q2", "Experiência com NoSQL"), Req("Q3", "Python"), Req("Q4", "Python 3")),
            ["matches"] = new JsonArray(),
        };
        AiCalibration.Repair(AssessSchema, reply);
        Assert.Equal(["Q1", "Q2", "Q3", "Q4"], Ids(reply));
    }

    [Fact]
    public void Behavioural_traits_split_into_several_items_become_one_soft_skill()
    {
        // Vaga 1901 (Jobgether): o OpenRouter listou três traços como "other" obrigatórios e a cobertura caiu; o Gemini não os contou.
        var reply = new JsonObject
        {
            ["requirements"] = new JsonArray(
                Req("Q1", "Intermediate-level SQL skills."),
                Req("Q2", "Analytical thinking and problem-solving skills, with the ability to turn data into practical recommendations.", category: "other"),
                Req("Q3", "Attention to detail and commitment to data accuracy and quality.", category: "other"),
                Req("Q4", "Good communication and collaboration skills to work with different business teams.", category: "other"),
                Req("Q5", "Experience in Startups, Scaleups or Fintechs.", "nice", "other")),
            ["matches"] = new JsonArray(Match("Q1", "met"), Match("Q2", "partial"), Match("Q3", "partial"), Match("Q4", "unknown"), Match("Q5", "unmet")),
        };
        AiCalibration.Repair(AssessSchema, reply);
        Assert.Equal(["Q1", "Q2", "Q5"], Ids(reply));
        var trait = reply["requirements"]![1]!;
        Assert.Equal("soft_skill", trait["category"]!.ToString());
        Assert.Contains("communication", trait["text"]!.ToString());
        Assert.Equal("other", reply["requirements"]![2]!["category"]!.ToString()); // experiência em startup não é traço comportamental
        Assert.Equal(["Q1", "Q2", "Q5"], Ids(reply, "matches"));
    }

    [Fact]
    public void Must_or_nice_comes_from_the_section_of_the_posting()
    {
        // Vaga 1972 (Educbank): o OpenRouter marcou como nice tudo o que está em "O que o Educbank espera de você?"; o Gemini, como must.
        const string job = """
            O que vai fazer no seu dia a dia?
            - Implementar e otimizar APIs e serviços no backend com C# e Python (.NET Core).
            O que o Educbank espera de você?
            - Sólida experiência com desenvolvimento backend em linguagens como C#.
            - Vivência com arquitetura de APIs RESTful.
            - Kafka será um plus.
            Para ir além:
            - Experiência com Chatbots, AI, LLMs.
            - Inglês avançado.
            Somos uma empresa que valoriza pessoas e acredita que desejável é ter todo mundo junto, sempre buscando crescer com qualidade e muito respeito.
            """;
        var reply = new JsonObject
        {
            ["requirements"] = new JsonArray(
                Req("Q1", "Backend com C#", "nice", quote: "Sólida experiência com desenvolvimento backend"),
                Req("Q2", "APIs RESTful", "nice", quote: "arquitetura de APIs RESTful"),
                Req("Q3", "Kafka", "must", quote: "Kafka será um plus"),
                Req("Q4", "Chatbots e IA", "must", quote: "Chatbots, AI, LLMs"),
                Req("Q5", "Inglês avançado", "must", "language", "Inglês avançado"),
                Req("Q6", "Valoriza pessoas", "must", "other", "valoriza pessoas"),
                Req("Q7", "Citação que não existe", "nice", quote: "Rust embarcado")),
            ["matches"] = new JsonArray(),
        };
        AiCalibration.Repair(AssessSchema, reply, "instruções\n" + AiCalibration.JobTextLabel + "\n" + job);
        Assert.Equal(["must", "must", "nice", "nice", "nice", "must", "nice"], reply["requirements"]!.AsArray().Select(r => r!["kind"]!.ToString()));
    }

    [Fact]
    public void Without_the_job_text_the_kind_the_model_gave_stays()
    {
        var reply = new JsonObject { ["requirements"] = new JsonArray(Req("Q1", "C#", "nice")), ["matches"] = new JsonArray() };
        AiCalibration.Repair(AssessSchema, reply, "um pedido sem o texto da vaga");
        Assert.Equal("nice", reply["requirements"]![0]!["kind"]!.ToString());
    }

    [Fact]
    public void The_triage_prompt_carries_the_label_the_repair_looks_for()
    {
        var job = new Odradek.Core.Candidate.AssessJob("Dev", "ACME", "Remoto", "<p>Requisitos:</p><ul><li>C#</li></ul>", "pt");
        var prompt = Odradek.Core.Candidate.JobAssessment.BuildAssessPrompt(job, Text.CleanJobHtml(job.Description), new JsonObject(), new Dictionary<string, string>(), "pt", "");
        Assert.Contains("- C#", AiCalibration.JobText(prompt));
    }
}
