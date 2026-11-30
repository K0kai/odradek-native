using System.Text.Json.Nodes;
using Odradek.Core.Candidate;
using Odradek.Core.Collector;

namespace Odradek.Core.Tests;

/// <summary>Opção "aceitar vagas no exterior com patrocínio de visto".</summary>
public class VisaSponsorshipTests
{
    private const string Offer = "We offer visa sponsorship for this role.";

    private static Dictionary<string, string> Cfg(string accept = "1", string geo = "1") => new()
    {
        ["candidate_country"] = "Brazil", ["candidate_city"] = "Belo Horizonte", ["geo_eligibility_enabled"] = geo, [JobAssessment.VisaSponsorshipKey] = accept,
    };

    private static JsonObject Stated(string workplace = "onsite", string country = "Germany", bool offered = true) => new()
    {
        ["min_years"] = 0.0, ["workplace"] = workplace, ["job_country"] = country, ["job_city"] = "Berlin", ["foreign_eligibility"] = "unstated",
        ["authorization"] = "candidate_lacks", ["required_languages"] = new JsonArray(), ["visa_sponsorship"] = offered ? "offered" : "",
    };

    private static AssessJob Job(string description = Offer) => new("Developer", "Acme", "Berlin, Germany", description, "en");

    [Theory]
    [InlineData("onsite")]
    [InlineData("hybrid")]
    public void Foreign_job_with_sponsorship_passes_only_with_the_option_on(string workplace)
    {
        Assert.Empty(JobAssessment.GeoBlocks(Stated(workplace), Job(), Cfg(), "en"));
        Assert.Equal(["vaga no exterior não remota"], JobAssessment.GeoBlocks(Stated(workplace), Job(), Cfg(accept: "0"), "en"));
        Assert.Equal(["vaga no exterior não remota"], JobAssessment.GeoBlocks(Stated(workplace, offered: false), Job(), Cfg(), "en"));
    }

    [Fact]
    public void Explicit_restriction_and_domestic_rules_still_apply()
    {
        var restricted = Stated();
        restricted["foreign_eligibility"] = "restricted";
        Assert.NotEmpty(JobAssessment.GeoBlocks(restricted, Job(), Cfg(), "en"));
        Assert.NotEmpty(JobAssessment.GeoBlocks(Stated(country: "Brazil"), new AssessJob("Dev", "Acme", "Recife", Offer, "pt"), Cfg(), "pt"));
        Assert.False(JobAssessment.AcceptsVisaSponsorship(Cfg(geo: "0")));
    }

    [Theory]
    [InlineData("We do not offer visa sponsorship.")]
    [InlineData("We are unable to sponsor visas at this time.")]
    [InlineData("<p>Visa sponsorship is not available.</p>")]
    [InlineData("No visa sponsorship.")]
    [InlineData("We don't sponsor work permits.")]
    [InlineData("You must be authorized to work in the EU without sponsorship.")]
    [InlineData("Sponsorship isn’t provided.")]
    public void A_refusal_in_the_posting_wins_over_the_model(string description) =>
        Assert.False(JobAssessment.SponsorshipAccepted(Stated(), Job(description), Cfg(), "en"));

    [Theory]
    [InlineData(Offer)]
    [InlineData("This is not a remote role. We provide visa sponsorship and relocation support.")]
    public void An_offer_is_accepted(string description) => Assert.True(JobAssessment.SponsorshipAccepted(Stated(), Job(description), Cfg(), "en"));

    [Theory]
    [InlineData(Offer, true)]
    [InlineData("We offer a relocation package.", false)] // realocação sozinha não é visto
    [InlineData("A quote that is not in the posting about visa sponsorship", false)]
    public void Verify_only_keeps_a_quoted_visa_offer(string quote, bool kept)
    {
        var raw = new JsonObject { ["stated"] = new JsonObject { ["visa_sponsorship"] = "offered", ["visa_sponsorship_quote"] = quote } };
        var jobText = kept ? Offer : "We offer a relocation package.";
        var verified = JobAssessment.Verify(raw, NormalizedText.Of(jobText), NormalizedText.Of(""), []);
        Assert.Equal(kept, verified.Stated.ContainsKey("visa_sponsorship"));
    }

    [Fact]
    public void Decision_waives_work_authorization_but_keeps_other_blocks()
    {
        var stated = Stated();
        stated["required_languages"] = new JsonArray(new JsonObject { ["language"] = "German" });
        var verified = new JobAssessment.Verified
        {
            Stated = stated, RoleFamilyFit = "same",
            Requirements =
            [
                new JsonObject { ["id"] = "Q1", ["text"] = "C# experience", ["kind"] = "must", ["category"] = "skill", ["realism"] = "core", ["status"] = "met" },
                new JsonObject { ["id"] = "Q2", ["text"] = "EU work permit", ["kind"] = "must", ["category"] = "authorization", ["realism"] = "core", ["status"] = "unmet" },
            ],
        };
        var profile = new JsonObject { ["languages"] = new JsonArray(new JsonObject { ["language"] = "English" }) };

        var on = JobAssessment.Decide(verified, profile, Cfg(), "core", Job(), "en");
        Assert.Equal(["idioma exigido ausente no currículo: German"], on["blocks"]!.AsArray().Select(b => b!.GetValue<string>()));
        Assert.Equal(1.0, on["must_cov"]!.GetValue<double>());
        Assert.True(on["visa_sponsorship_accepted"]!.GetValue<bool>());

        var off = JobAssessment.Decide(verified, profile, Cfg(accept: "0"), "core", Job(), "en");
        Assert.Equal(4, off["blocks"]!.AsArray().Count);
        Assert.Equal(0.5, off["must_cov"]!.GetValue<double>());
        Assert.False(off.ContainsKey("visa_sponsorship_accepted"));
    }

    [Fact]
    public void Prompt_and_schema_change_only_with_the_option_on()
    {
        string Prompt(string accept) => JobAssessment.BuildAssessPrompt(Job(), Offer, [], Cfg(accept), "en", "");
        Assert.Contains("visa_sponsorship = offered", Prompt("1"));
        Assert.DoesNotContain("visa_sponsorship", Prompt("0"));
        Assert.Contains("visa_sponsorship", JobAssessment.AssessSchema(true).ToJsonString());
        Assert.DoesNotContain("visa_sponsorship", JobAssessment.AssessSchema().ToJsonString());
    }

    [Fact]
    public void Foreign_preferred_countries_are_also_searched_in_any_work_model()
    {
        var cfg = Cfg();
        cfg["linkedin_preferred_countries"] = "Brasil, Germany";
        var scope = LinkedInSearch.SearchScope(cfg).Select(s => (s.Location, s.FWt)).ToList();
        Assert.Contains(("Germany", "2"), scope);
        Assert.Contains(("Germany", ""), scope);
        Assert.DoesNotContain(("Brasil", ""), scope);

        cfg[JobAssessment.VisaSponsorshipKey] = "0";
        Assert.DoesNotContain(("Germany", ""), LinkedInSearch.SearchScope(cfg).Select(s => (s.Location, s.FWt)));
    }
}
