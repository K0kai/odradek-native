using System.Text.Json.Nodes;
using Odradek.Core.Apply;
using Odradek.Core.Collector;

namespace Odradek.Core.Tests;

/// <summary>Busca no exterior: regiões, cargos em inglês, Indeed por país e a cota repartida entre os locais.</summary>
public class AbroadSearchTests
{
    private static readonly Dictionary<string, string> Cfg = new()
    {
        ["candidate_country"] = "Brasil", ["candidate_city"] = "Belo Horizonte", ["geo_accept_visa_sponsorship"] = "1",
        ["linkedin_preferred_countries"] = "Brasil (Belo Horizonte), Estados Unidos, Canadá, Europa",
        ["locations"] = "remote, remoto, brazil, brasil, worldwide, anywhere",
    };

    private static JsonObject Filter(string id, params string[] keywords) => new()
    {
        ["id"] = id, ["name"] = id, ["enabled"] = true, ["keywords"] = new JsonArray(keywords.Select(k => (JsonNode?)k).ToArray()),
    };

    [Fact]
    public void Europe_is_a_region_with_its_own_geoId_and_member_countries()
    {
        Assert.Equal("100506914", Geo.LinkedInGeoId("Europa"));
        Assert.Equal("", Geo.CountryCode("Europa"));
        Assert.True(Geo.LocationInCountries("Paris, Île-de-France, France", ["Europa"]));
        Assert.True(Geo.LocationInCountries("Remote (Europe)", ["Europa"]));
        Assert.False(Geo.LocationInCountries("Toronto, Canada", ["Europa"]));
    }

    [Fact]
    public void Portuguese_titles_are_skipped_outside_portuguese_speaking_places()
    {
        string[] keywords = ["Software Engineer", "Desenvolvedor de Software"];
        Assert.Equal(["Software Engineer"], LinkedInSearch.KeywordsFor("Canadá", keywords));
        Assert.Equal(["Software Engineer"], LinkedInSearch.KeywordsFor("Europa", keywords));
        Assert.Equal(keywords, LinkedInSearch.KeywordsFor("Brasil", keywords));
        Assert.Equal(keywords, LinkedInSearch.KeywordsFor("Belo Horizonte", keywords));
        Assert.Equal(["Analista de Processos"], LinkedInSearch.KeywordsFor("Canada", ["Analista de Processos"]));
    }

    [Theory]
    [InlineData("São Paulo, Brasil", false)]
    [InlineData("Contagem, MG", false)]
    [InlineData("Austin, TX", true)]
    [InlineData("Berlin, Germany", true)]
    public void Work_authorization_answers_saved_at_home_are_not_reused_abroad(string location, bool abroad)
    {
        const string label = "Are you legally authorized to work in the country in which this position is based?";
        var answers = new ApplyAnswers((_, _) => throw new InvalidOperationException("sem IA"), [(1, label, "Yes")])
        {
            HomeCountry = "Brasil", HomeCities = Geo.AreaCities("Belo Horizonte"),
            Job = new ApplyJob(7, 1, "Dev", "Acme", "https://example.test", "", location),
        };
        var question = answers.QuestionText(new PageElement("e1", "radio", label));
        Assert.Equal(abroad, question != label);
    }

    [Fact]
    public void Every_place_and_both_filters_get_a_share_of_the_actor_limit()
    {
        var actors = ApifyActors.Load(new Dictionary<string, string> { ["apify_job_count"] = "30" }).Take(3).Select((a, i) => { a["_slot"] = i; return a; }).ToList();
        var main = Filter("main", "Software Engineer", "Desenvolvedor de Software");
        var secondary = Filter("sec", "analista de processos", "process analyst");
        var abroad = LinkedInSearch.AbroadCountries(Cfg);
        Assert.Equal(["united states", "canada", "united kingdom", "germany", "netherlands", "ireland"], abroad);

        var planned = LinkedInSearch.PlanApifyRuns(actors, main, secondary, LinkedInSearch.SearchScope(Cfg), maxAgeDays: 1,
            customLocations: LinkedInSearch.CustomSearchLocations(Cfg), abroad: abroad, englishAbroad: true);
        planned = LinkedInSearch.FitCustomRunsToLimit(planned, actors, [main, secondary], 70);
        planned = LinkedInSearch.SpreadRunsOverPlaces(planned, actors, [main, secondary], 70);

        var linkedin = planned.Where(r => r.Urls is not null).ToList();
        Assert.True(linkedin.Sum(r => ApifyClient.RunLimit(r.Actor)) <= 30);
        Assert.Contains(linkedin, r => ReferenceEquals(r.Filter, secondary));
        Assert.All(linkedin, r => Assert.True(ApifyActors.BuildRunInput(r.Actor, Cfg, r.Filter, r.Urls)["limitPerSource"]!.GetValue<long>() >= 1));
        var urls = linkedin.SelectMany(r => r.Urls!).ToList();
        foreach (var place in new[] { "Brasil", "Belo+Horizonte", "Europa" }) Assert.Contains(urls, u => u.Contains($"location={place}&", StringComparison.Ordinal));

        var indeed = planned.Where(r => ApifyActors.PyInt(r.Actor["_slot"]) == 1).ToList();
        var inputs = indeed.Select(r => ApifyActors.BuildRunInput(r.Actor, Cfg)).ToList();
        Assert.Equal(["BR", "CA", "DE", "GB", "IE", "NL", "US"], inputs.Select(i => i["country"]!.GetValue<string>()).Distinct().Order());
        Assert.True(indeed.Sum(r => ApifyClient.RunLimit(r.Actor)) <= 30);

        // Com 34 vagas no LinkedIn toda busca da lista tem pelo menos uma vaga.
        var wider = ApifyActors.Load(new Dictionary<string, string> { ["apify_job_count"] = "34" }).Take(1).Select(a => { a["_slot"] = 0; return a; }).ToList();
        var spread = LinkedInSearch.SpreadRunsOverPlaces(LinkedInSearch.PlanApifyRuns(wider, main, secondary, LinkedInSearch.SearchScope(Cfg), maxAgeDays: 1, englishAbroad: true),
            wider, [main, secondary], 70);
        Assert.All(spread, r => Assert.True(ApifyClient.RunLimit(r.Actor) >= r.Urls!.Count));

        // Os sites do Brasil continuam só com os locais de casa.
        var boards = planned.Where(r => ApifyActors.PyInt(r.Actor["_slot"]) == 2).ToList();
        Assert.All(boards, r => Assert.Contains(r.Actor["_ctx"]!["location"]!.GetValue<string>(), new[] { "remote", "Belo Horizonte" }));
    }
}
