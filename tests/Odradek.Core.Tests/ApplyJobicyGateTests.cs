using Odradek.Core.Apply;

namespace Odradek.Core.Tests;

/// <summary>A porta do Jobicy até o site da empresa (vaga 3340): sem IA, e a verificação que falhou não passa por resolvida.</summary>
public class ApplyJobicyGateTests
{
    private const string Posting = "https://jobicy.com/jobs/1-engineer";
    private const string Gate = "Just making sure you’re human.";

    private static (ApplyAgent Agent, List<string> Log) Build(FakeSession session)
    {
        var log = new List<string>();
        var agent = new ApplyAgent(session, (_, _, _) => throw new InvalidOperationException("sem IA"), new ApplyAnswers((_, _) => Task.FromResult(("", "t")), []), [],
            new ApplyFiles("C:/x/cv.pdf", null), new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero, CaptchaPoll = TimeSpan.FromMilliseconds(1), CaptchaWait = TimeSpan.FromMilliseconds(200) },
            log.Add, (_, _) => { });
        return (agent, log);
    }

    private static PageSnapshot Window(bool disabled) => new(Posting, "Engineer", "Engineer",
        [new("f0e1", "button", "Back"), new("f0e2", "button", "Continue ›", Disabled: disabled), new("f0e3", "button", "Try again")], [], Overlay: Gate);

    private static readonly ApplyJob Job = new(1, 1, "Engineer", "Acme", Posting, "Build things.");

    [Fact]
    public async Task Opens_the_window_continues_without_account_and_follows_to_the_employer()
    {
        var step = 0;
        var session = new FakeSession();
        session.Custom = s =>
        {
            step = s.Log.Count(l => l.StartsWith("click", StringComparison.Ordinal));
            return step switch
            {
                0 => new PageSnapshot(Posting, "Engineer", "Engineer", [new("f0e9", "link", "Apply for this job"), new("f0e8", "button", "Apply Now")], []),
                1 => new PageSnapshot(Posting, "Engineer", "Engineer", [new("f0e7", "button", "Continue without an account"), new("f0e6", "file", "Upload your résumé")], [], Overlay: "Turn your résumé into a career profile."),
                2 => Window(disabled: false),
                _ => new PageSnapshot("https://boards.acme.test/1", "Closed", "Closed", [], []),
            };
        };
        var (agent, log) = Build(session);

        try { await agent.RunAsync(Job, default); } catch (InvalidOperationException) { } // no site da empresa a IA volta a decidir

        Assert.Equal(["click f0e8 ", "click f0e7 ", "click f0e2 "], session.Log.Where(l => !l.StartsWith("goto", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_failed_verification_goes_to_the_user_and_is_never_reported_as_solved()
    {
        var session = new FakeSession { CanShowWindow = true, Custom = _ => Window(disabled: true) };
        var (agent, log) = Build(session);

        var outcome = await agent.RunAsync(Job, default);

        Assert.Equal(ApplyStates.Manual, outcome.State);
        Assert.Contains("verificação do Jobicy", outcome.Detail);
        Assert.Equal([true, false], session.Windows);
        Assert.DoesNotContain(log, l => l.Contains("resolvido", StringComparison.Ordinal));
    }

    [Fact]
    public void The_resume_is_never_uploaded_to_the_board_profile() =>
        Assert.True(PageDetectors.OptionalImport(Posting, "Upload your résumé"));
}
