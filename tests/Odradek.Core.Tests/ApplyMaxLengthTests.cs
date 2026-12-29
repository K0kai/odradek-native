using Odradek.Core.Apply;

namespace Odradek.Core.Tests;

/// <summary>Campo com tamanho máximo (Greenhouse, 255): o navegador cortava a resposta no meio da frase, sem erro nenhum.</summary>
public class ApplyMaxLengthTests
{
    private static readonly PageElement Field = new("f0e1", "text", "Describe your experience using SQL *", "text", true, MaxLength: 60);

    [Fact]
    public void Keeps_whole_sentences_that_fit() =>
        Assert.Equal("I write queries and joins in PostgreSQL.",
            ApplyAnswers.ToAction(Field, "I write queries and joins in PostgreSQL. I also handle schema migrations.")!.Value);

    [Fact]
    public void Refuses_to_cut_a_sentence_in_the_middle() =>
        Assert.Null(ApplyAnswers.ToAction(Field, "I have experience writing and optimizing SQL queries and validating data integrity."));

    [Fact]
    public async Task Asks_the_assistant_again_when_the_answer_does_not_fit()
    {
        var prompts = new List<string>();
        var answers = new ApplyAnswers((prompt, _) =>
        {
            prompts.Add(prompt);
            return Task.FromResult((prompts.Count == 1 ? new string('a', 80) : "I write SQL queries and joins.", "test"));
        }, [], allowConsent: false);

        var (answered, open) = await answers.ResolveAsync([Field], "Job", CancellationToken.None);

        Assert.Equal("I write SQL queries and joins.", Assert.Single(answered).Action.Value);
        Assert.Empty(open);
        Assert.Contains("at most 60 characters", prompts[0]);
        Assert.Contains("had 80 characters", prompts[1]);
    }

    [Theory]
    [InlineData("I build APIs. I use ASP.NET Core every day.", 24, "I build APIs.")]
    [InlineData("I ship chat bots daily. I also write Node.js services.", 43, "I ship chat bots daily.")]
    [InlineData("My profile is linked below. See https://example.com/me.html now.", 52, "My profile is linked below.")]
    [InlineData("123.456.789-09", 11, "12345678909")]
    public void Dots_inside_terms_and_numbers_are_not_sentence_ends(string answer, int limit, string expected) =>
        Assert.Equal(expected, ActionValidator.FitMaxLength(Field with { MaxLength = limit }, answer));

    [Fact]
    public async Task A_saved_answer_that_does_not_fit_goes_back_to_the_user()
    {
        var answers = new ApplyAnswers((_, _) => throw new InvalidOperationException("sem IA"), [(1, Field.Label, new string('a', 80))], allowConsent: false);

        var (answered, open) = await answers.ResolveAsync([Field], "Job", CancellationToken.None);

        Assert.Empty(answered);
        Assert.Equal(60, Assert.Single(open).MaxLength);
        Assert.Equal(60, Assert.Single(ApplyStore.ParseQuestions(ApplyStore.QuestionsJson(open))).MaxLength);
    }
}
