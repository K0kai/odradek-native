using System.Text.Json.Nodes;
using Odradek.Core.Actions;
using Odradek.Core.Candidate;
using UglyToad.PdfPig;
using Xunit;

namespace Odradek.Core.Tests;

public sealed class TailoredResumeTests
{
    private static JsonObject Profile() => (JsonObject)JsonNode.Parse("""
    {
      "roles": [
        {"id":"R1","title":"Developer","employer":"Acme","start":"2022-03","end":"present","quote":"Developer at Acme","skills_used":["C#"],
         "responsibilities":[{"id":"R1.1","text":"Built REST APIs in C# serving 3 teams","quote":"Built REST APIs in C# serving 3 teams"}]},
        {"id":"R2","title":"Intern","employer":"Beta","start":"2020-01","end":"2021-12","quote":"Intern at Beta 2020 2021","skills_used":[],"responsibilities":[]}
      ],
      "skills": [{"id":"S1","name":"C#","quotes":[]},{"id":"S2","name":"Python","quotes":[]}],
      "transferable_skills": [], "certifications": [], "projects": [], "achievements": [],
      "education": [{"id":"E1","text":"BSc Computer Science","quote":"BSc Computer Science"}],
      "languages": [{"id":"L1","language":"English","level":"fluent","quote":"English fluent"}],
      "derived": {"total_months": 60}
    }
    """)!;

    private static JsonObject Line(string text, params string[] ids) =>
        new() { ["text"] = text, ["source_ids"] = new JsonArray(ids.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray()) };

    private static TailoredResume.Document Build(params JsonObject[] bullets)
    {
        var reply = new JsonObject
        {
            ["summary"] = Line("Developer of REST APIs.", "R1.1"),
            ["roles"] = new JsonArray(new JsonObject { ["id"] = "R1", ["bullets"] = new JsonArray(bullets.Cast<JsonNode?>().ToArray()) }),
            ["skill_ids"] = new JsonArray("S1", "S9"),
        };
        var cfg = new Dictionary<string, string> { ["candidate_name"] = "Ana Souza", ["candidate_email"] = "ana@example.com" };
        return TailoredResume.Build(Profile(), reply, cfg, "en", "Developer at Acme, March 2022. Intern at Beta 2020 2021", "We need Kubernetes and Python");
    }

    [Fact]
    public void KeepsSupportedBulletsAndEveryRole()
    {
        var document = Build(Line("Built REST APIs in C# for 3 teams", "R1.1"));
        Assert.Contains("- Built REST APIs in C# for 3 teams", document.Body);
        Assert.Contains("Developer | Acme | 03/2022 - present", document.Body);
        Assert.Contains("Intern | Beta | 2020 - 2021", document.Body); // mês não informado não é inventado
        Assert.Contains("- BSc Computer Science", document.Body); // a IA omitiu: entra o texto do perfil
        Assert.Contains("- English fluent", document.Body);
        Assert.DoesNotContain("Python", document.Body);
        Assert.Empty(document.Notes);
    }

    [Theory]
    [InlineData("Built REST APIs in C# for 12 teams")]
    [InlineData("Built REST APIs with Kubernetes")]
    [InlineData("Built APIs in Python")]
    public void DropsClaimsTheSourceDoesNotState(string claim)
    {
        var document = Build(Line(claim, "R1.1"));
        Assert.DoesNotContain(claim, document.Body);
        Assert.Contains(document.Notes, n => n.Contains(claim));
    }

    [Theory]
    [InlineData("Ran EC2 and S3 workloads", "Operated EC2 and S3 workloads")]
    [InlineData("5+ years building API services", "5 years building APIs services")]
    [InlineData("Shipped C#/.NET APIs", "Shipped .NET and C# API")]
    [InlineData("Studied Computer Science", "Estudou Ciência da Computação")]
    [InlineData("Added 39,000 lines and 1,231 files", "Adicionou 39 mil linhas em 1.231 arquivos")]
    public void TrueClaimsSurvive(string claim, string source) =>
        Assert.Empty(TailoredResume.Unsupported(claim, source, [], "Java role").Blocking);

    [Fact]
    public void LimitsWhatAModelCanDump()
    {
        var profile = Profile();
        var projects = (JsonArray)profile["projects"]!;
        var lines = new JsonArray();
        for (var i = 1; i <= 9; i++)
        {
            projects.Add(new JsonObject { ["id"] = $"P{i}", ["text"] = $"tool number {i}", ["quote"] = "" });
            lines.Add((JsonNode)Line($"tool number {i}", $"P{i}"));
        }
        var document = TailoredResume.Build(profile, new JsonObject { ["projects"] = lines }, new Dictionary<string, string>(), "en", "");
        Assert.Equal(TailoredResume.MaxProjects, document.Body.Split('\n').Count(l => l.StartsWith("- tool number")));
    }

    [Fact]
    public void WarnsAboutEducationLeftOut()
    {
        var profile = Profile();
        ((JsonArray)profile["education"]!).Add(new JsonObject { ["id"] = "E2", ["text"] = "MBA", ["quote"] = "MBA" });
        var reply = new JsonObject { ["education"] = new JsonArray(Line("BSc Computer Science", "E1")) };
        var document = TailoredResume.Build(profile, reply, new Dictionary<string, string>(), "en", "");
        Assert.Contains("Ficou de fora: MBA", document.Notes);
    }

    [Fact]
    public void PortugueseHeadingsStayInThePdf()
    {
        var bytes = LetterExport.ResumePdf("Ana\n\nExperiência Profissional\nAnalista | Acme | 2022\n- Ação\n\nFormação\n- Sistemas de Informação");
        using var pdf = PdfDocument.Open(bytes);
        var text = string.Join(' ', pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text));
        foreach (var expected in new[] { "Experiência Profissional", "Formação", "Ação", "Informação" }) Assert.Contains(expected, text);
    }

    [Fact]
    public void BulletNeedsASourceFromItsOwnRole()
    {
        var document = Build(Line("Built things", "S1"), Line("Did work", "R9"));
        Assert.DoesNotContain("- Built things", document.Body);
        Assert.DoesNotContain("- Did work", document.Body);
        Assert.Equal(2, document.Notes.Count);
    }

    [Theory]
    [InlineData("Apoiou a equipe de vendas", false)]
    [InlineData("Fez atendimento a clientes", false)]
    [InlineData("Built REST APIs in C# for 3 teams", true)]
    public void CommercialTermsNeedASource(string claim, bool kept)
    {
        var reply = new JsonObject { ["roles"] = new JsonArray(new JsonObject { ["id"] = "R1", ["bullets"] = new JsonArray(Line(claim, "R1.1")) }) };
        var body = TailoredResume.Build(Profile(), reply, new Dictionary<string, string>(), claim.StartsWith("Built") ? "en" : "pt", "", "Vendas e atendimento ao cliente").Body;
        Assert.Equal(kept, body.Contains("- " + claim));
    }

    [Fact]
    public void RoleKnownOnlyFromSupportDocumentsStaysOutOfExperience()
    {
        var profile = Profile();
        ((JsonArray)profile["roles"]!).Add(new JsonObject { ["id"] = "R3", ["title"] = "Maintainer", ["employer"] = "Guild", ["source"] = "doc", ["end"] = "present" });
        var document = TailoredResume.Build(profile, new JsonObject(), new Dictionary<string, string>(), "en", "");
        Assert.DoesNotContain("Guild |", document.Body);
        Assert.Contains(document.Notes, n => n.Contains("Guild"));
    }

    [Fact]
    public void ThinReplyIsRefused()
    {
        var profile = Profile();
        var facts = (JsonArray)profile["roles"]![0]!["responsibilities"]!;
        for (var i = 2; i <= 3; i++) facts.Add(new JsonObject { ["id"] = $"R1.{i}", ["text"] = $"fact {i}" });
        JsonObject Reply(int count) => new()
        {
            ["roles"] = new JsonArray(new JsonObject { ["id"] = "R1", ["bullets"] = new JsonArray(Enumerable.Range(1, count).Select(i => (JsonNode?)Line("x", "R1.1")).ToArray()) }),
        };
        Assert.NotNull(TailoredResume.Thin(profile, Reply(1)));
        Assert.Null(TailoredResume.Thin(profile, Reply(3)));
    }

    [Fact]
    public void PdfOfAnOlderSavedBodyKeepsRoleEmployerAndDates()
    {
        using var pdf = PdfDocument.Open(LetterExport.ResumePdf("Ana\nana@example.com | Belo Horizonte\n\nExperiência Profissional\nAnalista | Acme | 03/2022 - atual\n- Ação"));
        var text = string.Join(' ', pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text));
        foreach (var expected in new[] { "Analista", "Acme", "03/2022 - atual", "ana@example.com" }) Assert.Contains(expected, text);
    }

    [Fact]
    public void PdfTextIsExtractableWithItsSections()
    {
        var bytes = LetterExport.ResumePdf(Build(Line("Built REST APIs in C# for 3 teams", "R1.1")).Body);
        using var pdf = PdfDocument.Open(bytes);
        var text = string.Join(' ', pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text));
        foreach (var expected in new[] { "Ana Souza", "ana@example.com", "Professional Experience", "Skills", "Education", "Built REST APIs in C# for 3 teams" })
            Assert.Contains(expected, text);
    }
}
