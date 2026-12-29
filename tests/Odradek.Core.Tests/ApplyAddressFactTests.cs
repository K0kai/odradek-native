using Odradek.Core.Apply;

namespace Odradek.Core.Tests;

public class ApplyAddressFactTests
{
    private static readonly List<CandidateFact> Facts =
        [new("cfg:candidate_street", "Street address", "Rua A 1"), new("cfg:candidate_city", "City", "Manaus"), new("ext:birthDate", "Date of birth", "2000-03-05")];

    private static ActionValidator.Result Fill(string label, string fact) => ActionValidator.Validate(
        new AgentStep("form", [new("fill", "f0e1", "", fact)], ""),
        new PageSnapshot("https://x.test", "", "", [new("f0e1", "text", label, Required: true)], []), Facts, allowConsent: false);

    [Theory]
    [InlineData("Bairro *", "cfg:candidate_street")]
    [InlineData("Estado *", "cfg:candidate_city")]
    public void A_fact_of_another_part_is_not_written(string label, string fact) => Assert.Empty(Fill(label, fact).Ready);

    [Theory]
    [InlineData("Endereço *", "cfg:candidate_city", "Rua A 1")]
    [InlineData("Cidade *", "cfg:candidate_city", "Manaus")]
    [InlineData("Cidade/Estado", "cfg:candidate_city", "Manaus")]
    [InlineData("Nascimento * (DD/MM/YYYY)", "ext:birthDate", "05/03/2000")]
    [InlineData("Date of birth (MM/DD/YYYY)", "ext:birthDate", "03/05/2000")]
    public void The_written_value_fits_the_field(string label, string fact, string expected) =>
        Assert.Equal(expected, Assert.Single(Fill(label, fact).Ready).Value);
}
