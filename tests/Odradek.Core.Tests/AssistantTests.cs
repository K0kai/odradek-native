using System.Text.Json.Nodes;
using Dapper;
using Odradek.Core.Actions;
using Odradek.Core.Ai;
using Odradek.Core.Engines;

namespace Odradek.Core.Tests;

public class AssistantTests : IDisposable
{
    private static readonly JsonObject Cases = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "assistant_cases.json")))!;
    private readonly TempDb _temp = new();

    public void Dispose() => _temp.Dispose();

    private static Dictionary<string, string> Cfg(string key) => Cases[key]!.AsObject().ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<string>());

    [Fact]
    public void Panel_profile_block_matches_python()
    {
        Assert.Equal(Cases["profile_block"]!["full"]!.GetValue<string>(), Assistant.PanelProfileBlock(Cfg("cfg_full")));
        Assert.Equal(Cases["profile_block"]!["min"]!.GetValue<string>(), Assistant.PanelProfileBlock(Cfg("cfg_min")));
        Assert.Equal(Cases["profile_block"]!["none"]!.GetValue<string>(), Assistant.PanelProfileBlock(null));
    }

    [Fact]
    public void Context_matches_python_for_every_resume_and_config_combination()
    {
        foreach (var item in Cases["contexts"]!.AsArray().OfType<JsonObject>())
        {
            var rows = Cases["db_rows"]![item["db"]!.GetValue<string>()]!.AsArray()
                .ToDictionary(r => r![0]!.GetValue<string>(), r => (r![1]!.GetValue<string>(), r![2]!.GetValue<string>()));
            var cfg = item["cfg"]!.GetValue<string>() switch { "full" => Cfg("cfg_full"), "min" => Cfg("cfg_min"), _ => [] };
            var actual = Assistant.BuildContext(cfg, lang => rows.TryGetValue(lang, out var row) ? row : null);
            Assert.True(item["context"]!.GetValue<string>() == actual, $"{item["db"]}/{item["cfg"]}: contexto difere (Python {item["context"]!.GetValue<string>().Length}, C# {actual.Length})");
        }
    }

    [Fact]
    public void History_normalization_matches_python()
    {
        foreach (var (name, input) in Cases["histories_in"]!.AsObject())
        {
            var expected = Cases["histories_out"]![name]!.AsArray().Select(t => (t!["role"]!.GetValue<string>(), t["content"]!.GetValue<string>())).ToList();
            var actual = Assistant.NormalizeHistory(input?.DeepClone()).Select(t => (t.Role, t.Content)).ToList();
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void Prompt_answers_scenario_questions_and_keeps_candidate_facts_grounded()
    {
        var prompt = Assistant.BuildPrompt("How would you verify that an AI report only uses authorized company data?", "name: Ana Exemplo");
        Assert.Contains("use ONLY the candidate context below", prompt);
        Assert.Contains("how the candidate WOULD", prompt);
        Assert.Contains("is NEVER a reason to reply FALTA or MISSING", prompt);
        Assert.Contains("never be presented as something the candidate has already done", prompt);
    }

    // "Como você garante que…", "qual é o seu processo para…": perguntas sobre o jeito de trabalhar eram lidas como pergunta ao
    // histórico do candidato, respondidas com "FALTA:" e jogadas no colo do usuário, mesmo sendo respondíveis (vaga 1087,
    // pergunta sobre DevSecOps, que o usuário teve de responder à mão).
    [Fact]
    public void Prompt_answers_how_the_candidate_works_instead_of_deferring_to_the_user()
    {
        var prompt = Assistant.BuildPrompt(
            "Como você garante que o código desenvolvido segue as melhores práticas de arquitetura e está alinhado com as diretrizes de segurança (DevSecOps)?",
            "name: Ana Exemplo");
        Assert.Contains("is category B, not A", prompt);
        Assert.Contains("Never reply FALTA/MISSING to this kind of question", prompt);
        Assert.Contains("Never attach a number, employer, product, incident or result", prompt);
    }

    // O perfil dizia só "Inglês (fluente)" e o assistente respondeu "C1" num campo de nível de inglês (o nível real é C2):
    // nível de idioma vale como o contexto escreve, sem converter "fluente" em nível do CEFR.
    [Fact]
    public void Prompt_forbids_inventing_a_language_level_the_context_does_not_state()
    {
        var prompt = Assistant.BuildPrompt("Qual é o seu nível de inglês (CEFR)?", "Idiomas: Inglês (fluente), Português (nativo)");
        Assert.Contains("never name a CEFR level (A1 to C2) the context does not state", prompt);
        Assert.Contains("\"fluente\" or \"fluent\" is not C1", prompt);
    }

    // Duas perguntas seguidas da entrevista foram respondidas com a mesma empresa e a mesma abertura: com histórico, o prompt
    // manda variar o exemplo; sem histórico não há o que repetir e a regra não entra.
    [Fact]
    public void Prompt_tells_the_model_not_to_repeat_earlier_answers_only_when_there_is_history()
    {
        var turns = new List<Assistant.Turn> { new("user", "Como você testa?"), new("assistant", "Na Codificar Sistemas eu testava antes do merge.") };
        Assert.Contains(Assistant.NoRepeatRule, Assistant.BuildPrompt("Cite um defeito importante.", "name: Ana Exemplo", turns));
        Assert.DoesNotContain(Assistant.NoRepeatRule, Assistant.BuildPrompt("Cite um defeito importante.", "name: Ana Exemplo"));
    }

    // As instruções mudaram em relação ao app Python (descontinuado): o fixture agora é o retrato do prompt do app nativo.
    [Fact]
    public void Prompt_matches_the_recorded_cases()
    {
        foreach (var item in Cases["prompts"]!.AsArray().OfType<JsonObject>())
        {
            var history = item["history"] is JsonArray turns ? turns.Select(t => new Assistant.Turn(t!["role"]!.GetValue<string>(), t["content"]!.GetValue<string>())).ToList() : null;
            var actual = Assistant.BuildPrompt(item["question"]!.GetValue<string>(), item["context"]!.GetValue<string>(), history);
            Assert.True(item["prompt"]!.GetValue<string>() == actual, "prompt do assistente difere do registrado");
        }
    }

    private (AiClient Client, FakeAiHandler Handler) Ai(Action<FakeAiHandler> script)
    {
        var handler = new FakeAiHandler();
        script(handler);
        return (new AiClient(new HttpClient(handler), null, null, new AiClientOptions { FallbackModels = [], RetryDelays = [], Pause = (_, _) => Task.CompletedTask }), handler);
    }

    [Fact]
    public async Task Answer_uses_the_panel_context_and_history_and_never_sends_the_key_in_the_prompt()
    {
        new Data.SettingsStore(_temp.Db).SetMany(new Dictionary<string, string> { ["candidate_name"] = "Ana Exemplo", ["candidate_city"] = "Belo Horizonte" });
        using (var c = _temp.Db.Open())
            c.Execute("INSERT INTO resumes(language,stored_path,file_sha256,analysis_summary,created_at,updated_at) VALUES('pt','x','s','Resumo curto','x','x')");
        var (client, handler) = Ai(h => h.Gemini("  Ana Exemplo \n"));
        var history = JsonNode.Parse("""[{"role":"user","content":"oi"},{"role":"assistant","content":"olá"}]""");
        var answer = await new Assistant(_temp.Db, client, _ => "SECRET-KEY-42").AnswerAsync("Qual é o seu nome?", history);
        Assert.Equal("Ana Exemplo", answer);
        var prompt = handler.Requests[0].Body["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("name: Ana Exemplo", prompt);
        Assert.Contains("Resume dossier (PT):\nResumo curto", prompt);
        Assert.Contains("Prior turns in this chat:\nUser: oi\nAssistant: olá", prompt);
        Assert.DoesNotContain("SECRET-KEY-42", prompt);
        Assert.Equal(0.2, handler.Requests[0].Body["generationConfig"]!["temperature"]!.GetValue<double>());
        Assert.Contains(_temp.Changes, c => c is Data.LogAppended);
    }

    [Theory]
    [InlineData("Qual é o seu e-mail?", true)]
    [InlineData("What is your phone number?", true)]
    [InlineData("Qual sua pretensão salarial?", true)]
    [InlineData("Quantos anos de experiência você tem com a sua cidade natal?", false)]
    [InlineData("Como você garante a qualidade? Descreva seu email de trabalho.", false)]
    [InlineData("Como você lida com prazos?", false)]
    public void Only_short_registration_questions_skip_the_resumes(string question, bool expected) =>
        Assert.Equal(expected, Assistant.IsProfileQuestion(question));

    [Fact]
    public void Prompt_history_keeps_only_the_latest_turns_and_cuts_each_one()
    {
        var turns = Enumerable.Range(1, 10).Select(i => new Assistant.Turn(i % 2 == 1 ? "user" : "assistant", $"t{i}" + new string('x', 2000))).ToList();
        var trimmed = Assistant.TrimHistory(turns);
        Assert.Equal(Assistant.PromptHistoryTurns, trimmed.Count);
        Assert.StartsWith("t5", trimmed[0].Content);
        Assert.All(trimmed, t => Assert.True(t.Content.Length <= Assistant.PromptHistoryChars));
    }

    [Fact]
    public async Task A_registration_question_is_answered_from_the_profile_and_only_retried_with_the_resumes_when_it_is_missing()
    {
        new Data.SettingsStore(_temp.Db).SetMany(new Dictionary<string, string> { ["candidate_name"] = "Ana Exemplo", ["candidate_email"] = "ana@example.test" });
        using (var c = _temp.Db.Open())
            c.Execute("INSERT INTO resumes(language,stored_path,file_sha256,analysis_summary,created_at,updated_at) VALUES('pt','x','s','Resumo curto','x','x')");
        var (client, handler) = Ai(h => h.Gemini("ana@example.test"));
        var assistant = new Assistant(_temp.Db, client, _ => "k");
        Assert.Equal("ana@example.test", await assistant.AnswerAsync("Qual é o seu e-mail?"));
        var light = handler.Requests[0].Body["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("email: ana@example.test", light);
        Assert.DoesNotContain("Resume dossier", light);
        Assert.Single(handler.Requests);

        var (second, again) = Ai(h => h.Gemini("FALTA: telefone").Gemini("(31) 99999-0000"));
        Assert.Equal("(31) 99999-0000", await new Assistant(_temp.Db, second, _ => "k").AnswerAsync("Qual é o seu telefone?"));
        Assert.Equal(2, again.Requests.Count);
        Assert.DoesNotContain("Resume dossier", again.Requests[0].Body["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>());
        Assert.Contains("Resume dossier (PT)", again.Requests[1].Body["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Answer_reports_which_model_wrote_it_including_a_fallback()
    {
        var (client, _) = Ai(h => h.Gemini("Ana"));
        var main = await new Assistant(_temp.Db, client, _ => "k").AnswerWithModelAsync("Qual é o seu nome?");
        Assert.Equal(new Assistant.Answer("Ana", "gemini/gemini-3.5-flash-lite"), main);
        Assert.Contains(_temp.Changes, c => c is Data.LogAppended);
        Assert.Contains("(gemini/gemini-3.5-flash-lite)", _temp.Scalar<string>("SELECT message FROM event_logs ORDER BY id DESC LIMIT 1"));

        // O Gemini cai e o último recurso (TokenHarbor) responde: o rótulo precisa dizer isso.
        var handler = new FakeAiHandler().Reply(503, "{}")
            .Reply(200, """{"choices":[{"message":{"content":"Ana"},"finish_reason":"stop"}]}""");
        var fallback = new AiClient(new HttpClient(handler), null, () => ("TH-KEY", ["deepseek-v4.1-flash:free"]),
            new AiClientOptions { FallbackModels = [], RetryDelays = [], Pause = (_, _) => Task.CompletedTask });
        var reply = await new Assistant(_temp.Db, fallback, _ => "k").AnswerWithModelAsync("Qual é o seu nome?");
        Assert.Equal("tokenharbor/deepseek-v4.1-flash:free", reply.Model);
    }

    [Fact]
    public async Task Answer_validates_the_question_and_the_key_before_calling_the_ai()
    {
        var (client, handler) = Ai(_ => { });
        var assistant = new Assistant(_temp.Db, client, _ => "");
        Assert.Equal("Cole a pergunta do formulário.", (await Assert.ThrowsAsync<ActionException>(() => assistant.AnswerAsync("  "))).Message);
        Assert.Equal("Pergunta muito longa (máx. 4000 caracteres).", (await Assert.ThrowsAsync<ActionException>(() => assistant.AnswerAsync(new string('x', 4001)))).Message);
        Assert.Equal("IA indisponível: chave não configurada.", (await Assert.ThrowsAsync<AiUnavailableException>(() => assistant.AnswerAsync("oi"))).Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Empty_ai_reply_is_an_error_and_long_replies_are_cut_to_2000_characters()
    {
        var (client, _) = Ai(h => h.Gemini(new string('a', 2500)));
        Assert.Equal(2000, (await new Assistant(_temp.Db, client, _ => "k").AnswerAsync("oi")).Length);
        // Vazio: erro de IA indisponível (a tela mostra o motivo), não um "A IA não retornou resposta." sem pista.
        // Com mais modelos na cadeia, o vazio passa para o próximo (ver AiClientTests).
        var (blank, _) = Ai(h => h.Gemini("   "));
        var ex = await Assert.ThrowsAsync<AiResponseException>(() => new Assistant(_temp.Db, blank, _ => "k").AnswerAsync("oi"));
        Assert.Contains("nenhum modelo respondeu", ex.Message);
    }
}
