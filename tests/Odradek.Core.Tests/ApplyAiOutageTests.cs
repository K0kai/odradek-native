using Odradek.Core.Ai;
using Odradek.Core.Apply;
using Xunit;

namespace Odradek.Core.Tests;

public sealed class ApplyAiOutageTests
{
    private static readonly TimeSpan[] Twice = [TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)];

    [Fact]
    public async Task A_short_outage_is_retried_in_place()
    {
        var calls = 0;
        var log = new List<string>();
        var reply = await AiRetry.RunAsync(_ => ++calls == 1 ? throw new AiUnavailableException("fora") : Task.FromResult("ok"), Twice, log.Add, default);
        Assert.Equal(("ok", 2), (reply, calls));
        Assert.Single(log);
    }

    [Fact]
    public async Task A_long_outage_still_reaches_the_runner()
    {
        var calls = 0;
        await Assert.ThrowsAsync<AiUnavailableException>(() =>
            AiRetry.RunAsync<string>(_ => { calls++; throw new AiUnavailableException("fora"); }, Twice, _ => { }, default));
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Stopping_interrupts_the_wait()
    {
        using var stop = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AiRetry.RunAsync<string>(_ => throw new AiUnavailableException("fora"), [TimeSpan.FromMinutes(5)], _ => { }, stop.Token));
    }

    private static PageSnapshot Modal(int behind) => new("https://www.linkedin.com/jobs/view/1/", "Apply", new string('t', 4000),
        [.. Enumerable.Range(0, behind).Select(i => new PageElement($"b{i}", "link", $"Sidebar link number {i} {new string('x', 150)}", Covered: true)),
         new PageElement("f0", "text", "City", Required: true, Covered: true),
         new PageElement("f1", "select", "Country code", Options: ["Brasil (+55)", "Portugal (+351)"]), new PageElement("f2", "button", "Next")], [], Overlay: "Easy Apply");

    private static string Build(PageSnapshot page) => ApplyPrompt.Build("Dev", "Acme", page.Url, page, [], [], false);

    [Fact]
    public void A_big_page_drops_what_is_behind_the_window_and_keeps_the_form()
    {
        var prompt = Build(Modal(100));
        Assert.True(prompt.Length <= ApplyPrompt.MaxPromptChars);
        Assert.Contains("100 buttons and links behind the open window", prompt);
        Assert.Contains("f1 | select", prompt);
        Assert.Contains("Portugal (+351)", prompt);
        Assert.Contains("f2 | button", prompt);
        Assert.Contains("f0 | text", prompt);
    }

    [Fact]
    public void A_form_that_cannot_fit_keeps_its_whole_context()
    {
        var page = new PageSnapshot("https://jobs.acme.test/1", "Apply", new string('t', 4000),
            [.. Enumerable.Range(0, 100).Select(i => new PageElement($"f{i}", "text", $"Question {i} {new string('q', 190)}"))], []);
        var prompt = ApplyPrompt.Build("Dev", "Acme", page.Url, page, [], Enumerable.Range(0, 12).Select(i => $"step{i:00}").ToList(), false);
        Assert.Contains(new string('t', ApplyPrompt.MaxTextChars), prompt);
        Assert.Contains("step00", prompt);
    }

    [Fact]
    public void A_small_page_is_listed_whole()
    {
        var prompt = Build(Modal(2));
        Assert.Contains("b1 | link", prompt);
        Assert.Contains(new string('t', ApplyPrompt.MaxTextChars), prompt);
    }
}
