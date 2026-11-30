using System.Text.Json.Nodes;
using Odradek.Core.Candidate;

namespace Odradek.Core.Tests;

/// <summary>"Vaga restrita" que a IA marcou em restrição que inclui o candidato (Belo Horizonte, Brasil).</summary>
public class GeoRestrictionTests
{
    private const string Blocked = "vaga restrita a candidatos de locais que excluem o candidato";

    private static readonly Dictionary<string, string> Cfg = new() { ["candidate_country"] = "Brasil", ["candidate_city"] = "Belo Horizonte" };

    private static List<string> Blocks(string quote, string location, string country, string workplace, string city = "", string searchRemote = "") =>
        JobAssessment.GeoBlocks(
            new JsonObject
            {
                ["foreign_eligibility"] = "restricted", ["eligibility_quote"] = quote, ["job_country"] = country, ["job_city"] = city, ["workplace"] = workplace,
            },
            new AssessJob("Developer", "Acme", location, "", "pt", searchRemote), Cfg, "pt");

    [Theory]
    [InlineData("applicants must be based in Brazil", "Brasil", "", "remote", "")]
    [InlineData("de qualquer lugar do Brasil", "Remoto", "Brasil", "remote", "")]
    [InlineData("You can work from anywhere in Brazil.", "Brazil", "Brazil", "remote", "")]
    [InlineData("Brasília, Federal District, Brazil", "Brasília, Federal District, Brazil", "Brazil", "unspecified", "1")]
    [InlineData("Candidatos de Nova Lima, Sabará, Contagem ou Raposos também são considerados para esta vaga.", "Belo Horizonte, Minas Gerais, Brazil", "Brazil", "onsite", "")]
    public void A_restriction_that_includes_the_candidate_does_not_block(string quote, string location, string country, string workplace, string searchRemote) =>
        Assert.Empty(Blocks(quote, location, country, workplace, searchRemote: searchRemote));

    [Theory]
    [InlineData("US Only", "US Only", "US", "remote")]
    [InlineData("Must be located in Canada", "Canada Only", "Canada", "remote")]
    [InlineData("Profissionais de São Paulo - SP", "São Paulo, SP", "Brasil", "remote")]
    [InlineData("Candidatos devem residir em São Paulo, no Brasil", "São Paulo, SP", "Brasil", "remote")]
    [InlineData("We cannot hire people living in Brazil", "Remote", "", "remote")]
    [InlineData("Somente São Paulo", "Somente São Paulo", "Brasil", "remote")]
    public void A_restriction_that_excludes_the_candidate_still_blocks_even_when_remote(string quote, string location, string country, string workplace) =>
        Assert.Equal([Blocked], Blocks(quote, location, country, workplace));

    [Fact]
    public void A_location_only_quote_still_follows_the_city_rules() =>
        Assert.Equal(["vaga em Recife sem informar trabalho remoto (fora de Belo Horizonte)"], Blocks("Recife, PE", "Recife, PE", "Brasil", "unspecified", "Recife"));
}
