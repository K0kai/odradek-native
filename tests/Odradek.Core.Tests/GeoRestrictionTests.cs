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
        Assert.Equal(["vaga em Recife sem informar trabalho remoto (fora de Belo Horizonte e região)"], Blocks("Recife, PE", "Recife, PE", "Brasil", "unspecified", "Recife"));

    // A cidade do perfil vale com a região metropolitana: quem mora em Belo Horizonte trabalha em Contagem, Betim ou Nova Lima.
    // A comparação era só o texto "belo horizonte", e 48 vagas da região (uma delas com nota 100) foram descartadas por local.
    // A citação é a do país inteiro para o teste isolar a regra de cidade da regra de restrição.
    private const string AnywhereInBrazil = "de qualquer lugar do Brasil";

    [Theory]
    [InlineData("Contagem, MG")]
    [InlineData("Betim, MG")]
    [InlineData("Betim, Minas Gerais, Brazil")]
    [InlineData("Nova Lima, Minas Gerais, Brazil")]
    [InlineData("Ribeirão das Neves, Minas Gerais, Brazil")]
    [InlineData("Santa Luzia, MG")]
    [InlineData("Sabará, Minas Gerais, Brazil")]
    [InlineData("Lagoa Santa, Minas Gerais, Brazil")]
    [InlineData("Greater Belo Horizonte")]
    [InlineData("Home Office in Nova Lima, MG")]
    public void A_job_in_the_metro_area_of_the_candidate_city_does_not_block(string location) =>
        Assert.Empty(Blocks(AnywhereInBrazil, location, "Brasil", "onsite"));

    [Theory]
    [InlineData("Uberlândia, MG")]
    [InlineData("Juiz de Fora, Minas Gerais, Brazil")]
    [InlineData("São Paulo, SP")]
    public void A_job_outside_the_metro_area_of_the_candidate_city_still_blocks(string location) =>
        Assert.Equal(["vaga presencial fora de Belo Horizonte e região"], Blocks(AnywhereInBrazil, location, "Brasil", "onsite"));

    // A busca que trouxe a vaga já a marcou como remota; o anúncio cita o escritório e a IA lê "híbrida". A busca vence (29 vagas
    // achadas por busca remota foram descartadas assim, com notas 100, 98 e 95).
    [Theory]
    [InlineData("onsite")]
    [InlineData("hybrid")]
    public void The_remote_flag_of_the_search_beats_a_hybrid_reading_of_the_posting(string workplace) =>
        Assert.Empty(Blocks(AnywhereInBrazil, "São Paulo, SP", "Brasil", workplace, searchRemote: "1"));

    [Fact]
    public void Without_the_remote_flag_the_same_job_still_blocks() =>
        Assert.Equal(["vaga híbrida fora de Belo Horizonte e região"], Blocks(AnywhereInBrazil, "São Paulo, SP", "Brasil", "hybrid"));
}

/// <summary>Ressalva de local ou de tempo de experiência numa vaga de nota alta: vai para "Vale a pena olhar" em vez de descarte.</summary>
public class SoftBlockReviewTests
{
    private static Dictionary<string, string> Cfg() => new()
    {
        ["candidate_city"] = "Belo Horizonte", ["candidate_country"] = "Brasil", ["geo_eligibility_enabled"] = "1",
        ["minimum_match_score"] = "70", ["job_selection_optimism"] = "75",
    };

    private static JsonObject Decision(params string[] blocks) => new()
    {
        ["track"] = "core", ["must_cov"] = 1.0, ["threshold"] = 0.7, ["min_score"] = 70, ["score"] = 95, ["low_confidence"] = false,
        ["blocks"] = new JsonArray(blocks.Select(b => (JsonNode?)b).ToArray()),
        ["soft_blocks"] = new JsonArray(blocks.Where(b => b.StartsWith("vaga ") || b.StartsWith("experiência exigida")).Select(b => (JsonNode?)b).ToArray()),
    };

    [Fact]
    public void A_high_score_blocked_only_by_location_or_experience_is_reviewed_not_discarded()
    {
        Assert.True(JobAssessment.WorthReviewing(Decision("vaga presencial fora de Belo Horizonte e região")));
        Assert.True(JobAssessment.WorthReviewing(Decision("experiência exigida 3+ anos > 1.8 anos comprovados")));
    }

    [Fact]
    public void A_hard_block_still_discards_the_job()
    {
        Assert.False(JobAssessment.WorthReviewing(Decision("idioma exigido ausente no currículo: Alemão")));
        Assert.False(JobAssessment.WorthReviewing(Decision("vaga presencial fora de Belo Horizonte e região", "idioma exigido ausente no currículo: Alemão")));
        Assert.False(JobAssessment.WorthReviewing(Decision("objeção bloqueante verificada na revisão cética")));
    }

    [Fact]
    public void A_lower_score_or_open_coverage_still_discards_the_job()
    {
        var lowScore = Decision("vaga presencial fora de Belo Horizonte e região");
        lowScore["score"] = 89; // logo abaixo do mínimo para conferência
        Assert.False(JobAssessment.WorthReviewing(lowScore));

        var openCoverage = Decision("experiência exigida 3+ anos > 1.8 anos comprovados");
        openCoverage["must_cov"] = 0.5; // não atende a cobertura mínima: não é "tudo atendido com uma ressalva"
        Assert.False(JobAssessment.WorthReviewing(openCoverage));
    }

    [Fact]
    public void The_assessment_marks_which_blocks_are_only_a_location_or_experience_caveat()
    {
        var job = new AssessJob("Desenvolvedor", "Acme", "Uberlândia, MG", "Vaga presencial em Uberlândia.", "pt");
        var decision = JobAssessment.Decide(
            new JobAssessment.Verified
            {
                Stated = new JsonObject { ["min_years"] = 0.0, ["workplace"] = "onsite", ["job_country"] = "Brasil", ["job_city"] = "Uberlândia", ["foreign_eligibility"] = "unstated", ["required_languages"] = new JsonArray() },
                RoleFamilyFit = "same",
                Requirements = [new JsonObject { ["id"] = "Q1", ["text"] = "C# e .NET", ["kind"] = "must", ["category"] = "skill", ["realism"] = "core", ["status"] = "met" }],
            },
            new JsonObject { ["derived"] = new JsonObject { ["total_months"] = 0 } }, Cfg(), "core", job, "pt");
        Assert.Equal(["vaga presencial fora de Belo Horizonte e região"], decision["blocks"]!.AsArray().Select(b => b!.GetValue<string>()));
        Assert.Equal(["vaga presencial fora de Belo Horizonte e região"], decision["soft_blocks"]!.AsArray().Select(b => b!.GetValue<string>()));
    }
}
