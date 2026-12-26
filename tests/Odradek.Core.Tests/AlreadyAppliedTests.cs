using Odradek.Core.Apply;

namespace Odradek.Core.Tests;

/// <summary>LexisNexis: "Você já se candidatou a este cargo." virava confirmação para a IA, e a execução travava.</summary>
public class AlreadyAppliedTests
{
    private static PageSnapshot Page(string text, params PageElement[] elements) =>
        new("https://acme.wd1.myworkdayjobs.com/x", "Engineer", text, elements, []);

    [Theory]
    [InlineData("Engineer Você já se candidatou a este cargo. Visualizar minhas inscrições")]
    [InlineData("You've already applied for this job.")]
    [InlineData("You have already applied to this position")]
    public void The_notice_without_fields_is_recognised(string text) =>
        Assert.True(PageDetectors.AlreadyApplied(Page(text, new PageElement("f0e1", "link", "View my applications"))));

    [Fact]
    public void A_form_that_only_mentions_it_is_still_a_form()
    {
        Assert.False(PageDetectors.AlreadyApplied(Page("If you have already applied to this job, sign in.", new PageElement("f0e1", "text", "Email"))));
        Assert.False(PageDetectors.AlreadyApplied(Page("Apply for this job")));
    }
}
