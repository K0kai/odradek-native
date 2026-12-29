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
        await new ApplyAgent(session, Insisting, assistant, [], new ApplyFiles(resume, null),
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

    private const string IndeedResumeUrl = "https://smartapply.indeed.com/beta/indeedapply/form/resume-selection";

    [Fact]
    public void Indeed_list_mixes_the_file_and_the_site_resume()
    {
        var cards = new PageElement("f0e2", "radio", "Resume", Options: ["Indeed Resume", "ana-cv-pt.pdf"]);
        Assert.NotNull(StoredResumes.Cards(new PageSnapshot(IndeedResumeUrl, "", "", [cards], [])));
        Assert.Null(StoredResumes.Cards(new PageSnapshot(LinkedInUrl, "", "", [cards], [])));
        Assert.True(StoredResumes.Applies("https://ca.indeed.com/viewjob?jk=1"));
        Assert.Null(StoredResumes.Pick(cards, "C:/x/CV_Ana_EN.pdf"));
    }

    [Theory]
    [InlineData("Resume ana-cv-pt.pdf Download Edit", "C:/x/CV_Ana_EN.pdf", "ana-cv-pt.pdf")]
    [InlineData("Resume CV_Ana_EN.pdf Download Edit", "C:/x/CV_Ana_EN.pdf", "")]
    [InlineData("Resume ana-cv-pt.pdf", "C:/x/CV_Ana_PT.pdf", "")]
    [InlineData("Resume Indeed Resume Cover_Letter_Ana.pdf", "C:/x/CV_Ana_EN.pdf", "")]
    public void Review_page_in_the_wrong_language_is_caught(string text, string prepared, string expected) =>
        Assert.Equal(expected, StoredResumes.WrongLanguage(text, prepared));

    [Fact]
    public async Task Indeed_preselected_portuguese_file_is_replaced_before_continuing()
    {
        var session = new FakeSession
        {
            Custom = s => new PageSnapshot(IndeedResumeUrl, "Resume", "ana-cv-pt.pdf",
                [new("f0e3", "file", "Upload a resume"), new("f0e5", "button", "Continue")], []),
        };
        await new ApplyAgent(session, Insisting, new ApplyAnswers((_, _) => Task.FromResult(("MISSING", "gemini/test")), []), [], 
            new ApplyFiles("C:/x/CV_Ana_EN.pdf", null), new ApplyAgentOptions { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero, MaxSteps = 1 },
            _ => { }, (_, _) => { }).ForRun(1).RunAsync(new ApplyJob(1, 1, "Engineer", "Acme", "https://ca.indeed.com/viewjob?jk=1", "Build things."), default);
        Assert.Contains(session.Log, l => l.StartsWith("upload f0e3 resume"));
        Assert.DoesNotContain(session.Log, l => l.StartsWith("click f0e5"));
    }

    [Fact]
    public void Tailored_resume_accepts_only_its_own_file()
    {
        var cards = new PageElement("f0e2", "radio", "PDF", Options: [En, Pt]);
        Assert.Null(StoredResumes.Pick(cards, "C:/x/CV_Ana_7_EN.pdf", exactOnly: true));
        Assert.Equal("CV_Ana_EN.pdf", StoredResumes.WrongLanguage("Resume CV_Ana_EN.pdf", "C:/x/CV_Ana_7_EN.pdf", exactOnly: true));
        Assert.Equal("", StoredResumes.WrongLanguage("Resume CV_Ana_7_EN.pdf", "C:/x/CV_Ana_7_EN.pdf", exactOnly: true));
    }

    [Theory]
    [InlineData("Substituiu processo manual de dois a três dias por execução automatizada", "en", true)]
    [InlineData("Tratamento e processamento de dados em planilhas", "en", true)]
    [InlineData("Technology degree, Centro Universitário Newton Paiva", "en", false)]
    [InlineData("Built a desktop tool to automate the work of the team", "pt", true)]
    [InlineData("Criou uma ferramenta em C# para automatizar o processo", "pt", false)]
    public void Resume_lines_in_the_other_language_are_recognized(string text, string language, bool expected) =>
        Assert.Equal(expected, Odradek.Core.Candidate.TailoredResume.Foreign(text, language));

    [Fact]
    public async Task Indeed_review_with_the_other_language_stops_before_approval()
    {
        var session = new FakeSession
        {
            Custom = s => new PageSnapshot("https://smartapply.indeed.com/beta/indeedapply/form/review-module", "Review", "Resume ana-cv-pt.pdf Download Edit",
                [new("f0e5", "button", "Submit your application")], []),
        };
        Task<(JsonObject, string)> Submit(string prompt, JsonObject schema, CancellationToken ct) => Task.FromResult((new JsonObject
        {
            ["page_kind"] = "review", ["notes"] = "review",
            ["actions"] = new JsonArray(new JsonObject { ["op"] = "submit", ["id"] = "f0e5", ["fact"] = "", ["option"] = "", ["value"] = "" }),
        }, "gemini/test"));
        var logs = new List<string>();
        var outcome = await new ApplyAgent(session, Submit, new ApplyAnswers((_, _) => Task.FromResult(("MISSING", "gemini/test")), []), [], 
            new ApplyFiles("C:/x/CV_Ana_EN.pdf", null), new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero, MaxSteps = 3, Settle = TimeSpan.Zero },
            logs.Add, (_, _) => { }).ForRun(1).RunAsync(new ApplyJob(1, 1, "Engineer", "Acme", "https://ca.indeed.com/viewjob?jk=1", "Build things."), default);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("click f0e5"));
        Assert.Contains("ana-cv-pt.pdf", outcome.ToString());
    }

    [Fact]
    public void Tailored_resume_is_remembered_by_the_run_that_asked_for_it()
    {
        using var t = new TempDb();
        long Job(string id)
        {
            using var connection = t.Db.Open();
            return Dapper.SqlMapper.ExecuteScalar<long>(connection,
                "INSERT INTO jobs(source,source_id,title,company,location,url,description,first_seen_at,status,fingerprint) VALUES('x',@id,'Dev','Acme','','https://a.test/'||@id,'d','2026-12-26','worth',@id) RETURNING id", new { id });
        }
        var store = new ApplyStore(t.Db);
        Assert.True(store.Get(store.Enqueue(Job("1"), "", tailoredResume: true)!.Value)!.TailoredResume);
        Assert.False(store.Get(store.Enqueue(Job("2"))!.Value)!.TailoredResume);
    }

    [Fact]
    public void Apply_answers_follow_the_tailored_resume_when_there_is_one()
    {
        Assert.DoesNotContain("resume attached", ApplyRunner.FitToRole(null));
        Assert.Contains("Coordinated daily operations", ApplyRunner.FitToRole("Coordinated daily operations"));
    }

    [Fact]
    public async Task Security_clearance_is_yours_to_answer_and_a_placeholder_is_not_an_answer()
    {
        var level = new PageElement("f0e1", "select", "Security Clearance Level*", Required: true, Options: ["Please Select", "None", "Secret"]);
        var country = new PageElement("f0e2", "select", "Office*", Required: true, Options: ["Please Select", "Remote"]);
        var asked = 0;
        var answers = new ApplyAnswers((_, _) => { asked++; return Task.FromResult(("Please Select", "gemini/test")); }, []);
        var (answered, open) = await answers.ResolveAsync([level, country], "Job", default);
        Assert.Empty(answered);
        Assert.Equal(["f0e1", "f0e2"], open.Select(q => q.ElementId));
        Assert.Equal(1, asked); // a credencial nem vai à IA
        Assert.True(SensitiveFields.NeedsOwnAnswer(level));
    }

    [Fact]
    public void Translation_replaces_lines_and_skill_names_but_never_numbers()
    {
        var profile = new JsonObject { ["skills"] = new JsonArray(new JsonObject { ["id"] = "S1", ["name"] = "Documentação técnica" }) };
        JsonObject Line(string text) => new() { ["text"] = text };
        var reply = new JsonObject { ["achievements"] = new JsonArray(Line("Processou picos de 20 unidades"), Line("Atendeu 3 equipes")), ["skill_ids"] = new JsonArray("S1") };
        JsonObject To(int n, string text) => new() { ["n"] = n, ["text"] = text };
        Odradek.Core.Candidate.TailoredResume.Translate(profile, reply,
            new JsonObject { ["lines"] = new JsonArray(To(1, "Processed peaks of 20 units"), To(2, "Served 30 teams"), To(3, "Technical documentation")) });
        Assert.Equal("Processed peaks of 20 units", (string?)reply["achievements"]![0]!["text"]);
        Assert.Equal("Atendeu 3 equipes", (string?)reply["achievements"]![1]!["text"]);
        Assert.Equal("Technical documentation", (string?)profile["skills"]![0]!["name"]);
    }

    [Theory]
    [InlineData("Are you comfortable conducting cold calls and talking to the team?", "Linguagens de programação: C#. Dados e ferramentas: PostgreSQL", true)]
    [InlineData("Are you comfortable conducting cold calls and talking to the team?", "Yes, with the team and for the clients", false)]
    [InlineData("Você tem experiência com atendimento de clientes?", "Sim, com o time de suporte para a empresa", false)]
    public void Portuguese_draft_under_an_english_question_is_answered_again(string label, string value, bool expected) =>
        Assert.Equal(expected, ApplyAgent.StaleDraft(new PageElement("f0e1", "textarea", label, Value: value)));

    [Fact]
    public async Task Restored_draft_of_an_earlier_answer_becomes_your_question_when_there_is_no_new_one()
    {
        const string draft = "I have built strong experience in relationship-building and community engagement.";
        var previous = ApplyAgent.AssistantAnswers([$"18:16:44 Resposta (Assistente): Please describe your outreach → {draft[..60]}\n18:16:45 Outra linha"]);
        Assert.Equal([draft[..60].TrimEnd()], previous);
        var session = new FakeSession
        {
            Custom = s => new PageSnapshot("https://smartapply.indeed.com/beta/indeedapply/form/questions-module/questions/1", "Questions", "",
                [new("f0e1", "textarea", "Please describe your outreach experience", Value: draft), new("f0e5", "button", "Continue")], []),
        };
        Task<(JsonObject, string)> Continue(string prompt, JsonObject schema, CancellationToken ct) => Task.FromResult((new JsonObject
        {
            ["page_kind"] = "form", ["notes"] = "questions",
            ["actions"] = new JsonArray(new JsonObject { ["op"] = "click", ["id"] = "f0e5", ["fact"] = "", ["option"] = "", ["value"] = "" }),
        }, "gemini/test"));
        var outcome = await new ApplyAgent(session, Continue, new ApplyAnswers((_, _) => Task.FromResult(("MISSING: outreach", "gemini/test")), []), [], 
            new ApplyFiles(null, null), new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero, MaxSteps = 3, QuestionWait = TimeSpan.Zero, PreviousAnswers = previous },
            _ => { }, (_, _) => { }).ForRun(1).RunAsync(new ApplyJob(1, 1, "Assistant", "Acme", "https://ca.indeed.com/viewjob?jk=1", "Outreach."), default);
        Assert.Equal(ApplyStates.Question, outcome.State);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("click f0e5"));
    }

    [Theory]
    [InlineData("Buscamos un ingeniero con perfil técnico para liderar la implementación de la inteligencia artificial y la automatización de procesos en una empresa.", true)]
    [InlineData("Nous recherchons un développeur pour une équipe avec des projets et vous travaillerez avec les clients.", true)]
    [InlineData("Buscamos uma pessoa desenvolvedora com experiência em automação de processos para atuar no time de dados e você vai trabalhar com APIs.", false)]
    [InlineData("We are looking for an engineer with experience in automation to join the team and work with our clients.", false)]
    public void Job_in_another_language_is_recognized(string text, bool other) => Assert.Equal(other, Odradek.Core.Collector.LanguageDetector.IsOther(text));

    [Theory] // holandês e croata não têm lista própria; português de Portugal continua sendo português
    [InlineData("Voor een ambitieus bedrijf in de regio Brugge zoeken we een ontwikkelaar met focus op slimme processen en data.", true)]
    [InlineData("Tražimo inženjera strojnog učenja koji će razvijati modele, pripremati podatke i surađivati s timom na novim proizvodima.", true)]
    [InlineData("A empresa está a recrutar um programador para integrar um projeto internacional em Lisboa, com foco no desenvolvimento de aplicações.", false)]
    public void Unlisted_languages_are_recognized_in_long_texts(string paragraph, bool other) =>
        Assert.Equal(other, Odradek.Core.Collector.LanguageDetector.IsOther("Software Engineer .NET\n" + string.Join(' ', Enumerable.Repeat(paragraph, 5))));

    [Fact]
    public void A_rewritten_tailored_resume_gets_a_new_file_name()
    {
        var old = ApplyRunner.TailoredFileName("Ana", 7, "en", "old text");
        var rewritten = ApplyRunner.TailoredFileName("Ana", 7, "en", "new text");
        Assert.NotEqual(old, rewritten);
        Assert.Equal("en", StoredResumes.Language(rewritten));
        Assert.Null(StoredResumes.Pick(new PageElement("f0e2", "radio", "Resume", Options: [old]), rewritten, exactOnly: true));
    }
}
