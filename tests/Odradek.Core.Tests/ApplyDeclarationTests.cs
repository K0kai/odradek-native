using Odradek.Core.Apply;
using Xunit;

namespace Odradek.Core.Tests;

public class ApplyDeclarationTests
{
    private static PageElement Choice(string label, params string[] options) =>
        new("q", "combobox", label, "", true, "", options);

    [Theory]
    [InlineData("White / European", "Hispanic or Latino", "Black")]
    [InlineData("White (Not Hispanic or Latino)", "Hispanic or Latino", "Two or More Races")]
    [InlineData("Branca", "Hispânico ou latino", "Parda")]
    [InlineData("White", "Hispanic or Latino", "Black")]
    public async Task RaceWithHispanicChoiceIsAsked(params string[] options)
    {
        var answers = new ApplyAnswers((_, _) => throw new InvalidOperationException("IA"), [])
        { Declared = new Dictionary<string, string> { ["cfg:candidate_race"] = "white" } };

        var (answered, open) = await answers.ResolveAsync([Choice("Race / ethnicity", options)], "", default);

        Assert.Empty(answered);
        Assert.Single(open);
    }

    [Fact]
    public void RaceWithoutHispanicChoiceStillComesFromProfile() =>
        Assert.Equal("White", SensitiveFields.DeclaredOption(["White", "Black"], "white"));

    [Fact]
    public void HispanicQuestionIsItsOwnCategory()
    {
        Assert.Equal("hispanic", SensitiveFields.PersonalCategory("Are you Hispanic/Latino?"));
        Assert.Null(SensitiveFields.PersonalCategory("Experience in América Latina markets?"));
    }

    [Theory]
    [InlineData("I agree to use only my own words. The use of AI will disqualify my application.")]
    [InlineData("I confirm these answers were written without the help of AI")]
    [InlineData("Declaro que respondi com minhas próprias palavras")]
    public async Task AuthorshipDeclarationIsAsked(string label)
    {
        var answers = new ApplyAnswers((_, _) => throw new InvalidOperationException("IA"), [], allowConsent: true);
        var element = Choice(label, "Yes", "No");

        var (answered, open) = await answers.ResolveAsync([element], "", default);

        Assert.True(SensitiveFields.NeedsOwnAnswer(element));
        Assert.Empty(answered);
        Assert.Single(open);
    }

    [Theory]
    [InlineData("Describe your experience with AI features")]
    [InlineData("How do you use artificial intelligence at work?")]
    [InlineData("In your own words, describe why you want this role")]
    [InlineData("Descreva com suas próprias palavras a sua experiência")]
    public void AiExperienceQuestionIsNotADeclaration(string label) =>
        Assert.False(SensitiveFields.IsAuthorshipDeclaration(label));
}

public class ApplyResidenceQuestionTests
{
    [Fact]
    public async Task TimeZoneQuestionCarriesWhereTheCandidateLives()
    {
        var prompt = "";
        var answers = new ApplyAnswers((p, _) => { prompt = p; return Task.FromResult(("Americas", "m")); }, [])
        { Residence = "Curitiba, Brasil" };

        await answers.ResolveAsync([new PageElement("q", "combobox", "Which time zone are you in?", "", true, "", ["Americas", "Europe"])], "Job in Europe", default);

        Assert.Contains("Curitiba, Brasil", prompt);
    }
}

public class ApplyDeclarationReuseTests
{
    private static ApplyJob JobNumber(long id) => new(id, id, "Dev", "Co", "https://example.com/j", "", "Remote");

    [Fact]
    public async Task SavedAttestationFromAnotherJobIsNotReused()
    {
        var element = new PageElement("q", "combobox", "I agree to use only my own words", "", true, "", ["Yes", "No"]);
        var first = new ApplyAnswers((_, _) => throw new InvalidOperationException("IA"), []) { Job = JobNumber(1) };
        var saved = first.QuestionText(element);
        var second = new ApplyAnswers((_, _) => throw new InvalidOperationException("IA"), [(1, saved, "Yes")]) { Job = JobNumber(2) };

        var (answered, open) = await second.ResolveAsync([element], "", default);

        Assert.Empty(answered);
        Assert.Single(open);
    }

    [Fact]
    public async Task EssaysAreNotWrittenWhenTheFormAsksForOwnWords()
    {
        var answers = new ApplyAnswers((_, _) => throw new InvalidOperationException("IA"), []);
        answers.Observe(new PageSnapshot("u", "t", "", [new PageElement("d", "combobox", "I agree to use only my own words")], []));

        var (answered, open) = await answers.ResolveAsync([new PageElement("q", "textarea", "Describe your experience", "", true)], "", default);

        Assert.Empty(answered);
        Assert.Single(open);
    }

    [Fact]
    public async Task SavedGeneralRaceDoesNotDeclareNotHispanic()
    {
        var answers = new ApplyAnswers((_, _) => throw new InvalidOperationException("IA"), [(1, ApplyStore.PersonalKey("race"), "White")]);

        var (answered, open) = await answers.ResolveAsync(
            [new PageElement("q", "combobox", "Race", "", true, "", ["White (Not Hispanic or Latino)", "Hispanic or Latino"])], "", default);

        Assert.Empty(answered);
        Assert.Single(open);
    }

    [Fact]
    public void EthnicityYesNoIsNotTheRaceQuestion() =>
        Assert.Equal("hispanic", SensitiveFields.PersonalCategory("Ethnicity: Are you Hispanic or Latino?"));
}

public class SalaryRangeOptionTests
{
    private static readonly string[] Ranges = ["BRL $30,000 - $35,000", "BRL $35,000 - $40,000", "BRL $1,000,000 - $1,050,000"];

    [Theory]
    [InlineData("36000", "BRL $35,000 - $40,000")]
    [InlineData("35.000", "BRL $35,000 - $40,000")]
    [InlineData("90000", null)]
    [InlineData("3", null)]
    public void TypedAmountPicksTheRangeHoldingIt(string typed, string? expected) =>
        Assert.Equal(expected, ActionValidator.RangeHolding(Ranges, typed));

    [Fact]
    public void AmountInTwoCurrenciesIsNotGuessed() =>
        Assert.Null(ActionValidator.RangeHolding(["USD $35,000 - $40,000", "BRL $35,000 - $40,000"], "36000"));

    [Theory]
    [InlineData("BRL 36000")]
    [InlineData("R$ 36.000")]
    public void AmountWithCurrencyPicksThatCurrency(string typed) =>
        Assert.Equal("BRL $35,000 - $40,000", ActionValidator.RangeHolding(["USD $35,000 - $40,000", "BRL $35,000 - $40,000"], typed));

    [Fact]
    public void FilteredListsNeverUseRanges() => Assert.Null(ActionValidator.PickOption(["MXN $3,600,000 - $3,800,000"], "3700000"));
}
