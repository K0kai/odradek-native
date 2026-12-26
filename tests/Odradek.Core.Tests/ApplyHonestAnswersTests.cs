using Odradek.Core.Apply;
using Xunit;

namespace Odradek.Core.Tests;

/// <summary>
/// Vaga 2159 (Quickin): o Assistente respondeu "2 anos" de Ionic, Cordova e Capacitor, que o perfil nem cita, e os campos opcionais
/// "Cargo pretendido" e "Resumo das qualificações" ficaram em branco.
/// </summary>
public class ApplyHonestAnswersTests
{
    private const string Question = "Quantos anos de experiência prática você possui com Ionic e Cordova ou Capacitor? *";

    [Theory]
    [InlineData(Question, "Ionic|Cordova|Capacitor")]
    [InlineData("How many years of experience do you have with React, Node.js and PostgreSQL?", "React|Node.js|PostgreSQL")]
    [InlineData("Quantos anos de experiência você tem?", "")]
    [InlineData("Há quantos anos você já usa C (linguagem de programação) no trabalho?", "C")]
    [InlineData("Há quantos anos você já usa Microsoft SQL Server no trabalho?", "Microsoft SQL Server")]
    [InlineData("How many years have you used Python at work?", "Python")]
    public void The_technologies_of_a_years_question_are_listed(string question, string expected) =>
        Assert.Equal(expected, string.Join("|", SensitiveFields.SkillsAsked(question)));

    [Fact]
    public void A_technology_counts_only_when_the_candidate_data_names_it()
    {
        const string context = "Skills: React Native, Laravel, TanStack Query. Experiência em desenvolvimento backend.";
        Assert.False(ApplyAnswers.MentionsAny(context, ["Ionic", "Cordova", "Capacitor"]));
        Assert.True(ApplyAnswers.MentionsAny(context, ["Ionic", "Laravel"]));
        Assert.True(ApplyAnswers.MentionsAny(context, ["desenvolvimento backend"]));
        Assert.False(ApplyAnswers.MentionsAny("React Native", ["Native Script"]));
    }

    [Fact]
    public async Task Choice_groups_that_share_a_section_heading_as_label_go_to_the_user_one_by_one()
    {
        // Caso real (Aurora, vaga 2216): as quatro perguntas Sim/Não chegaram como "3.Questions" e o Assistente respondeu no escuro.
        var asked = false;
        var answers = new ApplyAnswers((_, _) => { asked = true; return Task.FromResult(("No", "gemini/x")); }, []);
        var first = new PageElement("f0e23", "radio", "3.Questions", Required: true, Options: ["Yes", "No"]);
        var (answered, open) = await answers.ResolveAsync([first, first with { Id = "f0e25" }], "Vaga: X", CancellationToken.None);
        Assert.False(asked);
        Assert.Empty(answered);
        Assert.Equal(2, open.Select(q => q.Question).Distinct().Count());
    }

    [Fact]
    public async Task Years_of_a_technology_the_profile_never_mentions_go_to_the_user_instead_of_the_model_guess()
    {
        var answers = new ApplyAnswers((_, _) => Task.FromResult(("2 anos", "gemini/x")), [])
        {
            Mentions = (_, skills) => ApplyAnswers.MentionsAny("React Native, Laravel", skills),
        };
        var element = new PageElement("f0e1", "textarea", Question, Required: true);
        var (answered, open) = await answers.ResolveAsync([element], "Vaga: X", CancellationToken.None);
        Assert.Empty(answered);
        Assert.Single(open);
    }

    [Fact]
    public async Task Years_of_a_technology_the_profile_mentions_are_still_answered()
    {
        var answers = new ApplyAnswers((_, _) => Task.FromResult(("3", "gemini/x")), [])
        {
            Mentions = (_, skills) => ApplyAnswers.MentionsAny("React Native, Laravel", skills),
        };
        var element = new PageElement("f0e1", "text", "Quantos anos de experiência você possui com Laravel?", Required: true);
        var (answered, open) = await answers.ResolveAsync([element], "Vaga: X", CancellationToken.None);
        Assert.Single(answered);
        Assert.Empty(open);
    }

    [Theory]
    [InlineData("Cargo pretendido", "text", true)]
    [InlineData("Resumo das qualificações", "textarea", true)]
    [InlineData("Desired position", "text", true)]
    [InlineData("Nível de experiência", "combobox", true)]
    [InlineData("Categoria profissional", "combobox", true)]
    [InlineData("País", "combobox", false)]
    [InlineData("Nome completo", "text", false)]
    [InlineData("Qual sua pretensão salarial?", "text", false)]
    public void Optional_target_role_and_summary_fields_are_worth_filling(string label, string kind, bool expected) =>
        Assert.Equal(expected, SensitiveFields.IsUsefulOptional(new PageElement("f0e1", kind, label)));

    [Fact]
    public void A_filled_required_or_failing_optional_field_is_left_alone()
    {
        Assert.False(SensitiveFields.IsUsefulOptional(new PageElement("f0e1", "text", "Cargo pretendido", Value: "Dev")));
        Assert.False(SensitiveFields.IsUsefulOptional(new PageElement("f0e1", "text", "Cargo pretendido", Required: true)));
        Assert.False(SensitiveFields.IsUsefulOptional(new PageElement("f0e1", "text", "Cargo pretendido", Error: "inválido")));
    }

    // Vaga 2170 (LinkedIn): o Assistente respondeu só "MISSING" (sem dois-pontos) e a palavra foi digitada no campo de anos.
    [Theory]
    [InlineData("MISSING")]
    [InlineData("FALTA")]
    [InlineData("MISSING: tempo de uso do SQL Server")]
    public async Task A_bare_missing_reply_is_never_typed_into_the_field(string reply)
    {
        var answers = new ApplyAnswers((_, _) => Task.FromResult((reply, "gemini/x")), []);
        var element = new PageElement("f0e1", "text", "Qual é a sua cidade natal? *", Required: true);
        var (answered, open) = await answers.ResolveAsync([element], "Vaga: X", CancellationToken.None);
        Assert.Empty(answered);
        Assert.Single(open);
    }

    [Fact]
    public void A_one_letter_language_is_not_found_inside_c_sharp_or_c_plus_plus()
    {
        Assert.False(ApplyAnswers.MentionsAny("Skills: C#, C++, Java", ["C"]));
        Assert.True(ApplyAnswers.MentionsAny("Skills: C, Java", ["C"]));
        Assert.True(ApplyAnswers.MentionsAny("Skills: C#, C++", ["C++"]));
    }

    // Vaga 2178 (SmartRecruiters): "Cargo" e "Instituição" são buscas com lista; o "fill" da IA era recusado e o campo obrigatório ficava vazio.
    [Fact]
    public void A_fill_on_a_search_list_field_becomes_a_question_or_a_choice_instead_of_being_refused()
    {
        var combo = new PageElement("f0e60", "combobox", "Cargo *", Required: true);
        var page = new PageSnapshot("https://jobs.smartrecruiters.com/x", "Apply", "Form", [combo], []);
        var step = new AgentStep("form", [new ApplyAction("fill", "f0e60", "Desenvolvedor", "")], "");
        var asked = ActionValidator.Validate(step, page, [], false);
        Assert.Empty(asked.Rejected);
        Assert.Single(asked.ToAnswer);

        var facts = new List<CandidateFact> { new("ext:educationInstitution", "Institution", "Centro Universitário Newton Paiva") };
        var school = new PageElement("f0e61", "combobox", "Instituição *", Required: true);
        var chosen = ActionValidator.Validate(
            new AgentStep("form", [new ApplyAction("fill", "f0e61", "Newton Paiva", "ext:educationInstitution")], ""),
            new PageSnapshot("https://jobs.smartrecruiters.com/x", "Apply", "Form", [school], []), facts, false);
        var action = Assert.Single(chosen.Ready);
        Assert.Equal("choose", action.Op);
        Assert.Equal("Centro Universitário Newton Paiva", action.Value);
    }

    [Fact]
    public void A_rescue_click_without_finite_coordinates_is_rejected()
    {
        var page = new PageSnapshot("https://x.test", "t", "b", [], []);
        var reply = new System.Text.Json.Nodes.JsonObject { ["status"] = "act", ["op"] = "click_point", ["x"] = "NaN", ["y"] = 500 };
        var step = ApplyRescue.Validate(reply, page, [], [], e => e.Label);
        Assert.Empty(step.Actions);
        Assert.NotNull(step.Rejected);
    }

    [Fact]
    public void SmartRecruiters_draft_cards_made_by_the_resume_reader_are_discarded_not_filled()
    {
        var hint = ApplyPrompt.SiteHint("https://jobs.smartrecruiters.com/oneclick-ui/company/AFRY/publication/x");
        Assert.Contains("Cancelar", hint);
        Assert.Contains("optional", hint);
    }

    // Vaga 2188 (Indeed): "Você está trabalhando atualmente?" saiu "Sim" por um projeto pessoal marcado como atual e por uma empresa atual esquecida.
    [Theory]
    [InlineData("Você está trabalhando atualmente? *", true)]
    [InlineData("Você trabalha atualmente?", true)]
    [InlineData("Are you currently employed?", true)]
    [InlineData("Onde você trabalha atualmente?", false)]
    [InlineData("Qual a empresa em que você trabalha atualmente?", false)]
    [InlineData("Você já foi colaborador da Cielo?", false)]
    public void Employment_status_questions_belong_to_the_user(string label, bool expected) =>
        Assert.Equal(expected, SensitiveFields.IsEmploymentStatus(label));

    [Fact]
    public async Task Employment_status_is_asked_never_answered_by_the_assistant_and_not_saved_by_default()
    {
        var answers = new ApplyAnswers((_, _) => Task.FromResult(("Sim", "gemini/x")), []);
        var element = new PageElement("f0e1", "radio", "Você está trabalhando atualmente? *", Required: true, Options: ["Sim", "Não"]);
        var (answered, open) = await answers.ResolveAsync([element], "Vaga: X", CancellationToken.None);
        Assert.Empty(answered);
        Assert.Equal(["Sim", "Não"], Assert.Single(open).Options);
        Assert.False(ApplyStore.SaveByDefault("Você está trabalhando atualmente? *"));
    }

    // Vaga 2188 (Indeed): "Como você chegou até a vaga?" e o segmento tinham o erro na tela, mas o site não os marcava como obrigatórios:
    // a pergunta era descartada em silêncio e só a do segmento chegava ao usuário.
    [Fact]
    public async Task A_question_with_the_site_error_on_screen_is_asked_even_when_not_marked_required()
    {
        var answers = new ApplyAnswers((_, _) => Task.FromResult(("MISSING: segmento", "gemini/x")), []) { Job = new ApplyJob(1, 1, "Dev", "Cielo", "https://br.indeed.com/viewjob?jk=1", "x") };
        var heard = new PageElement("f0e2", "select", "Como você chegou até a vaga da Cielo?", Options: ["Selecione uma opção", "Redes sociais", "Indicação"], Error: "Escolha uma opção para continuar.");
        var segment = new PageElement("f0e3", "select", "Qual o último segmento trabalhado?", Options: ["Selecione uma opção", "Financeiro"], Error: "Escolha uma opção para continuar.");
        var (answered, open) = await answers.ResolveAsync([heard, segment], "Vaga: X", CancellationToken.None);
        Assert.Empty(answered);
        Assert.Equal(2, open.Count);
        Assert.All(open, q => Assert.True(q.Required));
    }

    // Vaga 2188 (Indeed): a lista personalizada mostrava "Selecione uma opção"; lido como valor, a pergunta parecia respondida e toda ação
    // da IA nela voltava como "já está preenchido" até a candidatura travar.
    [Theory]
    [InlineData("combobox", "Selecione uma opção", "")]
    [InlineData("select", "-- Selecione --", "")]
    [InlineData("combobox", "Select an option", "")]
    [InlineData("combobox", "Indeed", "Indeed")]
    [InlineData("text", "Selecione uma opção", "Selecione uma opção")]
    public void A_list_that_still_shows_its_placeholder_has_no_value(string kind, string shown, string expected) =>
        Assert.Equal(expected, ActionValidator.WithoutPlaceholder(kind, shown));

    [Fact]
    public async Task A_dropdown_with_its_placeholder_is_a_pending_question_not_an_answered_one()
    {
        var answers = new ApplyAnswers((_, _) => Task.FromResult(("MISSING: segmento", "gemini/x")), []);
        var segment = new PageElement("f0e24", "combobox", "Qual o último segmento trabalhado? * obrigatório",
            Value: ActionValidator.WithoutPlaceholder("combobox", "Selecione uma opção"), Error: "Escolha uma opção para continuar.");
        Assert.False(ActionValidator.Redundant(new ApplyAction("choose", "f0e24", "Financeiro"), segment));
        var (_, open) = await answers.ResolveAsync([segment], "Vaga: X", CancellationToken.None);
        Assert.Single(open);
    }

    // Vaga 2897 (Quickin): a IA preencheu "Cargo pretendido" com o fato da empresa atual.
    [Theory]
    [InlineData("Cargo pretendido *", false)]
    [InlineData("Empresa atual", true)]
    public void A_company_fact_never_fills_the_desired_position(string label, bool written)
    {
        var facts = new List<CandidateFact> { new("cfg:candidate_current_company", "Current company", "Codificar Sistemas") };
        var element = new PageElement("f0e1", "text", label, Required: true);
        var result = ActionValidator.Validate(new AgentStep("form", [new ApplyAction("fill", "f0e1", "", "cfg:candidate_current_company")], ""),
            new PageSnapshot("https://jobs.quickin.io/x", "t", "b", [element], []), facts, false);
        Assert.Equal(written ? 1 : 0, result.Ready.Count);
        Assert.Equal(written ? 0 : 1, result.ToAnswer.Count);
    }

    [Theory]
    [InlineData("Cargo pretendido *", true)]
    [InlineData("Qual o cargo pretendido?", true)]
    [InlineData("Qual é a sua função desejada? *", true)]
    [InlineData("Desired position", true)]
    [InlineData("Quantos anos de experiência você tem no cargo pretendido?", false)]
    [InlineData("Por que você se interessa pelo cargo pretendido?", false)]
    public void Only_the_field_itself_counts_as_desired_position(string label, bool expected) =>
        Assert.Equal(expected, SensitiveFields.IsDesiredPosition(label));

    // Vaga 2957 (LinkedIn/HST): "No" em React e Docker, que o currículo cita.
    [Theory]
    [InlineData("Possui conhecimento sólido em Docker e Orchestrador?*", "No", false)]
    [InlineData("Possui conhecimento sólido em Docker e Orchestrador?*", "Yes", true)]
    [InlineData("Você tem ensino superior completo? *", "No", true)]
    public async Task The_assistant_never_declares_no_to_a_skill_on_its_own(string label, string reply, bool filled)
    {
        var answers = new ApplyAnswers((_, _) => Task.FromResult((reply, "gemini/x")), []);
        var element = new PageElement("f0e1", "select", label, Required: true, Options: ["Select an option", "Yes", "No"]);
        var (answered, open) = await answers.ResolveAsync([element], "Vaga: X", CancellationToken.None);
        Assert.Equal(filled ? 1 : 0, answered.Count);
        Assert.Equal(filled ? 0 : 1, open.Count);
    }

    [Fact]
    public async Task A_multiple_choice_list_is_asked_with_its_options_and_takes_several()
    {
        var element = new PageElement("f0e26", CheckboxGroups.Multi, "Em quais áreas? *", Required: true, Options: ["Back-end.", "Front-end.", "Cloud."]);
        var answers = new ApplyAnswers((_, _) => Task.FromResult(("MISSING", "gemini/x")), []);
        var (_, open) = await answers.ResolveAsync([element], "Vaga: X", CancellationToken.None);
        Assert.True(Assert.Single(open).Multiple);
        var action = ApplyAnswers.ToAction(element, "Back-end.; Front-end.");
        Assert.Equal(("choose", "f0e26", "Back-end.; Front-end."), (action!.Op, action.Id, action.Value));
    }

    // Vaga 2959 (Indeed): a pretensão vinha "contratação: não informada" com PJ/CLT logo abaixo, já em CLT.
    [Fact]
    public async Task The_contract_choice_beside_the_salary_is_asked_together_with_it()
    {
        var answers = new ApplyAnswers((_, _) => Task.FromResult(("CLT", "gemini/x")), [])
        { Job = new ApplyJob(2959, 1, "Product Builder", "Way2", "https://br.indeed.com/viewjob?jk=1", "x") };
        var salary = new PageElement("f0e23", "text", "Pretensão salarial *", Required: true);
        var contract = new PageElement("f0e28", "radio", "A qual tipo de contrato essa remuneração se refere? *", Required: true, Value: "CLT", Options: ["PJ", "CLT"]);
        var (answered, open) = await answers.ResolveAsync([salary, contract], "Vaga: X", CancellationToken.None);
        Assert.Empty(answered);
        Assert.Contains("PJ ou CLT", open[0].Question);
        Assert.Equal(["PJ", "CLT"], open[1].Options);
        Assert.Contains("#2959", open[1].Question);
    }

    [Fact]
    public async Task A_desired_position_without_an_answer_takes_the_title_of_the_job()
    {
        var answers = new ApplyAnswers((_, _) => Task.FromResult(("MISSING: cargo", "gemini/x")), [])
        { Job = new ApplyJob(1, 1, "Analista de Documentação", "IDG", "https://jobs.quickin.io/x", "x") };
        var (answered, open) = await answers.ResolveAsync([new PageElement("f0e1", "text", "Cargo pretendido *", Required: true)], "Vaga: X", CancellationToken.None);
        Assert.Empty(open);
        Assert.Equal("Analista de Documentação", Assert.Single(answered).Action.Value);
    }

    [Fact]
    public void The_summary_is_asked_as_a_text_to_write()
    {
        var prompt = ApplyAnswers.BuildQuestion(new PageElement("f0e1", "textarea", "Resumo das qualificações"), "Resumo das qualificações", "Vaga: X");
        Assert.Contains("Do not reply FALTA/MISSING", prompt);
    }

    [Fact]
    public void Questions_seen_on_real_forms_are_classified()
    {
        static PageElement Field(string label) => new("f0e1", "textarea", label);
        Assert.True(SensitiveFields.IsPersonalTies("Você possui algum familiar, amigo(a) ou pessoa com vínculo que trabalhe na empresa?"));
        Assert.True(SensitiveFields.IsPersonalTies("Você possui parentesco que trabalhe atualmente na Zig?"));
        Assert.False(SensitiveFields.IsPersonalTies("Are you familiar with Python? Please, describe."));
        Assert.True(SensitiveFields.IsYears(Field("Quanto tempo de experiência como Analista de Dados?")));
        Assert.True(SensitiveFields.IsYears(Field("Há quanto tempo você trabalha profissionalmente com C# e .NET?")));
        Assert.True(ActionValidator.IsWorkAuthorization("Will you now or in the future require the support of Dotmatics to maintain that authorization?"));
    }
}
