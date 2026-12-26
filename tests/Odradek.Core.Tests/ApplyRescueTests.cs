using System.Text.Json.Nodes;
using Odradek.Core.Apply;

namespace Odradek.Core.Tests;

/// <summary>O resgate com a IA: o que ela pode pedir (validador) e como o agente o usa antes de dar a candidatura como travada.</summary>
public class ApplyRescueTests
{
    private static readonly List<CandidateFact> Facts = [new("cfg:city", "Cidade", "Manaus"), new("cfg:email", "Email", "ana@example.com")];

    private static PageElement El(string id, string kind, string label, string Type = "", bool Disabled = false, IReadOnlyList<string>? Options = null) =>
        new(id, kind, label, Type: Type, Disabled: Disabled, Options: Options);

    private static PageSnapshot Page(params PageElement[] elements) => new("https://x.test/apply", "Apply", "texto", elements, []);

    private static JsonObject Reply(string status, string op = "none", string id = "", string fact = "", string text = "", double x = -1, double y = -1) => new()
    {
        ["status"] = status, ["notes"] = "n", ["op"] = op, ["id"] = id, ["fact"] = fact, ["x"] = x, ["y"] = y, ["text"] = text,
    };

    [Fact]
    public void A_skill_level_is_only_answered_by_the_user()
    {
        var level = new PageElement("r", "radio", "Asana", Required: true, Options: ["Nenhum", "Básico", "Intermediário", "Avançado"]);
        Assert.True(SensitiveFields.NeedsOwnAnswer(level));
        Assert.False(SensitiveFields.NeedsOwnAnswer(level with { Options = ["Nenhum", "Iniciante", "Fluente"] }));
    }

    [Fact]
    public void The_saved_solides_resume_is_read_only()
    {
        const string url = "https://perfil.vagas.solides.com.br/curriculo?vacancyId=1";
        var summary = new PageElement("s", "textarea", "Resumo profissional");
        var language = new PageElement("l", "radio", "Inglês", Options: ["Nenhum", "Básico", "Fluente"]);
        var level = new PageElement("n", "radio", "Asana", Required: true, Options: ["Nenhum", "Básico", "Intermediário", "Avançado"]);
        var salary = new PageElement("p", "text", "Pretensão Salarial *", Required: true);
        var remove = new PageElement("r", "button", "Remover todas as habilidades");
        var next = new PageElement("a", "button", "Avançar");
        var save = new PageElement("v", "button", "Salvar currículo");
        Assert.NotNull(SolidesResume.Refusal("fill", summary));
        Assert.NotNull(SolidesResume.Refusal("choose", language));
        Assert.NotNull(SolidesResume.Refusal("click", remove));
        Assert.Null(SolidesResume.Refusal("choose", level));
        Assert.Null(SolidesResume.Refusal("fill", salary));
        Assert.Null(SolidesResume.Refusal("click", next));

        var page = new PageSnapshot(url, "Currículo", "", [summary, level, save, next], []);
        var step = SolidesResume.Step(page)!;
        Assert.Equal(("click", "a"), (step.Actions[0].Op, step.Actions[0].Id));
        Assert.Null(SolidesResume.Step(page with { Overlay = "Vaga afirmativa" }));
        var last = page with { Elements = [save, new("f", "button", "Salvar e Finalizar")] };
        Assert.Equal(("submit", "f"), (SolidesResume.Step(last)!.Actions[0].Op, SolidesResume.Step(last)!.Actions[0].Id));
        Assert.Empty(SolidesResume.Missing(page));
        Assert.Single(SolidesResume.Missing(page with { Elements = [summary with { Error = "Este campo é obrigatório" }, level, salary] }));

        Assert.NotEmpty(Check(Reply("act", "click_point", x: 1, y: 1), page).Rejected);
        Assert.NotEmpty(Check(Reply("act", "type", "s", fact: Facts[0].Id), page).Rejected);
        Assert.Empty(Check(Reply("act", "click", "a"), page).Rejected);
    }

    [Fact]
    public void A_section_button_is_not_a_question()
    {
        // Vaga 3007 (Sólides): "Habilidades para a vaga" é o botão que abre a seção, não uma pergunta.
        var header = El("b", "button", "Habilidades para a vaga");
        var level = new PageElement("r", "radio", "Asana", Required: true, Options: ["Nenhum", "Básico"]);
        var handoff = Check(Reply("ask_user", id: "b"), Page(header, level));
        Assert.Equal("handoff", handoff.Status);
        Assert.Null(handoff.Question);
        var refused = Check(Reply("ask_user", id: "b"), Page(header));
        Assert.Null(refused.Question);
        Assert.NotEmpty(refused.Rejected);
    }

    private static RescueStep Check(JsonObject reply, PageSnapshot page, params string[] answered) =>
        ApplyRescue.Validate(reply, page, Facts, ApplyRescue.Allowed(Facts, answered), element => element.Label);

    // ------------------------------------------------------------ o que a IA pode pedir

    [Fact]
    public void Navigation_clicks_are_allowed()
    {
        var step = Check(Reply("act", "click", "f0e1"), Page(El("f0e1", "button", "Avançar")));
        Assert.Equal("", step.Rejected);
        Assert.Equal(new ApplyAction("click", "f0e1", Reason: "rescue"), Assert.Single(step.Actions).Page);
    }

    [Theory]
    [InlineData("Enviar candidatura")]
    [InlineData("Enviar sua candidatura")]
    [InlineData("Submit application")]
    [InlineData("Submit your application")]
    [InlineData("Finalizar")]
    public void The_button_that_sends_the_application_is_never_clicked(string label)
    {
        var step = Check(Reply("act", "click", "f0e1"), Page(El("f0e1", "button", label)));
        Assert.Contains("envia a candidatura", step.Rejected);
        Assert.Empty(step.Actions);
    }

    [Theory]
    [InlineData("Próximo")]
    [InlineData("Continuar inscrição")]
    [InlineData("Candidatar-se")]
    [InlineData("Enviar currículo")]
    public void Navigation_labels_that_look_like_sending_are_not_blocked(string label)
    {
        Assert.Equal("", Check(Reply("act", "click", "f0e1"), Page(El("f0e1", "button", label))).Rejected);
    }

    [Theory]
    [InlineData("radio")]
    [InlineData("checkbox")]
    [InlineData("select")]
    public void Controls_that_answer_a_question_are_not_clicked_by_the_rescue(string kind)
    {
        var step = Check(Reply("act", "click", "f0e1"), Page(El("f0e1", kind, "Tem visto de trabalho?", Options: ["Sim", "Não"])));
        Assert.Contains("ask_user", step.Rejected);
    }

    [Fact]
    public void A_fact_id_types_the_candidate_value_not_what_the_model_wrote()
    {
        var step = Check(Reply("act", "type", "f0e1", fact: "cfg:city", text: "Paris"), Page(El("f0e1", "text", "Cidade")));
        var action = Assert.Single(step.Actions).Page!;
        Assert.Equal(("fill", "Manaus", "fact:cfg:city"), (action.Op, action.Value, action.Source));
    }

    [Fact]
    public void Typing_that_comes_from_neither_a_fact_nor_an_answer_is_refused()
    {
        var step = Check(Reply("act", "type", "f0e1", text: "Paris"), Page(El("f0e1", "text", "Cidade")));
        Assert.Contains("não vem do perfil", step.Rejected);
        Assert.Empty(step.Actions);
    }

    [Fact]
    public void The_start_of_a_known_value_may_be_typed_to_filter_a_list()
    {
        var step = Check(Reply("act", "type", x: 400, y: 300, text: "Man"), Page());
        Assert.Equal("", step.Rejected);
        Assert.Equal(["click_point", "type"], step.Actions.Select(a => a.Direct!.Op));
        Assert.Equal("Man", step.Actions[1].Direct!.Text);
    }

    [Fact]
    public void An_answer_already_given_may_be_typed_and_picked()
    {
        Assert.Equal("", Check(Reply("act", "pick_option", text: "Imediato"), Page(), "Imediato").Rejected);
        Assert.NotEqual("", Check(Reply("act", "pick_option", text: "Imediato"), Page()).Rejected);
    }

    [Fact]
    public void Picking_an_option_that_answers_nothing_known_is_refused()
    {
        var step = Check(Reply("act", "pick_option", text: "Sim"), Page());
        Assert.Contains("use ask_user", step.Rejected);
    }

    [Fact]
    public void Picking_the_option_that_matches_a_fact_is_allowed_even_with_extra_words()
    {
        Assert.Equal("", Check(Reply("act", "pick_option", text: "Manaus, Amazonas"), Page()).Rejected);
    }

    [Theory]
    [InlineData("Pretensão salarial (R$)")]
    [InlineData("Quantos anos de experiência você tem com C#?")]
    public void Salary_and_years_always_go_to_the_user_even_with_a_fact(string label)
    {
        var step = Check(Reply("act", "type", "f0e1", fact: "cfg:city"), Page(El("f0e1", "text", label)));
        Assert.Contains("resposta sua", step.Rejected);
    }

    [Fact]
    public void Password_fields_are_never_typed_into()
    {
        var step = Check(Reply("act", "type", "f0e1", fact: "cfg:city"), Page(El("f0e1", "text", "Senha", Type: "password")));
        Assert.Contains("senha", step.Rejected);
    }

    [Theory]
    [InlineData("Enter")]
    [InlineData("Space")]
    [InlineData("Delete")]
    public void Keys_that_could_send_or_toggle_are_refused(string key)
    {
        Assert.Contains("não é permitida", Check(Reply("act", "press", text: key), Page()).Rejected);
    }

    [Theory]
    [InlineData("Escape")]
    [InlineData("ArrowDown")]
    [InlineData("tab")]
    public void Safe_keys_are_allowed(string key)
    {
        Assert.Equal("", Check(Reply("act", "press", text: key), Page()).Rejected);
    }

    [Fact]
    public void Disabled_and_missing_elements_are_refused()
    {
        Assert.Contains("desabilitado", Check(Reply("act", "click", "f0e1"), Page(El("f0e1", "button", "Avançar", Disabled: true))).Rejected);
        Assert.Contains("não existe", Check(Reply("act", "click", "zzz"), Page()).Rejected);
    }

    [Fact]
    public void Asking_the_user_carries_the_element_question_and_options()
    {
        var step = Check(Reply("ask_user", id: "f0e1"), Page(El("f0e1", "select", "Tem visto?", Options: ["Sim", "Não"])));
        Assert.Equal("ask_user", step.Status);
        Assert.Equal(("f0e1", "Tem visto?"), (step.Question!.ElementId, step.Question.Question));
        Assert.Equal(["Sim", "Não"], step.Question.Options);
        Assert.True(step.Question.Required);
    }

    [Fact]
    public void Scroll_needs_a_direction_and_coordinates_are_clamped()
    {
        Assert.NotEqual("", Check(Reply("act", "scroll", text: "sideways"), Page()).Rejected);
        Assert.Equal("", Check(Reply("act", "scroll", text: "down"), Page()).Rejected);
        var point = Check(Reply("act", "click_point", x: 5000, y: 20), Page()).Actions[0].Direct!;
        Assert.Equal((1000d, 20d), (point.X, point.Y));
    }

    // ------------------------------------------------------------ o laço, sem navegador

    private static Task<(JsonObject, string)> Idle(string prompt, JsonObject schema, CancellationToken ct) =>
        Task.FromResult((new JsonObject { ["page_kind"] = "other", ["notes"] = "", ["actions"] = new JsonArray() }, "m"));

    private static readonly ApplyJob Job = new(1, 1, "Engineer", "Acme", "https://jobs.acme.test/1", "Build things.");
    private static readonly JsonObject Prefill = new() { ["profile"] = new JsonObject { ["firstName"] = "Ana" } };

    private sealed class ScriptedEyes(params JsonObject[] replies)
    {
        public int Calls;
        public readonly List<string> Prompts = [];
        public Task<(JsonObject, string)> See(string prompt, byte[] png, JsonObject schema, CancellationToken ct)
        {
            Prompts.Add(prompt);
            var reply = replies[Math.Min(Calls++, replies.Length - 1)];
            return Task.FromResult((reply, "vision/test"));
        }
    }

    private static (ApplyAgent Agent, List<string> Log) Build(FakeSession session, ScriptedEyes? eyes)
    {
        var log = new List<string>();
        var rescue = eyes is null ? null : new ApplyRescue(eyes.See, log.Add, maxActions: 6, pause: () => TimeSpan.Zero);
        var agent = new ApplyAgent(session, Idle, new ApplyAnswers((_, _) => Task.FromResult(("0", "gemini/test")), []),
            [new("cfg:city", "Cidade", "Manaus")], Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero }, log.Add, (_, _) => { }, rescue: rescue).ForRun(1);
        return (agent, log);
    }

    [Fact]
    public async Task Without_the_rescue_a_page_that_never_changes_stalls_as_before()
    {
        var (agent, _) = Build(new FakeSession(), null);
        var outcome = await agent.RunAsync(Job, default);
        Assert.Equal(ApplyStates.Stalled, outcome.State);
        Assert.DoesNotContain("resgate", outcome.Detail);
    }

    [Fact]
    public async Task The_rescue_clicks_what_the_agent_could_not_and_the_run_goes_on()
    {
        var session = new FakeSession();
        var eyes = new ScriptedEyes(Reply("act", "click", "f0e1"), Reply("done"));
        var (agent, log) = Build(session, eyes);

        var outcome = await agent.RunAsync(Job, default);

        Assert.Contains(session.Log, l => l == "click f0e1 "); // a página da vaga foi para o formulário pelo clique do resgate
        Assert.Contains(log, l => l.StartsWith("Resgate funcionou"));
        // Depois do resgate o laço normal seguiu até a página do formulário e, com a IA ociosa, travou de novo ali: aí entra o 2º e último
        // resgate (que só repete "done" sem a página mudar, então não conta). 2 chamadas no primeiro + 1 no segundo.
        Assert.Equal(3, eyes.Calls);
        Assert.Equal(2, log.Count(l => l.StartsWith("Resgate com a IA (")));
        Assert.Equal(ApplyStates.Stalled, outcome.State);
        Assert.Contains("resgate com a IA", outcome.Detail);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("submit", StringComparison.Ordinal)); // o resgate nunca envia
    }

    [Fact]
    public async Task The_prompt_shows_the_reason_the_facts_and_never_the_cover_letter()
    {
        var session = new FakeSession();
        var eyes = new ScriptedEyes(Reply("give_up"));
        var log = new List<string>();
        var rescue = new ApplyRescue(eyes.See, log.Add, maxActions: 6, pause: () => TimeSpan.Zero);
        await new ApplyAgent(session, Idle, new ApplyAnswers((_, _) => Task.FromResult(("0", "gemini/test")), []),
            [new("cfg:city", "Cidade", "Manaus"), new("cover_letter", "Carta", "texto secreto da carta")], Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero }, log.Add, (_, _) => { }, rescue: rescue).ForRun(1)
            .RunAsync(Job, default);

        var prompt = Assert.Single(eyes.Prompts);
        Assert.Contains("a página não mudou", prompt);
        Assert.Contains("cfg:city | Cidade | Manaus", prompt);
        Assert.DoesNotContain("texto secreto da carta", prompt);
    }

    [Fact]
    public async Task When_the_ai_gives_up_the_run_stalls_and_says_why()
    {
        var (agent, log) = Build(new FakeSession(), new ScriptedEyes(Reply("give_up")));
        var outcome = await agent.RunAsync(Job, default);
        Assert.Equal(ApplyStates.Stalled, outcome.State);
        Assert.Contains("resgate com a IA", outcome.Detail);
        Assert.Contains(log, l => l.StartsWith("Resgate não resolveu"));
    }

    // Vaga 2764 (Sólides): o resgate fechou a janela e o 503 na rodada seguinte jogava o avanço fora.
    [Fact]
    public async Task An_outage_after_the_rescue_changed_the_page_keeps_the_run_going()
    {
        var session = new FakeSession();
        var log = new List<string>();
        var calls = 0;
        var rescue = new ApplyRescue((_, _, _, _) => calls++ == 0 ? Task.FromResult((Reply("act", "click", "f0e1"), "m"))
            : throw new Odradek.Core.Ai.AiUnavailableException("503"), log.Add, maxActions: 6, pause: () => TimeSpan.Zero);
        await Assert.ThrowsAsync<Odradek.Core.Ai.AiUnavailableException>(() => Agent(session, rescue, log).RunAsync(Job, default));

        // O primeiro resgate contou como avanço; o segundo, sem nada destravado, devolve a queda à fila.
        Assert.Contains(log, l => l.StartsWith("Resgate funcionou"));
    }

    [Fact]
    public async Task An_outage_before_any_progress_goes_back_to_the_queue()
    {
        var log = new List<string>();
        var rescue = new ApplyRescue((_, _, _, _) => throw new Odradek.Core.Ai.AiUnavailableException("503"), log.Add, maxActions: 6, pause: () => TimeSpan.Zero);
        await Assert.ThrowsAsync<Odradek.Core.Ai.AiUnavailableException>(() => Agent(new FakeSession(), rescue, log).RunAsync(Job, default));
        Assert.DoesNotContain(log, l => l.StartsWith("Resgate funcionou"));
    }

    [Fact]
    public async Task A_covered_click_with_no_known_window_saves_the_page_once()
    {
        var session = new FakeSession
        {
            Custom = _ => new PageSnapshot("https://jobs.acme.test/1/apply", "Apply", "", [new("f0e7", "button", "Avançar", Covered: true)], []),
            Html = "<html></html>",
        };
        var saved = new List<string>();
        var agent = new ApplyAgent(session, (_, _, _) => Task.FromResult((new JsonObject
        {
            ["page_kind"] = "form", ["notes"] = "",
            ["actions"] = new JsonArray(new JsonObject { ["op"] = "click", ["id"] = "f0e7", ["fact"] = "", ["option"] = "", ["value"] = "" }),
        }, "m")), new ApplyAnswers((_, _) => Task.FromResult(("0", "gemini/test")), []), [], Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, _ => { }, (_, _) => { }, saveDiagnostic: (name, _) => saved.Add(name)).ForRun(1);

        await agent.RunAsync(Job, default);

        Assert.Single(saved, name => name.StartsWith("pagina-coberta-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_outage_after_submitting_never_requeues_the_run()
    {
        var session = new FakeSession
        {
            Custom = _ => new PageSnapshot("https://jobs.acme.test/1/apply", "Apply", "", [new("f0e7", "button", "Submit application")], []),
        };
        var rescue = new ApplyRescue((_, _, _, _) => throw new Odradek.Core.Ai.AiUnavailableException("503"), _ => { }, maxActions: 6, pause: () => TimeSpan.Zero);
        var agent = new ApplyAgent(session, (_, _, _) => Task.FromResult((new JsonObject
        {
            ["page_kind"] = "form", ["notes"] = "",
            ["actions"] = new JsonArray(new JsonObject { ["op"] = "submit", ["id"] = "f0e7", ["fact"] = "", ["option"] = "", ["value"] = "" }),
        }, "m")), new ApplyAnswers((_, _) => Task.FromResult(("0", "gemini/test")), []), [], Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero }, _ => { }, (_, _) => { }, rescue: rescue).ForRun(1);

        var outcome = await agent.RunAsync(Job, default); // sem exceção: a fila não recomeça

        Assert.Contains(session.Log, l => l.StartsWith("submit", StringComparison.Ordinal));
        Assert.NotEqual(ApplyStates.Pending, outcome.State);
        Assert.Contains("resgate com a IA: a IA não respondeu", outcome.Detail); // o resgate rodou e caiu
    }

    private static ApplyAgent Agent(FakeSession session, ApplyRescue rescue, List<string> log) =>
        new ApplyAgent(session, Idle, new ApplyAnswers((_, _) => Task.FromResult(("0", "gemini/test")), []), [new("cfg:city", "Cidade", "Manaus")], Prefill,
            new ApplyFiles(null, null), new ApplyAgentOptions { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero }, log.Add, (_, _) => { }, rescue: rescue).ForRun(1);

    // Vaga 2764 (Sólides): o app enviou o currículo na importação opcional e o arquivo substituiria as formações cadastradas.
    [Fact]
    public void Solides_optional_import_and_the_replace_button_are_refused()
    {
        var page = new PageSnapshot("https://perfil.vagas.solides.com.br/curriculo", "Currículo", "",
            [new("f0e1", "file", "Importe o seu currículo Opcional"), new("f0e2", "button", "Importar novo arquivo"), new("f0e3", "button", "Cancelar")], []);
        var checkedStep = ActionValidator.Validate(new AgentStep("form", [new("upload", "f0e1", "resume", ""), new("click", "f0e2", "", ""), new("click", "f0e3", "", "")], ""), page, [], false);

        Assert.Equal("f0e3", Assert.Single(checkedStep.Ready).Id);
        Assert.Equal(2, checkedStep.Rejected.Count);
        Assert.NotEqual("", Check(Reply("act", "click", "f0e2"), page).Rejected);
    }

    [Fact]
    public async Task The_affirmative_vacancy_window_is_left_to_the_user()
    {
        var session = new FakeSession
        {
            Custom = _ => new PageSnapshot("https://perfil.vagas.solides.com.br/curriculo", "Currículo", "", [new("f0e7", "button", "Continuar")], [], Overlay: "Vaga afirmativa"),
        };
        var (agent, _) = Build(session, null);

        var outcome = await agent.RunAsync(Job, default);

        Assert.Equal(ApplyStates.Manual, outcome.State);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("click", StringComparison.Ordinal));
    }

    // Vaga 2766 (Sólides): "Avançar" mudou de id na segunda etapa e a IA só reescrevia o resumo.
    [Theory]
    [InlineData("click")]
    [InlineData("fill")]
    public async Task A_step_with_nothing_missing_still_advances(string stale)
    {
        var step = 1;
        var session = new FakeSession();
        session.Custom = s =>
        {
            if (s.Log.Any(l => l.StartsWith("click a1", StringComparison.Ordinal))) step = Math.Max(step, 2);
            if (s.Log.Any(l => l.StartsWith("click b1", StringComparison.Ordinal))) step = 3;
            return step switch
            {
                1 => new PageSnapshot("https://jobs.acme.test/1/apply", "Etapa 1", "", [new("a1", "button", "Avançar")], []),
                2 => new PageSnapshot("https://jobs.acme.test/1/apply", "Etapa 2", "", [new("f1", "textarea", "Resumo", Value: "pronto"), new("b1", "button", "Avançar")], []),
                _ => new PageSnapshot("https://jobs.acme.test/thanks", "Fim", "", [], []),
            };
        };
        var log = new List<string>();
        var agent = new ApplyAgent(session, (_, _, _) => Task.FromResult((new JsonObject
        {
            ["page_kind"] = "form", ["notes"] = "",
            ["actions"] = new JsonArray(new JsonObject { ["op"] = step == 1 ? "click" : stale, ["id"] = step == 1 || stale == "click" ? "a1" : "f1", ["fact"] = "", ["option"] = "", ["value"] = "" }),
        }, "m")), new ApplyAnswers((_, _) => Task.FromResult(("0", "gemini/test")), []), [], Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, log.Add, (_, _) => { }).ForRun(1);

        await agent.RunAsync(Job, default);

        Assert.Contains(session.Log, l => l.StartsWith("click b1", StringComparison.Ordinal));
        Assert.DoesNotContain(session.Log, l => l.StartsWith("submit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Solides_saved_profile_is_not_overwritten()
    {
        var session = new FakeSession
        {
            Custom = _ => new PageSnapshot("https://perfil.vagas.solides.com.br/curriculo", "Currículo", "", [
                new("f1", "textarea", "Resumo profissional", Value: ""), new("f2", "text", "Cargo", Value: "Analista")], []),
        };
        var log = new List<string>();
        var agent = new ApplyAgent(session, (_, _, _) => Task.FromResult((new JsonObject
        {
            ["page_kind"] = "form", ["notes"] = "",
            ["actions"] = new JsonArray(
                new JsonObject { ["op"] = "fill", ["id"] = "f1", ["fact"] = "cover_letter", ["option"] = "", ["value"] = "" },
                new JsonObject { ["op"] = "fill", ["id"] = "f2", ["fact"] = "cfg:role", ["option"] = "", ["value"] = "" }),
        }, "m")), new ApplyAnswers((_, _) => Task.FromResult(("MISSING", "gemini/test")), []),
            [new("cover_letter", "Carta", "Prezados, segue minha carta."), new("cfg:role", "Cargo", "Desenvolvedor")], Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, log.Add, (_, _) => { }).ForRun(1);

        await agent.RunAsync(Job, default);

        Assert.True(!session.Log.Any(l => l.StartsWith("fill", StringComparison.Ordinal)), string.Join(" / ", session.Log) + " ## " + string.Join(" / ", log));
        Assert.Contains(log, l => l.Contains("currículo salvo no site"));
    }

    [Theory]
    [InlineData(false, "click a")]
    [InlineData(true, "")]
    public async Task The_solides_resume_step_needs_no_ai_and_writes_nothing(bool refused, string clicked)
    {
        var session = new FakeSession
        {
            Custom = _ => new PageSnapshot("https://perfil.vagas.solides.com.br/curriculo", "Currículo", "", [
                new("s", "textarea", "Resumo profissional", Required: true, Error: refused ? "Este campo é obrigatório" : ""), new("a", "button", "Avançar")], []),
        };
        var asked = 0;
        var agent = new ApplyAgent(session, (_, _, _) => { asked++; throw new InvalidOperationException("sem IA nesta etapa"); },
            new ApplyAnswers((_, _) => Task.FromResult(("MISSING", "gemini/test")), []), [], Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, _ => { }, (_, _) => { }).ForRun(1);

        var outcome = await agent.RunAsync(Job, default);

        Assert.Equal(0, asked);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("fill") || l.StartsWith("prefill"));
        if (refused) { Assert.Equal(ApplyStates.Manual, outcome.State); Assert.Contains("Resumo profissional", outcome.Detail); }
        else Assert.Contains(session.Log, l => l.StartsWith(clicked));
    }

    [Fact]
    public async Task A_question_seen_by_the_rescue_goes_to_the_user()
    {
        var (agent, _) = Build(new FakeSession(), new ScriptedEyes(Reply("ask_user", id: "f0e9")));
        var outcome = await agent.RunAsync(Job, default);
        Assert.Equal(ApplyStates.Question, outcome.State);
        Assert.Equal("f0e9", Assert.Single(outcome.Questions).ElementId);
    }

    [Fact]
    public async Task Actions_that_change_nothing_end_the_rescue_after_two_tries()
    {
        var eyes = new ScriptedEyes(Reply("act", "press", text: "Escape"));
        var (agent, _) = Build(new FakeSession(), eyes);
        var outcome = await agent.RunAsync(Job, default);
        Assert.Equal(ApplyStates.Stalled, outcome.State);
        Assert.Equal(2, eyes.Calls);
    }

    [Fact]
    public async Task Insisting_on_forbidden_actions_ends_the_rescue_and_nothing_is_executed()
    {
        var session = new FakeSession();
        var eyes = new ScriptedEyes(Reply("act", "type", x: 100, y: 100, text: "Paris"));
        var (agent, log) = Build(session, eyes);
        var outcome = await agent.RunAsync(Job, default);
        Assert.Equal(ApplyStates.Stalled, outcome.State);
        Assert.Equal(3, eyes.Calls);
        Assert.Empty(session.RescueActions);
        Assert.Equal(3, log.Count(l => l.Contains("ignorado:")));
    }

    [Fact]
    public async Task Point_actions_and_typing_reach_the_session_in_order()
    {
        var session = new FakeSession();
        var eyes = new ScriptedEyes(Reply("act", "type", x: 400, y: 300, text: "Man"), Reply("give_up"));
        var (agent, _) = Build(session, eyes);
        await agent.RunAsync(Job, default);
        Assert.Equal(["click_point", "type"], session.RescueActions.Select(a => a.Op));
        Assert.Equal((400d, 300d), (session.RescueActions[0].X, session.RescueActions[0].Y));
    }
}
