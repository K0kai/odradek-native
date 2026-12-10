using System.Text.Json.Nodes;
using Odradek.Core.Ai;
using Odradek.Core.Candidate;

namespace Odradek.Core.Tests;

/// <summary>
/// A auditoria do passo A que um modelo pequeno "responde" sem fazer (todos os obrigatórios sem evidência, mesmo os que o currículo cita) é recusada,
/// e a cadeia tenta o próximo modelo.
/// </summary>
public class AuditGuardTests
{
    private static readonly NormalizedText Resume = NormalizedText.Of("Dados e ferramentas: PostgreSQL, Git, Docker, CI/CD. React, TypeScript, Node.js.");

    private static JsonObject Audit(string[] must, Func<int, JsonObject?> match, string kind = "must")
    {
        var requirements = new JsonArray();
        var matches = new JsonArray();
        for (var i = 0; i < must.Length; i++)
        {
            requirements.Add(new JsonObject { ["id"] = $"Q{i + 1}", ["text"] = must[i], ["kind"] = kind });
            if (match(i) is { } m)
            {
                m["requirement_id"] = $"Q{i + 1}";
                matches.Add(m);
            }
        }
        return new JsonObject { ["requirements"] = requirements, ["matches"] = matches };
    }

    private static readonly string[] Cloud = ["Cloud Computing", "Microsoft Azure", "AWS", "Landing Zones", "Kubernetes", "Docker", "Terraform", "Ansible"];

    private static JsonObject Unmet() => new() { ["status"] = "unmet", ["evidence_ids"] = new JsonArray() };

    [Fact]
    public void An_audit_with_no_evidence_for_a_requirement_the_resume_names_is_rejected()
    {
        var reason = JobAssessment.AuditProblem(Audit(Cloud, _ => Unmet()), Resume);
        Assert.NotNull(reason);
        Assert.Contains("Docker", reason);
        Assert.Contains("8 de 8", reason);
    }

    [Fact]
    public void Missing_matches_count_as_no_evidence()
    {
        Assert.NotNull(JobAssessment.AuditProblem(Audit(Cloud, _ => null), Resume));
    }

    [Fact]
    public void A_job_far_from_the_resume_is_not_rejected_when_nothing_it_asks_appears_in_it()
    {
        var far = new[] { "Cloud Computing", "Microsoft Azure", "AWS", "Landing Zones", "Kubernetes", "Terraform", "Ansible", "VMware" };
        Assert.Null(JobAssessment.AuditProblem(Audit(far, _ => Unmet()), Resume));
    }

    [Fact]
    public void An_audit_that_credits_the_requirements_it_can_is_accepted_even_with_other_unmet_items()
    {
        var reply = Audit(Cloud, i => Cloud[i] == "Docker"
            ? new JsonObject { ["status"] = "met", ["evidence_ids"] = new JsonArray("S1"), ["resume_quote"] = "Docker" }
            : Unmet());
        Assert.Null(JobAssessment.AuditProblem(reply, Resume));
    }

    [Fact]
    public void A_cited_item_is_enough_even_if_its_status_is_unmet()
    {
        var reply = Audit(Cloud, i => new JsonObject { ["status"] = "unmet", ["evidence_ids"] = new JsonArray(i < 3 ? ["S1"] : []) });
        Assert.Null(JobAssessment.AuditProblem(reply, Resume)); // 3 de 8 com evidência: menos de 80% sem
    }

    [Fact]
    public void Short_audits_and_optional_requirements_are_not_judged()
    {
        Assert.Null(JobAssessment.AuditProblem(Audit(["Docker", "Git", "React"], _ => Unmet()), Resume));
        Assert.Null(JobAssessment.AuditProblem(Audit(Cloud, _ => Unmet(), kind: "nice"), Resume));
    }

    [Fact]
    public void A_long_requirement_sentence_is_not_matched_as_a_term()
    {
        var reply = Audit(["Experiência sólida com Docker em produção", "Cloud Computing", "AWS", "Azure", "Terraform", "Ansible"], _ => Unmet());
        Assert.Null(JobAssessment.AuditProblem(reply, Resume));
    }

    // ---------------------------------------------------------------- a cadeia tenta o próximo modelo

    private const string Chat = """{"choices":[{"message":{"content":"{\"ok\": true}"},"finish_reason":"stop"}]}""";
    private const string Gemini = """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"{\"ok\": true}"}]}}]}""";
    private static readonly JsonObject Schema = JsonNode.Parse("""{"type":"object","properties":{"ok":{"type":"boolean"}}}""")!.AsObject();

    [Fact]
    public async Task A_rejected_answer_makes_the_chain_try_the_next_model_and_says_why_when_all_refuse()
    {
        var handler = new FakeAiHandler().Reply(200, Gemini).Reply(200, Chat);
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [] };
        var mistral = new AiProviderRuntime(AiProviders.Preset("mistral")! with { Enabled = true }, "KEY");
        var client = new AiClient(new HttpClient(handler), null, null, options, () => [mistral]);
        var calls = 0;
        string? used = null;
        var result = await client.JsonAsync("p", Schema, new AiCall("gemini", "gemini-main", "G"), onModel: m => used = m,
            accept: _ => ++calls == 1 ? "sem evidência nenhuma" : null);
        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Equal(2, calls);
        Assert.Equal("mistral/mistral-small-latest", used);

        var refusing = new FakeAiHandler().Reply(200, Gemini).Reply(200, Chat);
        var other = new AiClient(new HttpClient(refusing), null, null, options, () => [mistral]);
        var error = await Assert.ThrowsAsync<AiResponseException>(() => other.JsonAsync("p", Schema, new AiCall("gemini", "gemini-main", "G"), accept: _ => "sem evidência nenhuma"));
        Assert.Contains("resposta rejeitada: sem evidência nenhuma", error.Message);
    }

    [Fact]
    public void An_audit_that_leaves_most_requirements_unknown_is_rejected_even_when_the_resume_does_not_name_them()
    {
        var far = new[] { "Enfermagem", "COREN ativo", "Cuidados intensivos" };
        var reason = JobAssessment.AuditProblem(Audit(far, _ => new JsonObject { ["status"] = "unknown", ["evidence_ids"] = new JsonArray() }), Resume);
        Assert.NotNull(reason);
        Assert.Contains("a auditoria não foi feita", reason);
        Assert.NotNull(JobAssessment.AuditProblem(Audit(far, _ => null), Resume)); // sem entrada em matches é o mesmo
    }

    [Fact]
    public void An_audit_that_judges_the_requirements_unmet_is_a_real_answer_and_is_kept()
    {
        var far = new[] { "Enfermagem", "COREN ativo", "Cuidados intensivos" };
        Assert.Null(JobAssessment.AuditProblem(Audit(far, _ => Unmet()), Resume));
    }

    [Fact]
    public void Without_musts_the_responsibilities_are_audited_instead()
    {
        var reply = Audit(["a", "b"], _ => null, kind: "nice");
        reply["role_core"] = new JsonObject { ["responsibilities"] = new JsonArray(
            new JsonObject { ["id"] = "J1", ["text"] = "Desenvolver APIs" }, new JsonObject { ["id"] = "J2", ["text"] = "Dar suporte" }, new JsonObject { ["id"] = "J3", ["text"] = "Automatizar rotinas" }) };
        Assert.Contains("a auditoria não foi feita", JobAssessment.AuditProblem(reply, Resume));
        reply["matches"] = new JsonArray(new JsonObject { ["requirement_id"] = "J1", ["status"] = "met", ["evidence_ids"] = new JsonArray("R1") });
        Assert.Null(JobAssessment.AuditProblem(reply, Resume)); // 2 de 3 em branco (67%) fica abaixo do corte de 80%
    }
}
