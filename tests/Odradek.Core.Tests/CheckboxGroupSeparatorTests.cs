using Odradek.Core.Apply;

namespace Odradek.Core.Tests;

public class CheckboxGroupSeparatorTests
{
    private static readonly string[] Options = ["EU | Milan", "US | SF, NYC and Boston"];

    [Theory]
    [InlineData("EU | Milan", "EU | Milan")]
    [InlineData("US | SF, NYC and Boston", "US | SF, NYC and Boston")]
    [InlineData("EU | Milan; US | SF, NYC and Boston", "EU | Milan; US | SF, NYC and Boston")]
    public void Picks_options_that_contain_separators(string answer, string expected) =>
        Assert.Equal(expected, string.Join("; ", CheckboxGroups.Picked(Options, answer)));

    [Fact]
    public void Starred_group_with_nothing_checked_is_asked()
    {
        var boxes = Options.Select((o, i) => new PageElement($"f0e{i}", "checkbox", $"Where can you work? * — {o}", "checkbox", false, "", null, "", false, false)).ToList();
        var page = new PageSnapshot("https://x.test", "", "", boxes, [], false, false, "");
        var toAnswer = new List<PageElement>();
        CheckboxGroups.Collapse(toAnswer, CheckboxGroups.Find(page));
        Assert.True(Assert.Single(toAnswer).Required);
    }
}
