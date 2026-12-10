using System.Text.Json.Nodes;
using Dapper;
using Odradek.Core.Ai;
using Odradek.Core.Apply;
using Odradek.Core.Candidate;
using Xunit;

namespace Odradek.Core.Tests;

/// <summary>Os erros da vaga 1223 (Affirm, formulário do Greenhouse) e da fila que parecia parada.</summary>
public class ApplyFormRulesTests
{
    private static readonly List<CandidateFact> Facts = [new("cfg:candidate_country", "Country", "Brasil"), new("cfg:first_name", "First name", "Ana")];
    private static readonly string[] States = ["Alabama", "Alaska", "California", "New York", "Texas", "Ontario", "Quebec"];

    private static PageSnapshot Page(params PageElement[] elements) => new("https://boards.greenhouse.io/acme/jobs/1", "Apply", "Application form", elements, []);
    private static AgentStep Step(params ApplyAction[] actions) => new("form", actions, "");

    [Theory]
    [InlineData("Brasil", "Brazil +55")]
    [InlineData("Brazil", "Brazil +55")]
    [InlineData("no", "No")]
    [InlineData("Freedonia", null)]
    public void An_option_is_found_in_other_spellings_and_never_guessed(string wanted, string? expected) =>
        Assert.Equal(expected, ActionValidator.PickOption(["Argentina +54", "Brazil +55", "British Indian Ocean Territory +246", "No", "North Carolina"], wanted));

    [Fact]
    public void The_country_the_site_writes_in_english_is_kept_when_the_profile_says_brasil()
    {
        var page = Page(new PageElement("f0e4", "combobox", "Country*", Required: true));
        var result = ActionValidator.Validate(Step(new ApplyAction("choose", "f0e4", "Brazil", "cfg:candidate_country")), page, Facts, false);
        Assert.Equal("Brazil", Assert.Single(result.Ready).Value);
        Assert.True(ActionValidator.AlreadyChosen(new PageElement("f0e4", "combobox", "Country*", Value: "Brazil +55"), "Brasil"));
    }

    [Fact]
    public async Task Sponsorship_questions_are_never_answered_for_the_user()
    {
        var question = new PageElement("f0e13", "combobox", "Do you require immigration sponsorship to work in the United States?*", Required: true, Options: ["Yes", "No"]);
        var result = ActionValidator.Validate(Step(new ApplyAction("choose", "f0e13", "No", "cfg:candidate_country")), Page(question), Facts, true);
        Assert.Empty(result.Ready);
        Assert.Equal("f0e13", Assert.Single(result.ToAnswer).Id);

        var asked = 0;
        Task<(string, string)> Assistant(string q, CancellationToken ct) { asked++; return Task.FromResult(("No", "x/y")); }
        var (answered, open) = await new ApplyAnswers(Assistant, [], allowConsent: true).ResolveAsync([question], "", default);
        Assert.Empty(answered);
        Assert.Equal(["Yes", "No"], Assert.Single(open).Options);
        Assert.Equal(0, asked);

        var (saved, _) = await new ApplyAnswers(Assistant, [(1, question.Label, "Yes")]).ResolveAsync([question], "", default);
        Assert.Equal("Yes", Assert.Single(saved).Action.Value);
        Assert.True(ActionValidator.IsWorkAuthorization("Você tem autorização para trabalhar nos EUA?"));
        Assert.False(ActionValidator.IsWorkAuthorization("Do you have a driver's license?"));
    }

    [Theory]
    [InlineData("Cover Letter Attach [cover_letter]", "resume", "cover_letter")]
    [InlineData("Resume/CV * Attach [resume]", "cover_letter", "resume")]
    [InlineData("Attach", "cover_letter", "cover_letter")]
    public void The_upload_section_decides_which_file_goes_in(string label, string proposed, string expected) =>
        Assert.Equal(expected, ActionValidator.UploadSlot(label, proposed));

    [Fact]
    public void Empty_required_fields_and_errors_block_the_submit()
    {
        var page = Page(
            new PageElement("a", "combobox", "Pronouns *", Required: true),
            new PageElement("b", "text", "Phone *", Required: true, Value: "1", Error: "Enter a valid number"),
            new PageElement("c", "combobox", "Country *", Required: true, Value: "Brazil +55"),
            new PageElement("d", "text", "Twitter"),
            new PageElement("e", "text", "Newsletter *", Required: true, Covered: true));
        // Uma barra fixa por cima não dispensa o campo; atrás de uma janela aberta ele não é deste formulário.
        Assert.Equal(["a", "b", "e"], ActionValidator.Blockers(page).Select(e => e.Id));
        Assert.Equal(["a", "b"], ActionValidator.Blockers(page with { Overlay = "Apply" }).Select(e => e.Id));
    }

    // Um "No" solto (Ashby desenha Sim/Não como botões) responderia o visto sem passar por nenhuma conferência.
    [Fact]
    public void A_lone_yes_or_no_button_is_never_clicked()
    {
        var page = Page(new PageElement("f0e22", "button", "No"), new PageElement("f0e30", "button", "Next"));
        var result = ActionValidator.Validate(Step(new ApplyAction("click", "f0e22"), new ApplyAction("click", "f0e30")), page, Facts, false);
        Assert.Equal("f0e30", Assert.Single(result.Ready).Id);
        Assert.Single(result.Rejected);

        var dialog = page with { Overlay = "Save your progress?" };
        Assert.Single(ActionValidator.Validate(Step(new ApplyAction("click", "f0e22")), dialog, Facts, false).Ready);
    }

    [Fact]
    public void Applications_are_split_by_what_the_user_has_to_do()
    {
        ApplyRun Run(long id, long job, string state, string jobStatus = "worth") =>
            new(id, job, state, "", "", "", 0, 1, "", "", "", "", false, "", "", "", "", null, JobStatus: jobStatus);
        var groups = ApplyQueue.Groups(
        [
            Run(1, 1, ApplyStates.Question), Run(2, 2, ApplyStates.AwaitingApproval), Run(3, 3, ApplyStates.NeedsLogin), Run(4, 4, ApplyStates.Stalled),
            Run(5, 5, ApplyStates.Pending), Run(6, 6, ApplyStates.Submitted, "applied"), Run(7, 7, ApplyStates.Manual, "applied"),
            Run(8, 8, ApplyStates.Failed, "ignored"), Run(9, 9, ApplyStates.Manual), Run(10, 9, ApplyStates.Pending), Run(11, 11, ApplyStates.Cancelled),
        ]);
        Assert.Equal(
            [ApplyGroup.Answer, ApplyGroup.Approve, ApplyGroup.SignIn, ApplyGroup.Finish, ApplyGroup.Queued, ApplyGroup.Sent,
             ApplyGroup.Sent, ApplyGroup.Closed, ApplyGroup.Closed, ApplyGroup.Queued, ApplyGroup.Closed],
            Enumerable.Range(1, 11).Select(id => groups[id]));
        Assert.Equal([0, 0, 0, 0, 1, 2, 2], new[] { ApplyGroup.Answer, ApplyGroup.Approve, ApplyGroup.SignIn, ApplyGroup.Finish, ApplyGroup.Queued, ApplyGroup.Sent, ApplyGroup.Closed }.Select(ApplyQueue.Rank));
    }

    [Fact]
    public async Task Stopped_applications_wait_and_what_was_waiting_for_the_user_keeps_waiting()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        long Run(int n)
        {
            using var connection = t.Db.Open();
            var job = connection.ExecuteScalar<long>(
                "INSERT INTO jobs(source,title,company,location,description,url,posted_at,first_seen_at,status,fingerprint) VALUES('t','Dev','Acme','','d','https://acme.test/' || @n,'2026-01-01','2026-01-01','worth',@n) RETURNING id", new { n });
            return store.Enqueue(job)!.Value;
        }
        var (filling, approving, asking) = (Run(1), Run(2), Run(3));
        store.SetState(filling, ApplyStates.Running);
        store.SetState(approving, ApplyStates.ConfirmSubmit);
        store.SetState(asking, ApplyStates.Question);
        foreach (var id in new[] { filling, approving, asking }) store.Hold(id);
        Assert.Equal([ApplyStates.Pending, ApplyStates.AwaitingApproval, ApplyStates.Question], new[] { filling, approving, asking }.Select(id => store.Get(id)!.State));

        // Sem navegador, uma candidatura reivindicada termina na hora em "Falhou": parada, ela nem é reivindicada.
        using var runner = new ApplyRunner(t.Db, new AiClient(new HttpClient()), _ => "", browsers: null);
        Assert.True(runner.Pause());
        runner.Start();
        await Task.Delay(300);
        Assert.Equal(ApplyStates.Pending, store.Get(filling)!.State);

        // "Retomar esta": só a escolhida anda; a outra pendente continua parada.
        var (other, chosen) = (Run(4), Run(5));
        Assert.True(runner.ResumeOne(chosen));
        for (var i = 0; i < 200 && store.Get(chosen)!.State != ApplyStates.Failed; i++) await Task.Delay(25);
        Assert.Equal([ApplyStates.Failed, ApplyStates.Pending, ApplyStates.Pending], new[] { chosen, other, filling }.Select(id => store.Get(id)!.State));
        Assert.True(runner.Paused);
        Assert.False(runner.ResumeOne(chosen)); // não está mais na fila

        // "Parar esta": com a fila retomada, a parada não começa.
        Assert.True(runner.StopOne(other));
        Assert.True(Odradek.Core.Data.QueuePause.IsHeld(store.Get(other)!.NextRunAt));

        runner.Unpause();
        for (var i = 0; i < 200 && store.Get(filling)!.State != ApplyStates.Failed; i++) await Task.Delay(25);
        Assert.Equal(ApplyStates.Failed, store.Get(filling)!.State);
        await Task.Delay(300);
        Assert.Equal(ApplyStates.Pending, store.Get(other)!.State);
        await runner.StopAsync();
    }

    [Fact]
    public void Bulk_cancel_of_applications_follows_the_marked_sections()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        long Run(int n, string state)
        {
            using var connection = t.Db.Open();
            var job = connection.ExecuteScalar<long>(
                "INSERT INTO jobs(source,title,company,location,description,url,posted_at,first_seen_at,status,fingerprint) VALUES('t','Dev','Acme','','d','https://acme.test/' || @n,'2026-01-01','2026-01-01','worth',@n) RETURNING id", new { n });
            var id = store.Enqueue(job)!.Value;
            if (state != ApplyStates.Pending) store.SetState(id, state);
            return id;
        }
        var (queued, asking, manual, sent) = (Run(1, ApplyStates.Pending), Run(2, ApplyStates.Question), Run(3, ApplyStates.Manual), Run(4, ApplyStates.Submitted));
        Assert.Equal([manual], ApplyQueue.Cancellable(store.List(), ["finish"]).Select(r => r.Id));

        var all = ApplyQueue.Cancellable(store.List(), ApplyQueue.CancelOptions.Select(o => o.Key).ToArray());
        Assert.Equal(new[] { queued, asking, manual }, all.Select(r => r.Id).Order());
        Assert.All(all, run => Assert.True(store.Dismiss(run.Id)));
        Assert.False(store.Dismiss(sent));
        Assert.Equal([ApplyStates.Cancelled, ApplyStates.Cancelled, ApplyStates.Cancelled, ApplyStates.Submitted],
            new[] { queued, asking, manual, sent }.Select(id => store.Get(id)!.State));
    }

    [Fact]
    public void A_name_pronunciation_field_does_not_get_the_name()
    {
        var page = Page(new PageElement("f0e11", "text", "Name Pronunciation"));
        var result = ActionValidator.Validate(Step(new ApplyAction("fill", "f0e11", "", "cfg:first_name")), page, Facts, false);
        Assert.Empty(result.Ready);
        Assert.Empty(result.ToAnswer);
    }

    [Fact]
    public void A_residence_list_without_the_candidates_place_excludes_them()
    {
        Assert.True(ResidenceRules.AsksResidence("Which U.S. State or Canadian Province do you reside in?*"));
        Assert.False(ResidenceRules.AsksResidence("Country*"));
        Assert.True(ResidenceRules.ExcludesCandidate(States, "Brasil"));
        Assert.False(ResidenceRules.ExcludesCandidate(States, "United States"));
        Assert.False(ResidenceRules.ExcludesCandidate([.. States, "I live outside the US and Canada"], "Brasil"));
        Assert.False(ResidenceRules.ExcludesCandidate(["Yes", "No"], "Brasil"));
        Assert.False(ResidenceRules.ExcludesCandidate(["Minas Gerais", "São Paulo", "Bahia", "Ceará", "Paraná"], "Brasil"));
    }

    private static ApplyAgent Agent(FakeSession session, Func<string, JsonObject> reply, ApplyAgentOptions? options = null, Action<string>? log = null) =>
        new ApplyAgent(session, (prompt, _, _) => Task.FromResult((reply(prompt), "x/y")), new ApplyAnswers((_, _) => Task.FromResult(("MISSING: x", "x/y")), []), Facts,
            new JsonObject { ["profile"] = new JsonObject { ["firstName"] = "Ana" } }, new ApplyFiles(null, null),
            options ?? new ApplyAgentOptions { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero }, log ?? (_ => { }), (_, _) => { }).ForRun(1);

    private static JsonObject Reply(string kind, params (string Op, string Id, string Fact, string Option)[] actions) => new()
    {
        ["page_kind"] = kind, ["notes"] = "",
        ["actions"] = new JsonArray(actions.Select(a => (JsonNode?)new JsonObject { ["op"] = a.Op, ["id"] = a.Id, ["fact"] = a.Fact, ["option"] = a.Option, ["value"] = "" }).ToArray()),
    };

    private static readonly ApplyJob Job = new(1, 1, "Engineer", "Acme", "https://jobs.acme.test/1", "Build things.");

    [Fact]
    public async Task A_choice_that_does_not_stick_never_reaches_the_approval()
    {
        var session = new FakeSession { Page = "form", Ignores = ["f0e8"] };
        session.Custom = s => Page(
            new PageElement("f0e8", "combobox", "Pronouns *", Required: true, Value: s.Values.GetValueOrDefault("f0e8", "")),
            new PageElement("f0e7", "button", "Submit application"));
        var approvals = 0;
        var log = new List<string>();
        var agent = new ApplyAgent(session, (_, _, _) => Task.FromResult((Reply("form", ("choose", "f0e8", "cfg:first_name", "Ana"), ("submit", "f0e7", "", "")), "x/y")),
            new ApplyAnswers((_, _) => Task.FromResult(("MISSING: x", "x/y")), []), Facts, new JsonObject { ["profile"] = new JsonObject { ["firstName"] = "Ana" } },
            new ApplyFiles(null, null), new ApplyAgentOptions { ConfirmBeforeSubmit = true, ActionPause = () => TimeSpan.Zero, ApprovalWait = TimeSpan.Zero },
            log.Add, (_, _) => { }, _ => { approvals++; return Task.CompletedTask; }).ForRun(1);

        var outcome = await agent.RunAsync(Job, default);

        Assert.Equal(ApplyStates.Stalled, outcome.State);
        Assert.Contains("Pronouns", outcome.Detail);
        Assert.Equal(0, approvals);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("submit"));
        Assert.Contains(log, l => l.StartsWith("Envio adiado"));
    }

    [Fact]
    public async Task A_form_that_only_takes_other_countries_discards_the_job()
    {
        var session = new FakeSession { Page = "form" };
        session.Custom = _ => Page(new PageElement("f0e15", "combobox", "Which U.S. State or Canadian Province do you reside in?*", Required: true, Options: States));

        var outcome = await Agent(session, _ => Reply("form")).RunAsync(Job, default);

        Assert.Equal(ApplyStates.Cancelled, outcome.State);
        Assert.True(outcome.Ineligible);

        var kept = new FakeSession { Page = "form", Custom = session.Custom };
        var asked = await Agent(kept, _ => Reply("form", ("answer", "f0e15", "", "")),
            new ApplyAgentOptions { DiscardIneligible = false, ActionPause = () => TimeSpan.Zero }).RunAsync(Job, default);
        Assert.Equal(ApplyStates.Question, asked.State);
    }

    [Fact]
    public void A_remote_job_only_within_the_country_of_employment_is_restricted()
    {
        var cfg = new Dictionary<string, string> { ["candidate_country"] = "Brasil", ["geo_eligibility_enabled"] = "1" };
        const string text = "Affirm is remote-first. Most roles can be done from almost anywhere within the country of employment.";
        JsonObject Stated(string country) => new() { ["workplace"] = "remote", ["job_country"] = country, ["foreign_eligibility"] = "unstated" };
        List<string> Blocks(string country, Dictionary<string, string> settings) =>
            JobAssessment.GeoBlocks(Stated(country), new AssessJob("Dev", "Acme", "Salt Lake City", text, "en"), settings, "en");

        Assert.Single(Blocks("United States", cfg));
        Assert.Empty(Blocks("Brazil", cfg));
        Assert.Empty(Blocks("United States", new Dictionary<string, string>(cfg) { [JobAssessment.RestrictionWarningKey] = "1" }));
    }

    [Fact]
    public void A_retry_by_the_user_skips_the_interval_clears_the_old_reason_and_renews_the_attempts()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        var first = store.Enqueue(t.AddJob())!.Value;
        var other = store.Enqueue(t.AddJob(title: "Other"))!.Value;
        var later = DateTime.UtcNow.AddSeconds(2);
        Assert.Null(store.ClaimNext(later, userRetriesOnly: true));

        Assert.Equal(first, store.ClaimNext(later)!.Id);
        store.SetState(first, ApplyStates.NeedsLogin, "linkedin.com precisa de login");
        Assert.True(store.Retry(first));
        var again = store.Get(first)!;
        Assert.Equal("pedida de novo por você", again.Detail);
        Assert.Equal(1, again.AttemptsAtRetry);
        Assert.Equal(first, store.ClaimNext(DateTime.UtcNow.AddSeconds(2), userRetriesOnly: true)!.Id);
        Assert.Null(store.ClaimNext(DateTime.UtcNow.AddSeconds(2), userRetriesOnly: true));
        Assert.Equal(ApplyStates.Pending, store.Get(other)!.State);
    }

    [Fact]
    public void The_queue_says_why_a_run_is_still_waiting()
    {
        var now = new DateTime(2026, 12, 8, 15, 40, 0, DateTimeKind.Utc);
        ApplyRun Run(long id, string state, DateTime? due = null, long priority = 0) =>
            new(id, id, state, "", "", "", 0, 0, "", "", "", "", false, "", Clock.ToIso(due ?? now.AddMinutes(-1)), "", "", null, $"Job {id}", "Acme", priority);
        var waiting = Run(1, ApplyStates.Pending);

        Assert.Equal("", ApplyQueue.WaitReason(waiting, [waiting], null, 3, now));
        Assert.StartsWith("intervalo entre envios", ApplyQueue.WaitReason(waiting, [waiting], now.AddMinutes(-1), 3, now));
        Assert.Equal("", ApplyQueue.WaitReason(Run(1, ApplyStates.Pending, priority: 1), [], now.AddMinutes(-1), 3, now));
        Assert.Contains("\"Job 2\", que aguarda a sua aprovação", ApplyQueue.WaitReason(waiting, [waiting, Run(2, ApplyStates.ConfirmSubmit)], null, 3, now));
        Assert.StartsWith("começa ", ApplyQueue.WaitReason(Run(1, ApplyStates.Pending, now.AddMinutes(10)), [], null, 3, now));
    }

    [Fact]
    public void An_ineligible_job_is_discarded_with_the_reason()
    {
        using var t = new TempDb();
        var job = t.AddJob();
        new ApplyStore(t.Db).MarkIneligible(job, "só quem mora nos EUA");
        Assert.Equal("ignored", t.Scalar<string>("SELECT status FROM jobs WHERE id=@job", new { job }));
        Assert.StartsWith("Descartada: só quem mora", t.Scalar<string>("SELECT notes FROM jobs WHERE id=@job", new { job }));
    }
}
