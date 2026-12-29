using Odradek.Core.Apply;

namespace Odradek.Core.Tests;

public class ApplyOptionalQuestionTests
{
    [Fact]
    public async Task An_optional_question_without_an_answer_is_reported_not_dropped()
    {
        var answers = new ApplyAnswers((_, _) => Task.FromResult(("MISSING: transport", "x/y")), []);
        var field = new PageElement("f0e1", "text", "Utiliza transporte público ou possui veículo próprio?");
        var (answered, open) = await answers.ResolveAsync([field], "Job: X", default);
        Assert.Empty(answered);
        Assert.False(Assert.Single(open).Required);
    }
}
