using System.Text.Json.Nodes;
using Odradek.Core.Apply;
using Xunit;

namespace Odradek.Core.Tests;

/// <summary>
/// LinkedIn guarda os currículos enviados: a candidatura escolhe o cartão do idioma da vaga e só envia o arquivo quando ele não está lá,
/// senão a lista do site enche com uma cópia por vaga.
/// </summary>
public class StoredResumesTests
{
    private const string LinkedInUrl = "https://www.linkedin.com/jobs/view/1/";
    private const string Pt = "CV_Ana_PT.pdf Last used on 12/9/2026";
    private const string En = "CV_Ana_EN.pdf Last used on 12/1/2026";

    [Theory]
    [InlineData("CV_Ana_PT.pdf", "pt")]
    [InlineData("C:/x/CV_Ana_EN.pdf", "en")]
    [InlineData("Curriculo Ben (EN).pdf", "en")]
    [InlineData("CV_Ben.pdf", "")]
    public void Language_comes_from_the_file_name(string name, string expected) => Assert.Equal(expected, StoredResumes.Language(name));

    [Fact]
    public void Picks_the_same_file_first_then_the_same_language()
    {
        var cards = new PageElement("f0e2", "radio", "PDF", Options: [En, "Ana Resume PT.pdf Last used on 10/1/2026", Pt]);
        Assert.Equal(Pt, StoredResumes.Pick(cards, "C:/x/CV_Ana_PT.pdf"));
        var other = cards with { Options = [En, "Ana Resume PT.pdf Last used on 10/1/2026"] };
        Assert.Equal("Ana Resume PT.pdf Last used on 10/1/2026", StoredResumes.Pick(other, "C:/x/CV_Ana_PT.pdf"));
        Assert.Null(StoredResumes.Pick(cards with { Options = [En] }, "C:/x/CV_Ana_PT.pdf"));
    }

    [Fact]
    public void Only_a_choice_of_documents_is_the_resume_list()
    {
        PageSnapshot Page(params PageElement[] elements) => new(LinkedInUrl, "Apply", "", elements, []);
        Assert.Null(StoredResumes.Cards(Page(new PageElement("f0e2", "radio", "Do you have a license?", Options: ["Yes", "No"]))));
        Assert.NotNull(StoredResumes.Cards(Page(new PageElement("f0e2", "radio", "PDF", Options: [En, Pt]))));
        Assert.True(StoredResumes.Applies(LinkedInUrl));
        Assert.False(StoredResumes.Applies("https://jobs.acme.test/1"));
    }

    /// <summary>O passo "Currículo" do LinkedIn: cartões dos guardados, o botão de enviar outro e, às vezes, a lista recolhida.</summary>
    private sealed class ResumeStep
    {
        public List<string> Visible = [];
        public List<string> Hidden = [];
        public string Preselected = "";

        public PageSnapshot Page(FakeSession session)
        {
            session.Log.Add("snap");
            var expanded = session.Log.Contains("click f0e9 ");
            var options = Visible.Concat(expanded ? Hidden : []).ToList();
            var value = session.Values.GetValueOrDefault("f0e2", Preselected);
            if (session.Values.GetValueOrDefault("f0e3") is { Length: > 0 } uploaded)
            {
                options.Insert(0, $"{uploaded} Last used on 12/10/2026"); // o arquivo enviado vira cartão, já marcado
                value = options[0];
            }
            var elements = new List<PageElement>();
            if (options.Count > 0) elements.Add(new("f0e2", "radio", "PDF", Required: true, Value: value, Options: options));
            elements.Add(new("f0e3", "file", "Upload resume [jobs-document-upload-file-input-upload-resume]", Value: ""));
            if (Hidden.Count > 0 && !expanded) elements.Add(new("f0e9", "button", $"Show {Hidden.Count} more resumes"));
            elements.Add(new("f0e5", "button", "Next"));
            return new PageSnapshot(LinkedInUrl, "Apply to Acme", "Resume. Be sure to include an updated resume", elements, [], Overlay: "Apply to Acme");
        }
    }

    /// <summary>A IA insiste em enviar o arquivo e em perguntar qual cartão, como fazia antes.</summary>
    private static Task<(JsonObject, string)> Insisting(string prompt, JsonObject schema, CancellationToken ct)
    {
        JsonObject Action(string op, string id, string value = "") => new() { ["op"] = op, ["id"] = id, ["fact"] = "", ["option"] = "", ["value"] = value };
        return Task.FromResult((new JsonObject
        {
            ["page_kind"] = "form", ["notes"] = "resume step",
            ["actions"] = new JsonArray(Action("upload", "f0e3", "resume"), Action("answer", "f0e2"), Action("click", "f0e5")),
        }, "gemini/test"));
    }

    private static async Task<(FakeSession Session, List<string> Asked, List<string> Logs)> Run(ResumeStep step, string resume = "C:/x/CV_Ana_PT.pdf")
    {
        var session = new FakeSession { Custom = step.Page };
        var asked = new List<string>();
        var logs = new List<string>();
        var assistant = new ApplyAnswers((question, _) => { asked.Add(question); return Task.FromResult(("MISSING", "gemini/test")); }, []);
        await new ApplyAgent(session, Insisting, assistant, [], new JsonObject { ["profile"] = new JsonObject() }, new ApplyFiles(resume, null),
            new ApplyAgentOptions { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero, MaxSteps = 4, QuestionWait = TimeSpan.Zero },
            logs.Add, (_, _) => { }).ForRun(1).RunAsync(new ApplyJob(1, 1, "Engineer", "Acme", LinkedInUrl, "Build things."), default);
        return (session, asked, logs);
    }

    [Fact]
    public async Task Stored_resume_of_the_job_language_is_selected_instead_of_uploaded()
    {
        var (session, asked, logs) = await Run(new ResumeStep { Visible = [En, Pt], Preselected = En });
        Assert.Contains($"choose f0e2 {Pt}", session.Log);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("upload"));
        Assert.Empty(asked); // a lista de currículos nunca vira pergunta
        Assert.Contains(logs, l => l.Contains("Currículos guardados no site"));
    }

    [Fact]
    public async Task Missing_language_is_uploaded_once_and_then_reused()
    {
        var (session, asked, _) = await Run(new ResumeStep { Visible = [En], Preselected = En });
        Assert.Single(session.Log, l => l.StartsWith("upload f0e3 resume"));
        Assert.DoesNotContain(session.Log, l => l.StartsWith("choose f0e2"));
        Assert.Empty(asked);
    }

    [Fact]
    public async Task Upload_waits_for_the_next_step_before_advancing()
    {
        var (session, _, _) = await Run(new ResumeStep { Visible = [En], Preselected = En });
        var upload = session.Log.FindIndex(l => l.StartsWith("upload f0e3"));
        Assert.True(upload >= 0);
        Assert.Equal("snap", session.Log.ElementAtOrDefault(upload + 1)); // nada de "Next" no mesmo passo do envio
    }

    /// <summary>Cartões que a leitura não reconheceu (sem nome de arquivo nas opções): nunca um envio, senão uma cópia por vaga.</summary>
    [Fact]
    public async Task Unrecognized_choices_never_trigger_an_upload()
    {
        var step = new ResumeStep { Visible = ["Selected", "Select"], Preselected = "Selected" };
        var (session, _, _) = await Run(step);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("upload"));
    }

    [Fact]
    public async Task No_stored_resume_uploads_once()
    {
        var (session, _, _) = await Run(new ResumeStep());
        Assert.Single(session.Log, l => l.StartsWith("upload f0e3 resume"));
    }

    [Fact]
    public async Task Already_selected_resume_is_left_alone()
    {
        var (session, _, _) = await Run(new ResumeStep { Visible = [En, Pt], Preselected = Pt });
        Assert.DoesNotContain(session.Log, l => l.StartsWith("upload") || l.StartsWith("choose f0e2"));
    }

    [Fact]
    public async Task Collapsed_list_is_opened_before_deciding_to_upload()
    {
        var (session, _, _) = await Run(new ResumeStep { Visible = [En], Hidden = [Pt], Preselected = En });
        var more = session.Log.IndexOf("click f0e9 ");
        Assert.True(more >= 0);
        Assert.True(session.Log.IndexOf($"choose f0e2 {Pt}") > more);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("upload"));
    }

    [Fact]
    public async Task English_job_selects_the_english_card()
    {
        var (session, _, _) = await Run(new ResumeStep { Visible = [Pt, En], Preselected = Pt }, "C:/x/CV_Ana_EN.pdf");
        Assert.Contains($"choose f0e2 {En}", session.Log);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("upload"));
    }

    [Fact]
    public void Upload_recipes_are_not_recorded_on_linkedin()
    {
        var field = new PageElement("f0e3", "file", "Upload resume");
        var upload = new ApplyAction("upload", "f0e3", "resume", "resume");
        Assert.Null(ApplyRecipes.Observe(upload, field, LinkedInUrl, "form"));
        Assert.NotNull(ApplyRecipes.Observe(upload, field, "https://jobs.ashbyhq.com/acme/1", "form"));
    }
}
