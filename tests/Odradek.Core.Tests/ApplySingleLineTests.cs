using Odradek.Core.Apply;

namespace Odradek.Core.Tests;

public class ApplySingleLineTests
{
    private static readonly PageElement Field = new("f0e1", "text", "What makes a great virtual assistant? *", "text", true, "", null, "", false, false);

    [Theory]
    [InlineData("A great virtual assistant\r\ncombines organization and initiative.", "A great virtual assistant combines organization and initiative.")]
    [InlineData("A great assistant plans ahead and communicates.\n\nThey also follow up.", "A great assistant plans ahead and communicates. They also follow up.")]
    [InlineData("Brazil\n\n(Based on the profile.)", "Brazil")]
    [InlineData("Remote\nThe candidate prefers it.", "Remote")]
    public void Keeps_prose_and_drops_explanations(string answer, string expected) =>
        Assert.Equal(expected, ApplyAnswers.ToAction(Field, answer)!.Value);
}
