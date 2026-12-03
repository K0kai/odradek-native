using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Odradek.Core.Actions;
using Odradek.Core.Ai;
using Odradek.Core.Candidate;
using Odradek.Core.Data;
using Odradek.Core.Engines;

namespace Odradek.Core.Tests;

public class SupportDocTests : IDisposable
{
    private readonly TempDb _temp = new();

    public void Dispose() => _temp.Dispose();

    private const string ResumeText = "Desenvolvedor na Acme desde 2025. Mantive o painel web em PHP e Laravel. Competências: PHP, Laravel.";

    private const string DocText = """
        Relatório de impacto na Acme. Contato: colega@acme.test
        Upgrade do painel de Laravel 8 para 13 sem parar a operação.
        A sessão do app do entregador caía após 30 segundos e foi corrigida.
        O chat não atualizava em tempo real; o diagnóstico errado culpava o servidor, a causa era a inscrição no socket.
        No deploy, o script de migração de sites usava chaves antigas e foi reescrito.
        A observabilidade está commitada, mas o pull request ainda não foi mergeado.
        Usei Redis nas filas.
        """;

    private static JsonObject ResumeRaw(int roles = 1) => new()
    {
        ["roles"] = new JsonArray(Enumerable.Range(0, roles).Select(i => (JsonNode?)new JsonObject
        {
            ["title"] = "Desenvolvedor", ["employer"] = "Acme", ["start"] = "2025-01", ["end"] = "present", ["quote"] = "Desenvolvedor na Acme",
            ["responsibilities"] = new JsonArray(new JsonObject { ["text"] = "Manutenção do painel web em PHP e Laravel", ["quote"] = "Mantive o painel web em PHP e Laravel" }),
        }).ToArray()),
        ["skills"] = new JsonArray(Skill("PHP"), Skill("Laravel")),
    };

    private static JsonObject Skill(string name) => new() { ["name"] = name, ["canonical"] = name.ToLowerInvariant(), ["category"] = "other", ["quotes"] = new JsonArray(name) };
    private static JsonObject Fact(string text, string quote) => new() { ["text"] = text, ["quote"] = quote };

    private static JsonObject Story(string title, string situation, string quote) =>
        new() { ["title"] = title, ["situation"] = situation, ["action"] = "Investiguei a causa.", ["result"] = "Corrigido.", ["quote"] = quote };

    private static JsonObject DocRaw() => new()
    {
        ["summary"] = "Trabalho na Acme. Contato colega@acme.test",
        ["roles"] = new JsonArray(new JsonObject
        {
            ["anchor_role"] = "R1",
            ["responsibilities"] = new JsonArray(
                Fact("Upgrade de Laravel 8 para 13", "Upgrade do painel de Laravel 8 para 13"),
                Fact("Inventado", "migrei tudo para Kubernetes em um fim de semana")),
        }),
        ["skills"] = new JsonArray(Skill("Redis"), Skill("Kubernetes")),
        ["achievements"] = new JsonArray(Fact("Sessão de 30 segundos corrigida", "A sessão do app do entregador caía após 30 segundos")),
        ["stories"] = new JsonArray(
            Story("Chat sem tempo real", "O chat não atualizava e o diagnóstico culpava o servidor.", "O chat não atualizava em tempo real"),
            Story("Deploy com chaves antigas", "O script de migração de sites usava chaves antigas.", "o script de migração de sites usava chaves antigas"),
            Story("Inventada", "Nada disso aconteceu.", "salvei a empresa da falência sozinho")),
        ["do_not_claim"] = new JsonArray(
            Fact("Observabilidade ainda não foi mergeada", "o pull request ainda não foi mergeado"),
            Fact("Sem lastro", "frase que não está no documento de jeito nenhum")),
    };

    private void AddResume()
    {
        var profile = ResumeProfile.GroundProfile(ResumeRaw(), ResumeText);
        using var c = _temp.Db.Open();
        c.Execute(@"INSERT INTO resumes(language,stored_path,file_sha256,extracted_text,analysis_summary,profile_json,created_at,updated_at)
                    VALUES('pt','x','s',@text,'Resumo curto',@json,'x','x')", new { text = ResumeText, json = profile.ToJsonString() });
    }

    private long AddDoc(JsonObject? raw = null, string text = DocText, bool enabled = true)
    {
        using var c = _temp.Db.Open();
        var id = c.ExecuteScalar<long>(
            "INSERT INTO support_docs(title,filename,kind,sha256,extracted_text,enabled,created_at) VALUES('rel','rel' || abs(random()) || '.md','md','h',@text,@enabled,'x') RETURNING id",
            new { text, enabled });
        var resume = ResumeData.MergedProfile(_temp.Db, resumesOnly: true)?.Profile;
        var profile = SupportDocAnalysis.Ground(raw ?? DocRaw(), text, resume, id);
        c.Execute("UPDATE support_docs SET profile_json=@json, status='ok' WHERE id=@id", new { json = profile.ToJsonString(), id });
        return id;
    }

    private static string All(JsonNode node) => node.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    [Fact]
    public void Extraction_keeps_only_quoted_facts_and_redacts_emails()
    {
        AddResume();
        var resume = ResumeData.MergedProfile(_temp.Db, resumesOnly: true)!.Value.Profile;
        var profile = SupportDocAnalysis.Ground(DocRaw(), DocText, resume, 7);
        var text = All(profile);
        Assert.Contains("Upgrade de Laravel 8 para 13", text);
        Assert.DoesNotContain("Inventado", text);
        Assert.DoesNotContain("Kubernetes", text);
        Assert.DoesNotContain("Inventada", text);
        Assert.DoesNotContain("Sem lastro", text);
        Assert.DoesNotContain("colega@acme.test", text);
        Assert.Equal(2, profile["stories"]!.AsArray().Count);
        Assert.Single(profile["do_not_claim"]!.AsArray());
        Assert.Equal("Acme", profile["roles"]![0]!["employer"]!.GetValue<string>());
        Assert.Contains("Não afirmar:", SupportDocAnalysis.Digest(profile));
    }

    [Fact]
    public void Extraction_enforces_the_section_limits_and_rejects_an_empty_result()
    {
        var many = new JsonObject { ["achievements"] = new JsonArray(Enumerable.Range(0, 50).Select(_ => (JsonNode?)Fact("Upgrade", "Upgrade do painel de Laravel 8")).ToArray()) };
        Assert.Equal(12, SupportDocAnalysis.Ground(many, DocText, null, 1)["achievements"]!.AsArray().Count);
        Assert.Throws<InvalidOperationException>(() => SupportDocAnalysis.Ground([], DocText, null, 1));
    }

    [Fact]
    public void Merge_joins_the_anchored_role_keeps_resume_ids_and_skips_disabled_docs()
    {
        AddResume();
        var before = ResumeData.MergedProfile(_temp.Db)!.Value.Profile.DeepClone();
        AddDoc(enabled: false);
        Assert.Equal(All(before), All(ResumeData.MergedProfile(_temp.Db)!.Value.Profile));

        AddDoc();
        var merged = ResumeData.MergedProfile(_temp.Db)!.Value.Profile;
        Assert.Single(merged["roles"]!.AsArray());
        var responsibilities = merged["roles"]![0]!["responsibilities"]!.AsArray();
        Assert.Equal("R1.1", responsibilities[0]!["id"]!.GetValue<string>());
        Assert.Null(responsibilities[0]!["source"]);
        Assert.Equal("doc", responsibilities[1]!["source"]!.GetValue<string>());
        Assert.Equal(new[] { "PHP", "Laravel", "Redis" }, merged["skills"]!.AsArray().Select(s => s!["name"]!.GetValue<string>()));
        var compact = ResumeProfile.CompactProfileText(merged, 20000);
        Assert.Contains("Upgrade de Laravel 8 para 13 {doc}", compact);
        Assert.DoesNotContain("Manutenção do painel web em PHP e Laravel {doc}", compact);
    }

    /// <summary>Um documento no limite de todas as seções.</summary>
    private (JsonObject Raw, string Text) HugeDoc(int seed)
    {
        var text = new StringBuilder();
        var raw = new JsonObject();
        JsonObject Line(string kind, int i)
        {
            var sentence = $"Documento {seed} {kind} numero {i} " + string.Join(' ', Enumerable.Repeat($"detalhe{seed}{kind}{i}", 12));
            text.AppendLine(sentence);
            return Fact(sentence, sentence[..Math.Min(150, sentence.Length)]);
        }
        JsonArray Many(string kind, int n) => new(Enumerable.Range(0, n).Select(i => (JsonNode?)Line(kind, i)).ToArray());
        raw["roles"] = new JsonArray(new JsonObject { ["anchor_role"] = "R1", ["responsibilities"] = Many("tarefa", 6) });
        foreach (var (key, n) in new[] { ("achievements", 12), ("projects", 8), ("certifications", 8) }) raw[key] = Many(key, n);
        raw["stories"] = new JsonArray(Enumerable.Range(0, 6).Select(i => { var f = Line("historia", i); var s = Story($"Caso {seed}.{i}", f["text"]!.GetValue<string>(), f["quote"]!.GetValue<string>()); return (JsonNode?)s; }).ToArray());
        raw["do_not_claim"] = Many("ressalva", 10);
        while (text.Length < SupportDocAnalysis.MaxTextChars) text.AppendLine("Linha de enchimento do documento sintetico.");
        return (raw, text.ToString());
    }

    private void AddHugeDocs()
    {
        for (var i = 0; i < SupportDocActions.MaxDocs; i++)
        {
            var (raw, text) = HugeDoc(i);
            AddDoc(raw, text);
        }
    }

    [Fact]
    public void Documents_never_push_resume_facts_out_and_every_prompt_stays_within_its_ceiling()
    {
        AddResume();
        var resumeOnly = ResumeProfile.CompactProfileText(ResumeData.MergedProfile(_temp.Db)!.Value.Profile, 20000);
        AddHugeDocs();
        var merged = ResumeData.MergedProfile(_temp.Db)!.Value.Profile;
        foreach (var budget in new[] { 20000, 9500, resumeOnly.Length + 100 })
        {
            var compact = ResumeProfile.CompactProfileText(merged, budget);
            Assert.True(compact.Length <= budget, $"perfil com {compact.Length} > {budget}");
            Assert.Contains("[R1.1] Manutenção do painel web em PHP e Laravel", compact);
            Assert.Contains("PHP", compact);
            Assert.Contains("Laravel", compact);
        }
        Assert.InRange(SupportDocs.ContextBlock(_temp.Db, "documento detalhe tarefa", SupportDocs.AssistantBudget).Length, 1, 4000);
        Assert.InRange(SupportDocs.ContextBlock(_temp.Db, "documento detalhe tarefa", SupportDocs.LetterBudget).Length, 1, 3000);
    }

    [Fact]
    public void Block_is_empty_without_extras_and_picks_the_story_related_to_the_question()
    {
        AddResume();
        Assert.Equal("", SupportDocs.ContextBlock(_temp.Db, "chat", SupportDocs.AssistantBudget));
        AddDoc();
        var block = SupportDocs.ContextBlock(_temp.Db, "Conte um caso em que o chat em tempo real falhou", SupportDocs.AssistantBudget);
        Assert.Contains("Chat sem tempo real", block);
        Assert.DoesNotContain("Deploy com chaves antigas", block);
        Assert.Contains("Observabilidade ainda não foi mergeada", block);
        Assert.Contains("Upgrade de Laravel 8 para 13", block);
        Assert.DoesNotContain("Manutenção do painel web", block); // o que já está no currículo não se repete
    }

    private static AiClient Client(FakeAiHandler handler) =>
        new(new HttpClient(handler), null, null, new AiClientOptions { FallbackModels = [], RetryDelays = [], Pause = (_, _) => Task.CompletedTask });

    private static string PromptOf(FakeAiHandler handler) => handler.Requests[0].Body["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>();

    [Fact]
    public async Task Assistant_and_cover_letter_receive_the_extra_block_but_never_the_raw_document()
    {
        AddResume();
        AddDoc();
        var handler = new FakeAiHandler();
        handler.Gemini("ok");
        await new Assistant(_temp.Db, Client(handler), _ => "k").AnswerAsync("Fale do chat em tempo real");
        var prompt = PromptOf(handler);
        Assert.Contains("Never claim", prompt);
        Assert.Contains("Chat sem tempo real", prompt);
        Assert.DoesNotContain("Relatório de impacto na Acme.", prompt);

        var letters = new FakeAiHandler();
        letters.Gemini("carta");
        var job = _temp.AddJob(title: "Laravel developer", description: "Upgrade Laravel");
        using (var c = _temp.Db.Open()) c.Execute("UPDATE jobs SET language='pt' WHERE id=@job", new { job });
        await new TriageService(_temp.Db, Client(letters), _ => "k").CreateCoverLetterAsync(job);
        var letter = PromptOf(letters);
        Assert.Contains("material that is not in the resume", letter);
        Assert.Contains("Upgrade de Laravel 8 para 13", letter);
        Assert.DoesNotContain("Relatório de impacto na Acme.", letter);
    }

    // Regressão: o assistente respondeu "construí com IA" usando um projeto da Archer, onde nenhuma IA foi usada.
    // O documento de apoio traz o projeto certo e a ressalva; os dois precisam chegar ao prompt, junto com as regras.
    private const string AiProjectText = """
        Odradek is a desktop app and Chrome extension that automates my job search. I built it with Claude Code.
        The form-filling engine matched fields by keywords, and look-alike fields broke it first: a question about the full name of the employee who referred me received my own name, and Place of birth received a date.
        I fixed it by limiting identity fields to short labels and added a test case for each failure.
        The utilities I built at Acme were written by hand, without any AI tool.
        """;

    private static JsonObject AiProjectRaw() => new()
    {
        ["summary"] = "Odradek, an AI-built job search automation.",
        ["projects"] = new JsonArray(Fact("Odradek, job search automation built with Claude Code", "I built it with Claude Code")),
        ["stories"] = new JsonArray(Story("Odradek form-filling engine broke on look-alike fields",
            "The automation matched fields by keywords and look-alike fields broke it first.", "look-alike fields broke it first")),
        ["do_not_claim"] = new JsonArray(Fact("The utilities built at Acme did not use AI tools", "were written by hand, without any AI tool")),
    };

    [Fact]
    public async Task Assistant_gets_the_ai_project_and_the_no_ai_caveat_for_the_question_that_once_hallucinated()
    {
        AddResume();
        AddDoc(AiProjectRaw(), AiProjectText);
        var handler = new FakeAiHandler();
        handler.Gemini("ok");
        await new Assistant(_temp.Db, Client(handler), _ => "k").AnswerAsync(
            "Describe one AI agent, automation, or app you built using AI tools. What business workflow did it solve, and what broke first?");
        var prompt = PromptOf(handler);
        Assert.Contains("Odradek form-filling engine broke on look-alike fields", prompt);
        Assert.Contains("The utilities built at Acme did not use AI tools", prompt);
        Assert.Contains("Never claim", prompt);
        Assert.Contains("does not imply any condition the question asks about", prompt);
        Assert.Contains("\"in similar scenarios\"", prompt);
        Assert.Contains("reply FALTA/MISSING", prompt);
    }

    [Fact]
    public void Requirement_covered_only_by_a_document_is_flagged_without_being_downgraded()
    {
        AddResume();
        AddDoc();
        var (profile, norm) = ResumeData.MergedProfile(_temp.Db)!.Value;
        const string jobText = "We need Redis experience. We need Laravel experience.";
        JsonObject Requirement(string id, string text) => new() { ["id"] = id, ["text"] = text, ["kind"] = "must", ["category"] = "skill", ["job_quote"] = text, ["realism"] = "core" };
        var redis = profile["skills"]!.AsArray().First(s => s!["name"]!.GetValue<string>() == "Redis")!["id"]!.GetValue<string>();
        JsonObject Match(string rid, string quote, params string[] ids) => new()
        {
            ["requirement_id"] = rid, ["status"] = "met", ["resume_quote"] = quote, ["evidence_ids"] = new JsonArray(ids.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray()),
        };
        var raw = new JsonObject
        {
            ["requirements"] = new JsonArray(Requirement("Q1", "We need Redis experience."), Requirement("Q2", "We need Laravel experience.")),
            ["matches"] = new JsonArray(Match("Q1", "Redis {doc}", redis), Match("Q2", "Laravel", "S2", redis)),
        };
        var verified = JobAssessment.Verify(raw, NormalizedText.Of(jobText), norm, profile);
        Assert.Equal("met", verified.Requirements[0]["status"]!.GetValue<string>());
        Assert.Equal(JobAssessment.DocOnlyNote, verified.Requirements[0]["note"]!.GetValue<string>());
        Assert.Equal("met", verified.Requirements[1]["status"]!.GetValue<string>());
        Assert.Equal("", verified.Requirements[1]["note"]!.GetValue<string>());
        Assert.Equal(0, verified.Dropped["matches_downgraded"]!.GetValue<int>());
    }

    [Fact]
    public void Csv_and_html_become_plain_text_and_bad_files_are_refused()
    {
        var (csv, _) = SupportDocActions.ExtractText("csv", Encoding.UTF8.GetBytes("data;repo;o_que_fez;vazio\n2026-10-01;painel;\"corrige; sessão do aplicativo\";\n"));
        Assert.Equal("data=2026-10-01; repo=painel; o_que_fez=corrige; sessão do aplicativo", csv);
        var (html, _) = SupportDocActions.ExtractText("html", "<style>p{}</style><h1>Relat&oacute;rio de impacto</h1><p>Upgrade do painel para Laravel 13</p>"u8.ToArray());
        Assert.Equal("Relatório de impacto\nUpgrade do painel para Laravel 13", html);
        var (long_, truncated) = SupportDocActions.ExtractText("txt", Encoding.UTF8.GetBytes(new string('a', SupportDocAnalysis.MaxTextChars + 10)));
        Assert.True(truncated);
        Assert.Equal(SupportDocAnalysis.MaxTextChars, long_.Length);
        var actions = new SupportDocActions(_temp.Db);
        Assert.Throws<ActionException>(() => actions.Upload("foto.png", [1, 2, 3]));
        Assert.Throws<ActionException>(() => actions.Upload("binario.txt", [1, 0, 2]));
    }

    [Fact]
    public async Task Upload_queues_the_analysis_and_the_analyzer_stores_it()
    {
        AddResume();
        var actions = new SupportDocActions(_temp.Db);
        actions.Upload("relatorio.md", Encoding.UTF8.GetBytes(DocText));
        actions.Upload("relatorio.md", Encoding.UTF8.GetBytes(DocText + "\nMais uma linha."));
        Assert.Equal(1, _temp.Scalar<int>("SELECT COUNT(*) FROM support_docs"));
        Assert.Equal(1, _temp.Scalar<int>("SELECT COUNT(*) FROM queue_jobs WHERE kind='support_doc_analysis' AND status='pending'"));
        var id = _temp.Scalar<long>("SELECT id FROM support_docs");
        string? prompt = null;
        await new SupportDocAnalyzer(_temp.Db, new AiClient(new HttpClient(), null), _ => "k").RunAsync(id, "gemini", "m", "k", "2026-11-30T00:00:00+00:00",
            (_, _, _, p, _) => { prompt = p; return Task.FromResult(DocRaw()); });
        Assert.Contains("[R1] Desenvolvedor — Acme", prompt);
        Assert.DoesNotContain("colega@acme.test", prompt);
        var info = Assert.Single(new PanelQueries(_temp.Db).SupportDocs());
        Assert.Equal("ok", info.Status);
        Assert.Contains("Chat sem tempo real", info.Digest);
        actions.Delete(id);
        Assert.Empty(SupportDocs.Load(_temp.Db));
        Assert.Equal(0, _temp.Scalar<int>("SELECT COUNT(*) FROM queue_jobs WHERE kind='support_doc_analysis' AND status='pending'"));
    }
}
