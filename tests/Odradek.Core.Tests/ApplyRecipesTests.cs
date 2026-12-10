using System.Text.Json.Nodes;
using Odradek.Core.Apply;

namespace Odradek.Core.Tests;

/// <summary>O livro de receitas: o que se anota, quando passa a valer, o modo sombra e o único passo executado (clique de navegação na página da vaga).</summary>
public class ApplyRecipesTests
{
    private static readonly List<CandidateFact> Facts = [new("cfg:first_name", "First name", "Ana"), new("cfg:candidate_email", "Email", "ana@example.com")];
    private static readonly JsonObject Prefill = new() { ["profile"] = new JsonObject { ["firstName"] = "Ana" } };

    private static RecipeObservation Obs(string label = "email", string op = "fill", string source = "fact:cfg:candidate_email", string kind = "text") =>
        new("acme.test", kind, label, op, source, "form");

    private static PageElement El(string id, string kind, string label, string value = "", bool disabled = false) => new(id, kind, label, Value: value, Disabled: disabled);

    // ------------------------------------------------------------ o que se anota

    [Fact]
    public void The_label_key_ignores_case_accents_asterisks_and_punctuation()
    {
        Assert.Equal(ApplyRecipes.LabelKey("First name *"), ApplyRecipes.LabelKey("first   NAME"));
        Assert.Equal(ApplyRecipes.LabelKey("Disponibilidade para início:"), ApplyRecipes.LabelKey("disponibilidade para inicio"));
    }

    [Fact]
    public void A_fact_fill_is_noted_by_label_and_fact_never_by_id_or_value()
    {
        var element = El("f0e12", "text", "Email *");
        var seen = ApplyRecipes.Observe(new ApplyAction("fill", "f0e12", "ana@example.com", "fact:cfg:candidate_email"), element, "https://jobs.acme.test/1/apply", "form")!;
        Assert.Equal(new RecipeObservation("acme.test", "text", "email", "fill", "fact:cfg:candidate_email", "form"), seen);
        Assert.DoesNotContain("f0e12", seen.ToString());
        Assert.DoesNotContain("ana@example.com", seen.ToString());
    }

    [Theory]
    [InlineData("Pretensão salarial (R$)")]
    [InlineData("Quantos anos de experiência você tem com C#?")]
    [InlineData("Você tem visto de trabalho para os EUA?")]
    public void Salary_years_and_work_authorization_are_noted_only_as_a_question_for_the_user(string label)
    {
        var seen = ApplyRecipes.Observe(new ApplyAction("fill", "f0e1", "1500", "user"), El("f0e1", "text", label), "https://jobs.acme.test/1", "form")!;
        Assert.Equal(("answer", "ask"), (seen.Op, seen.Source));
    }

    [Fact]
    public void Answers_from_the_user_or_the_assistant_are_noted_without_the_answer()
    {
        var seen = ApplyRecipes.Observe(new ApplyAction("choose", "f0e4", "Yes", "assistant"), El("f0e4", "radio", "Do you have a driver's license? *"), "https://jobs.acme.test/1", "form")!;
        Assert.Equal(("answer", "answer"), (seen.Op, seen.Source));
        Assert.DoesNotContain("Yes", seen.ToString());
    }

    [Theory]
    [InlineData("submit", "button", "Submit application")]
    [InlineData("click", "button", "Submit application")]
    [InlineData("click", "button", "Enviar sua candidatura")]
    [InlineData("click", "button", "Sim")]
    [InlineData("click", "text", "Avançar")]
    public void Sending_ambiguous_answers_and_non_buttons_are_never_noted(string op, string kind, string label)
    {
        Assert.Null(ApplyRecipes.Observe(new ApplyAction(op, "f0e7"), El("f0e7", kind, label), "https://jobs.acme.test/1", "form"));
    }

    [Fact]
    public void Navigation_clicks_and_resume_uploads_are_noted_and_prefix_rewrites_are_not()
    {
        Assert.Equal(("click", "nav"), ApplyRecipes.Observe(new ApplyAction("click", "f0e1"), El("f0e1", "button", "Avançar"), "https://jobs.acme.test/1", "form") is { } nav ? (nav.Op, nav.Source) : ("", ""));
        Assert.Equal(("upload", "resume"), ApplyRecipes.Observe(new ApplyAction("upload", "f0e6", "resume", "resume"), El("f0e6", "file", "Resume"), "https://jobs.acme.test/1", "form") is { } up ? (up.Op, up.Source) : ("", ""));
        Assert.Null(ApplyRecipes.Observe(new ApplyAction("fill", "f0e2", "x", "page"), El("f0e2", "text", "LinkedIn"), "https://jobs.acme.test/1", "form"));
        Assert.Null(ApplyRecipes.Observe(new ApplyAction("fill", "f0e2", "x", "fact:cfg:a"), null, "https://jobs.acme.test/1", "form"));
    }

    // ------------------------------------------------------------ quando passa a valer

    [Fact]
    public void A_recipe_needs_two_different_jobs_before_it_is_trusted()
    {
        using var t = new TempDb();
        var book = new ApplyRecipes(t.Db);
        book.Confirm(10, [Obs()]);
        Assert.Empty(book.TrustedFor("acme.test"));
        book.Confirm(10, [Obs()]); // a mesma vaga de novo não conta
        Assert.Empty(book.TrustedFor("acme.test"));
        book.Confirm(11, [Obs()]);
        var trusted = Assert.Single(book.TrustedFor("acme.test"));
        Assert.Equal(2, trusted.Confirmations);
        Assert.Empty(book.TrustedFor("other.test")); // vale só no site em que foi vista
    }

    [Fact]
    public void Three_failures_turn_a_recipe_off_until_a_job_confirms_it_again()
    {
        using var t = new TempDb();
        var book = new ApplyRecipes(t.Db);
        book.Confirm(10, [Obs()]);
        book.Confirm(11, [Obs()]);
        book.Fail(Obs());
        book.Fail(Obs());
        Assert.Single(book.TrustedFor("acme.test"));
        book.Fail(Obs());
        Assert.Empty(book.TrustedFor("acme.test"));
        book.Confirm(12, [Obs()]);
        Assert.Single(book.TrustedFor("acme.test"));
    }

    // ------------------------------------------------------------ a proposta

    private static List<Recipe> Trusted(params RecipeObservation[] items) =>
        items.Select((o, i) => new Recipe(i + 1, o.Domain, o.Kind, o.Label, o.Op, o.Source, o.PageKind, 2, 0, true)).ToList();

    [Fact]
    public void The_proposal_covers_only_what_is_still_missing_and_never_proposes_sending()
    {
        var page = new PageSnapshot("https://jobs.acme.test/1/apply", "Apply", "", [
            El("a1", "text", "Email *"),                       // vazio: entra
            El("a2", "text", "First name", value: "Ana"),       // já preenchido: fora
            El("a3", "file", "Resume"),                         // vazio: entra
            El("a4", "button", "Avançar"),                      // navegação: entra
            El("a5", "button", "Submit application"),           // envio: nunca
            El("a6", "text", "Email *", disabled: true),        // desabilitado: fora
        ], []);
        var book = Trusted(Obs(), Obs("first name", source: "fact:cfg:first_name"), Obs("resume", "upload", "resume", "file"), Obs("avancar", "click", "nav", "button"),
            Obs("submit application", "click", "nav", "button"));
        var step = ApplyRecipes.Propose(book, page, Facts);
        // O botão de envio vem de uma receita adulterada no banco: a proposta já não o inclui.
        Assert.Equal(["fill a1", "upload a3", "click a4"], step.Actions.Select(a => $"{a.Op} {a.Id}"));
        var checkedStep = ActionValidator.Validate(step, page, Facts, allowConsent: false);
        Assert.Null(checkedStep.Submit);
        Assert.Equal(["click|avancar", "fill|email", "upload|resume"], ApplyRecipes.Signature(checkedStep, page).Order());
    }

    [Fact]
    public void A_recipe_for_a_fact_the_candidate_does_not_have_proposes_nothing()
    {
        var page = new PageSnapshot("https://jobs.acme.test/1/apply", "Apply", "", [El("a1", "text", "Email *")], []);
        Assert.Empty(ApplyRecipes.Propose(Trusted(Obs(source: "fact:cfg:gone")), page, Facts).Actions);
    }

    [Fact]
    public void The_comparison_says_whether_the_recipes_cover_the_step()
    {
        var covers = ApplyRecipes.Compare(["fill|email"], ["fill|email", "click|avancar"]);
        Assert.True(covers.Covers);
        Assert.True(covers.Diverges);
        var misses = ApplyRecipes.Compare(["fill|email", "answer|visto"], ["fill|email"]);
        Assert.False(misses.Covers);
        Assert.Equal(["answer|visto"], misses.OnlyAi);
        Assert.False(ApplyRecipes.Compare([], ["fill|email"]).Covers); // a IA não decidiu nada: nada a poupar
    }

    // ------------------------------------------------------------ o agente

    private static Task<(JsonObject, string)> Script(string prompt, JsonObject schema, CancellationToken ct)
    {
        JsonObject Action(string op, string id, string fact = "", string value = "") => new() { ["op"] = op, ["id"] = id, ["fact"] = fact, ["option"] = "", ["value"] = value };
        JsonObject reply;
        if (prompt.Contains("| Apply for this job |")) reply = new JsonObject { ["page_kind"] = "posting", ["notes"] = "open form", ["actions"] = new JsonArray(Action("click", "f0e1")) };
        else if (prompt.Contains("| Submit application |"))
            reply = new JsonObject
            {
                ["page_kind"] = "form", ["notes"] = "fill",
                ["actions"] = new JsonArray(Action("fill", "f0e3", "cfg:candidate_email"), Action("answer", "f0e4"), Action("answer", "f0e5"), Action("upload", "f0e6", value: "resume"), Action("submit", "f0e7")),
            };
        else reply = new JsonObject { ["page_kind"] = "other", ["notes"] = "", ["actions"] = new JsonArray() };
        return Task.FromResult((reply, "gemini/test"));
    }

    private static Task<(string, string)> Assistant(string question, CancellationToken ct) =>
        Task.FromResult(question.Contains("license") ? ("Yes", "gemini/test") : ("MISSING: earliest start date", "gemini/test"));

    private static async Task<(AgentOutcome Outcome, List<string> Log, FakeSession Session)> Run(ApplyRecipes? book, long jobId, bool withStartDate = true)
    {
        var session = new FakeSession();
        var log = new List<string>();
        var agent = new ApplyAgent(session, Script, new ApplyAnswers(Assistant, withStartDate ? [(7, "Earliest start date *", "Imediato")] : []), Facts, Prefill,
            new ApplyFiles("C:/x/CV_Ana_PT.pdf", null), new ApplyAgentOptions { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero }, log.Add, (_, _) => { },
            recipes: book).ForRun(jobId);
        var outcome = await agent.RunAsync(new ApplyJob(jobId, jobId, "Engineer", "Acme", "https://jobs.acme.test/1", "Build things."), default);
        return (outcome, log, session);
    }

    [Fact]
    public async Task A_run_that_ends_in_a_question_confirms_nothing()
    {
        using var t = new TempDb();
        var book = new ApplyRecipes(t.Db);
        var (outcome, _, _) = await Run(book, 10, withStartDate: false);
        Assert.Equal(ApplyStates.Question, outcome.State);
        Assert.Empty(book.All());
    }

    [Fact]
    public async Task Two_submitted_runs_make_trusted_recipes_that_hold_no_data()
    {
        using var t = new TempDb();
        var book = new ApplyRecipes(t.Db);
        Assert.Equal(ApplyStates.Submitted, (await Run(book, 10)).Outcome.State);
        Assert.Empty(book.TrustedFor("acme.test")); // uma vaga só não basta
        var (second, log, _) = await Run(book, 11);
        Assert.Equal(ApplyStates.Submitted, second.State);
        Assert.Contains(log, l => l.StartsWith("Receitas:") && l.Contains("anotado(s)"));

        var trusted = book.TrustedFor("acme.test");
        Assert.Contains(trusted, r => r is { Kind: "link", Op: "click", Source: "nav" });
        Assert.Contains(trusted, r => r is { Op: "fill", Source: "fact:cfg:candidate_email" });
        Assert.Contains(trusted, r => r is { Op: "answer", Source: "answer" });
        Assert.Contains(trusted, r => r is { Op: "upload", Source: "resume" });
        Assert.DoesNotContain(trusted, r => r.Op == "submit" || r.Label.Contains("submit"));
        // Nada de id, valor digitado nem resposta no que foi gravado.
        var everything = string.Join('\n', book.All().Select(r => r.ToString()));
        Assert.DoesNotContain("f0e", everything);
        Assert.DoesNotContain("ana@example.com", everything);
        Assert.DoesNotContain("Imediato", everything);
    }

    [Fact]
    public async Task A_trusted_posting_click_runs_without_the_ai_and_the_rest_stays_in_shadow()
    {
        using var t = new TempDb();
        var book = new ApplyRecipes(t.Db);
        await Run(book, 10);
        await Run(book, 11);

        var withBook = await Run(book, 12);
        var without = await Run(null, 13);

        Assert.Equal(ApplyStates.Submitted, withBook.Outcome.State);
        Assert.Equal(without.Session.Log.Where(l => !l.StartsWith("goto")), withBook.Session.Log.Where(l => !l.StartsWith("goto"))); // as mesmas ações, na mesma ordem
        Assert.Contains(withBook.Log, l => l.Contains("(receita): clique em \"Apply for this job\"") && l.Contains("sem chamar a IA"));
        Assert.DoesNotContain(withBook.Log, l => l.Contains("(posting):")); // a IA não foi chamada na página da vaga
        Assert.Contains(without.Log, l => l.Contains("(posting):"));
        Assert.Contains(withBook.Log, l => l.StartsWith("Receitas (sombra):")); // o formulário continua só comparado
        Assert.DoesNotContain(without.Log, l => l.Contains("sombra"));
    }

    [Fact]
    public async Task A_recipe_click_that_does_not_change_the_page_hands_the_step_to_the_ai_and_loses_trust()
    {
        using var t = new TempDb();
        var book = new ApplyRecipes(t.Db);
        await Run(book, 10);
        await Run(book, 11);

        // O clique não leva a lugar nenhum: a página da vaga continua igual.
        var session = new FakeSession();
        var stuckPage = new PageSnapshot("https://jobs.acme.test/1", "Engineer", "Engineer at Acme", [new("f0e1", "link", "Apply for this job")], []);
        session.Custom = _ => stuckPage;
        var log = new List<string>();
        var agent = new ApplyAgent(session, Script, new ApplyAnswers(Assistant, []), Facts, Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero, MaxSteps = 4 }, log.Add, (_, _) => { }, recipes: book).ForRun(14);
        await agent.RunAsync(new ApplyJob(14, 14, "Engineer", "Acme", "https://jobs.acme.test/1", ""), default);

        Assert.Single(log, l => l.Contains("(receita):"));
        Assert.Contains(log, l => l.Contains("não mudou a página; a IA decide"));
        Assert.Contains(log, l => l.Contains("(posting):"));
        Assert.Equal(1, book.All().Single(r => r is { Kind: "link", Op: "click" }).Failures);
    }

    [Fact]
    public void The_recipe_click_needs_a_posting_page_without_a_form_window_or_password()
    {
        var recipe = new Recipe(1, "acme.test", "link", "apply for this job", "click", "nav", "posting", 2, 0, true);
        var formRecipe = recipe with { Id = 2, Kind = "button", Label = "continuar", PageKind = "form" };
        PageSnapshot Page(PageElement[] elements, string overlay = "", bool password = false) =>
            new("https://jobs.acme.test/1", "", "", elements, [], password, Overlay: overlay);
        var apply = new PageElement("f0e1", "link", "Apply for this job");

        Assert.Equal("f0e1", ApplyRecipes.PostingClick([recipe], Page([apply]))!.Value.Action.Id);
        Assert.Equal("f0e1", ApplyRecipes.PostingClick([recipe], Page([apply, apply with { Id = "f0e9" }]))!.Value.Action.Id); // o mesmo botão duas vezes
        Assert.Null(ApplyRecipes.PostingClick([recipe], Page([apply, new("f0e2", "text", "Email *", Required: true)]))); // formulário
        Assert.Null(ApplyRecipes.PostingClick([recipe], Page([apply], overlay: "Cookies")));
        Assert.Null(ApplyRecipes.PostingClick([recipe], Page([apply], password: true)));
        Assert.Null(ApplyRecipes.PostingClick([recipe], Page([apply with { Covered = true }])));
        Assert.Null(ApplyRecipes.PostingClick([formRecipe], Page([new("f0e3", "button", "Continuar")]))); // receita de formulário: só sombra
    }

    [Fact]
    public async Task A_broken_recipe_book_never_breaks_the_application()
    {
        using var t = new TempDb();
        using (var connection = t.Db.Open()) Dapper.SqlMapper.Execute(connection, "DROP TABLE apply_recipes");
        var (outcome, log, _) = await Run(new ApplyRecipes(t.Db), 10);
        Assert.Equal(ApplyStates.Submitted, outcome.State);
        Assert.Contains(log, l => l.StartsWith("Receitas:") && !l.Contains("anotado(s)"));
    }
}
