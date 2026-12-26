using System.Text.Json.Nodes;
using Dapper;
using Odradek.Core.Apply;
using Odradek.Core.Data;

namespace Odradek.Core.Tests;

public class ActionValidatorTests
{
    private static readonly List<CandidateFact> Facts =
    [
        new("cfg:first_name", "First name", "Ana"),
        new("cfg:candidate_email", "Email", "ana@example.com"),
        new("cfg:candidate_city", "City", "São Paulo, SP"),
        new("cfg:candidate_phone", "Phone", "(11) 99999-0000"),
        new("cfg:candidate_country", "Country", "Brasil"),
    ];

    private static PageSnapshot Page(params PageElement[] elements) => new("https://jobs.acme.test/apply", "Apply", "", elements, []);

    [Fact]
    public void Fill_takes_the_value_from_the_cited_fact_never_from_the_ai()
    {
        var page = Page(new PageElement("f0e1", "text", "First name", Required: true), new PageElement("f0e2", "text", "City"));
        var step = new AgentStep("form", [new("fill", "f0e1", "Maria", "cfg:first_name"), new("fill", "f0e2", "São Paulo", "cfg:candidate_city")], "");
        var result = ActionValidator.Validate(step, page, Facts, allowConsent: false);
        Assert.Equal("Ana", result.Ready[0].Value); // "Maria" não é o mesmo dado: o fato vale
        Assert.Equal("São Paulo", result.Ready[1].Value); // reformatação com as mesmas palavras do fato é aceita
        Assert.All(result.Ready, a => Assert.StartsWith("fact:", a.Source));
    }

    [Fact]
    public void Fill_without_a_known_fact_becomes_a_question()
    {
        var page = Page(new PageElement("f0e1", "text", "Years of experience with Kubernetes", Required: true));
        var result = ActionValidator.Validate(new AgentStep("form", [new("fill", "f0e1", "5", "")], ""), page, Facts, false);
        Assert.Empty(result.Ready);
        Assert.Equal("f0e1", Assert.Single(result.ToAnswer).Id);
    }

    [Fact]
    public void A_click_on_the_final_button_is_a_submit_and_waits_for_required_fields()
    {
        var page = Page(new PageElement("f0e1", "text", "Email", Required: true), new PageElement("f0e9", "button", "Submit application"));
        var early = ActionValidator.Validate(new AgentStep("form", [new("click", "f0e9")], ""), page, Facts, false);
        Assert.DoesNotContain(early.Ready, a => a.Op is "submit" or "click");
        Assert.Null(early.Submit);
        Assert.Contains(early.ToAnswer, e => e.Id == "f0e1");

        var ready = ActionValidator.Validate(new AgentStep("form", [new("fill", "f0e1", "", "cfg:candidate_email"), new("click", "f0e9")], ""), page, Facts, false);
        Assert.Equal(["fill"], ready.Ready.Select(a => a.Op));
        Assert.Equal("submit", ready.Submit?.Op);
    }

    [Fact]
    public void Consent_is_only_checked_when_allowed()
    {
        var page = Page(new PageElement("f0e1", "checkbox", "I agree to the privacy policy", Required: true));
        var step = new AgentStep("form", [new("check", "f0e1")], "");
        Assert.Single(ActionValidator.Validate(step, page, Facts, allowConsent: false).ToAnswer);
        Assert.Equal("check", Assert.Single(ActionValidator.Validate(step, page, Facts, allowConsent: true).Ready).Op);
    }

    [Fact]
    public void Choose_must_pick_an_existing_option()
    {
        var page = Page(new PageElement("f0e1", "select", "Country", Options: ["Select...", "Brazil", "Brasil", "United States"]));
        var ok = ActionValidator.Validate(new AgentStep("form", [new("choose", "f0e1", "brasil", "cfg:candidate_country")], ""), page, Facts, false);
        Assert.Equal("Brasil", Assert.Single(ok.Ready).Value);
        var page2 = Page(new PageElement("f0e1", "select", "Country", Options: ["Argentina", "Chile"]));
        var bad = ActionValidator.Validate(new AgentStep("form", [new("choose", "f0e1", "Brazil", "cfg:candidate_country")], ""), page2, Facts, false);
        Assert.Empty(bad.Ready);
        Assert.Single(bad.ToAnswer);
    }

    [Fact]
    public void Unknown_ids_and_disabled_elements_are_rejected()
    {
        var page = Page(new PageElement("f0e1", "button", "Next", Disabled: true));
        var result = ActionValidator.Validate(new AgentStep("form", [new("click", "f0e1"), new("click", "f0e7")], ""), page, Facts, false);
        Assert.Empty(result.Ready);
        Assert.Equal(2, result.Rejected.Count);
    }

    // A pergunta de texto longo ia para o Assistente sem instrução nenhuma, e ele a devolvia como "FALTA:" — o usuário é que
    // respondia à mão (vaga 1087). Agora o campo diz que a pergunta é para ser respondida.
    [Fact]
    public void A_free_text_question_asks_the_assistant_to_answer_it()
    {
        var longField = ApplyAnswers.BuildQuestion(new PageElement("f0e1", "textarea", "Como você garante que o código segue as boas práticas de arquitetura?"), "Como você garante que o código segue as boas práticas de arquitetura?", "Job: X");
        Assert.Contains("free-text answer field", longField);
        Assert.Contains("write the answer the question asks for", longField);

        Assert.Contains("short single-line field", ApplyAnswers.BuildQuestion(new PageElement("f0e2", "text", "Cidade"), "Cidade", "Job: X"));
        Assert.Contains("This is a choice field", ApplyAnswers.BuildQuestion(new PageElement("f0e3", "select", "Nível", Options: ["Júnior", "Pleno"]), "Nível", "Job: X"));
    }

    [Theory]
    [InlineData("+55 11 99999-0000", "(11) 99999-0000", true)]
    [InlineData("11999990000", "(11) 99999-0000", true)]
    [InlineData("1234", "(11) 99999-0000", false)]
    [InlineData("São Paulo", "São Paulo, SP", true)]
    [InlineData("Rio de Janeiro", "São Paulo, SP", false)]
    [InlineData("", "x", false)]
    public void Same_data_allows_only_reformatting(string proposed, string fact, bool expected) =>
        Assert.Equal(expected, ActionValidator.SameData(proposed, fact));

    // O fato guarda a data em ISO; o site pede DD/MM/YYYY e recusa o resto. Antes, a reformatação era descartada e a data
    // continuava no formato errado com erro na tela: a candidatura travava "sem motivo" (vaga 1126).
    [Theory]
    [InlineData("18/01/2003", "2003-01-18")]
    [InlineData("01/18/2003", "2003-01-18")]
    [InlineData("18-01-2003", "2003-01-18")]
    public void The_same_date_in_the_format_the_site_asks_for_is_the_same_data(string proposed, string fact) =>
        Assert.True(ActionValidator.SameData(proposed, fact));

    [Theory]
    [InlineData("19/01/2003", "2003-01-18")]
    [InlineData("18/02/2003", "2003-01-18")]
    public void Another_date_is_not_the_same_data(string proposed, string fact) =>
        Assert.False(ActionValidator.SameData(proposed, fact));

    [Fact]
    public void A_date_rewritten_for_the_site_reaches_the_page()
    {
        var page = Page(new PageElement("f0e1", "text", "Qual a sua data de nascimento? * (DD/MM/YYYY)", Required: true,
            Value: "2003-01-18", Error: "Formato de data inválido. Insira as datas no formato DD/MM/YYYY."));
        var birth = Facts.Append(new CandidateFact("cfg:candidate_birth_date", "Birth date", "2003-01-18")).ToList();
        var step = new AgentStep("form", [new("fill", "f0e1", "18/01/2003", "cfg:candidate_birth_date")], "");
        Assert.Equal("18/01/2003", Assert.Single(ActionValidator.Validate(step, page, birth, false).Ready).Value);
    }

    // A Sólides pede o código do país ("55 (00) 00000-0000"). A IA corrigiu o número e, dois passos depois, o preenchimento pelo
    // fato regravou sem o código, desfazendo a correção (vaga 1090).
    [Fact]
    public void The_phone_goes_with_the_country_code_when_the_field_asks_and_a_right_value_is_not_rewritten()
    {
        var facts = new List<CandidateFact> { new("cfg:candidate_phone", "Phone", "31971339518"), new("cfg:candidate_phone_country_code", "Phone country code", "55") };
        var field = new PageElement("f0e1", "text", "Celular *", Required: true, Placeholder: "55 (00) 00000-0000");
        var step = new AgentStep("form", [new("fill", "f0e1", "", "cfg:candidate_phone")], "");

        Assert.Equal("5531971339518", Assert.Single(ActionValidator.Validate(step, Page(field), facts, false).Ready).Value);
        var wrong = field with { Value = "31 (97) 13395-18", Error = "O celular deve conter 9 dígitos" };
        Assert.Equal("5531971339518", Assert.Single(ActionValidator.Validate(step, Page(wrong), facts, false).Ready).Value);
        var right = ActionValidator.Validate(step, Page(field with { Value = "55 (31) 97133-9518" }), facts, false);
        Assert.Empty(right.Ready);
        Assert.Contains(right.Rejected, r => r.Contains("já está preenchido"));

        Assert.Equal("+5531971339518", ActionValidator.FitPhone(field with { Placeholder = "+00 00 00000-0000" }, "31 97133-9518", facts));
        Assert.Equal("31971339518", ActionValidator.FitPhone(field with { Placeholder = "(00) 00000-0000" }, "31971339518", facts));
        Assert.Equal("11274578612", ActionValidator.FitPhone(field, "11274578612", facts)); // não é o telefone: passa como está
    }

    [Theory]
    [InlineData("112.745.786-12", "11274578612", true)]
    [InlineData("+55 (31) 97133-9518", "31971339518", true)]
    [InlineData("18/01/2003", "2003-01-18", true)]
    [InlineData("31 (97) 13395-18", "5531971339518", false)]
    [InlineData("Ana", "Ana Souza", false)]
    [InlineData("9518", "31971339518", false)]
    [InlineData("", "x", false)]
    public void A_field_holds_the_value_only_when_it_is_the_same_data(string current, string intended, bool expected) =>
        Assert.Equal(expected, ActionValidator.Holds(current, intended));

    // A caixa "Campos obrigatórios faltando" da Sólides lista o endereço, que só existe na quarta etapa: a IA anunciava que ia
    // preencher campos que não estavam na página (vaga 1090).
    [Fact]
    public void The_prompt_tells_the_ai_to_act_only_on_listed_elements()
    {
        var url = "https://perfil.vagas.solides.com.br/curriculo?vacancyId=1";
        var prompt = ApplyPrompt.Build("Dev", "Acme", url, Page(), Facts, [], false, ApplyPrompt.SiteHint(url));
        Assert.Contains("You can only act on the elements listed below", prompt);
        Assert.Contains("Outras informações", prompt);
    }

    [Fact]
    public void Workday_companies_are_separate_and_the_apply_method_screen_is_not_a_login()
    {
        const string relx = "https://relx.wd3.myworkdayjobs.com/pt-BR/LexisNexisLegal/job/Cape-Town/Junior-Software-Engineer_R121310/apply?source=LinkedIn";
        Assert.Equal("relx.wd3.myworkdayjobs.com", PageDetectors.SiteKey(relx));
        Assert.Equal("solides.com.br", PageDetectors.SiteKey("https://perfil.vagas.solides.com.br/curriculo"));
        Assert.Equal("R121310", PageDetectors.Requisition(relx));
        Assert.Equal("R121310", PageDetectors.Requisition(relx.Replace("R121310/apply", "R121310-1/apply/applyManually")));
        Assert.Equal("R122009", PageDetectors.Requisition(relx.Replace("R121310", "R122009")));
        Assert.Equal("", PageDetectors.Requisition("https://jobs.acme.test/jobs/R_123456"));

        var chooser = new PageSnapshot(relx, "Comece sua candidatura", "", [
            new("a", "link", "Preencher automaticamente com base no currículo"), new("m", "link", "Candidatar-se manualmente")], []);
        Assert.Equal("m", PageDetectors.GuestOption(chooser)!.Id);

        Assert.True(ActionValidator.SocialLink(new PageElement("l", "link", "LinkedIn")));
        Assert.False(ActionValidator.SocialLink(new PageElement("b", "button", "Aplicar com LinkedIn")));
    }

    [Fact]
    public void Scam_signals_block_and_ordinary_text_does_not()
    {
        const string list = "Loja Exemplo\ngolpe.example";
        Assert.Equal("Loja Exemplo", ScamGuard.Listed(list, "loja exemplo", "https://www.linkedin.com/jobs/view/1"));
        Assert.Equal("golpe.example", ScamGuard.Listed(list, "Outra", "https://x.golpe.example/apply"));
        Assert.Equal("", ScamGuard.Listed(list, "Loja Boa", "https://notgolpe.example/"));
        foreach (var scam in new[] { "Há uma taxa de inscrição de R$ 50", "Pague R$ 30 para se candidatar", "You will need to purchase your own equipment from our vendor",
            "There is a small application fee", "Envie seus dados bancários para começar" })
            Assert.NotEqual("", ScamGuard.Request(scam));
        foreach (var fine in new[] { "Nunca cobramos taxa de inscrição", "We will never ask you to pay a fee", "Auxílio para você comprar equipamento",
            "Informe CPF e RG", "It is strictly against our policy for candidates to pay any fee", "Experiência com conciliação de dados bancários", "Atuar no pagamento de fornecedores" })
            Assert.Equal("", ScamGuard.Request(fine));
        static PageSnapshot Form(string label) => new("https://x.test", "", "", [new("a", "text", label)], []);
        Assert.NotEqual("", ScamGuard.Request(Form("Agência e conta")));
        Assert.Equal("", ScamGuard.Request(Form("CPF")));
        Assert.Equal("", ScamGuard.Request(Form("Experiência com cartão de crédito")));
    }

    // Vaga 3024: a IA chamou de confirmação a tela "Sending…" e a janela fechou no meio do envio.
    [Fact]
    public void A_page_still_sending_is_not_done()
    {
        static PageSnapshot At(string text, params PageElement[] elements) => new("https://x.test/apply", "Apply", text, elements, []);
        Assert.True(PageDetectors.Sending(At("Sending your application to Loja Exemplo. Please keep this page open.")));
        Assert.True(PageDetectors.Sending(At("", new PageElement("b", "button", "Sending...", Disabled: true))));
        Assert.True(PageDetectors.Sending(At("Enviando sua candidatura, não feche esta janela.")));
        Assert.False(PageDetectors.Sending(At("Application sent. Thank you!", new PageElement("b", "button", "Send another message"))));
        Assert.False(PageDetectors.Sending(At("Thank you for submitting your application. We will be in touch...")));
        Assert.False(PageDetectors.Sending(At("By submitting your application, you agree to our terms...")));
        Assert.False(PageDetectors.Sending(At("Enviando sua candidatura, você concorda com os termos.")));
        Assert.False(PageDetectors.Sending(At("Please keep this page open.", new PageElement("e", "text", "Email", Error: "Required"))));
    }

    // "Enviar sua candidatura" é o botão do Indeed e não era reconhecido como envio: virava um clique comum e a candidatura
    // nunca contava como enviada.
    [Theory]
    [InlineData("Enviar sua candidatura")]
    [InlineData("Enviar candidatura")]
    [InlineData("Enviar a candidatura")]
    [InlineData("Enviar minha candidatura")]
    [InlineData("Finalizar candidatura")]
    [InlineData("Submit your application")]
    [InlineData("Enviar")]
    public void The_send_button_of_the_sites_is_recognized(string label) => Assert.True(ActionValidator.LooksLikeSubmit(label));

    [Theory]
    [InlineData("Candidatar-se")]
    [InlineData("Enviar mensagem")]
    [InlineData("Continuar")]
    [InlineData("Salvar e continuar")]
    public void Other_buttons_are_not_a_send(string label) => Assert.False(ActionValidator.LooksLikeSubmit(label));

    // A janela do Gupy ("Apresente-se!" com "Finalizar candidatura") cobre a página: o clique em "Salvar e continuar"
    // morria na sobreposição, o passo se repetia igual e a candidatura travava (vaga 1075).
    [Fact]
    public void A_click_on_something_the_open_window_covers_is_not_even_tried()
    {
        var page = Page(
            new PageElement("f0e1", "button", "Salvar e continuar", Covered: true),
            new PageElement("f0e2", "button", "Finalizar candidatura"));
        var result = ActionValidator.Validate(new AgentStep("form", [new("click", "f0e1")], ""), page, Facts, false);
        Assert.Empty(result.Ready);
        Assert.Null(result.Submit);
        Assert.Contains(result.Rejected, r => r.Contains("f0e1") && r.Contains("coberto"));

        var inside = ActionValidator.Validate(new AgentStep("form", [new("click", "f0e2")], ""), page, Facts, false);
        Assert.Equal("submit", inside.Submit?.Op); // o botão da janela é o que envia
    }

    // A resposta "Não" caía numa caixa "Sim" já desmarcada: desmarcar de novo não muda a página, o passo se repetia
    // até travar (vaga 1116). A repetição não pode nem chegar ao navegador.
    [Fact]
    public void An_answer_that_is_already_on_the_page_is_not_repeated()
    {
        var pair = new PageElement("f0e1", "radio", "Você possui curso técnico na área de TI? *", Required: true, Options: ["Sim", "Não"]);
        Assert.Equal("Não", ApplyAnswers.ToAction(pair, "Não")?.Value);
        Assert.False(ActionValidator.Redundant(new ApplyAction("choose", "f0e1", "Não"), pair));
        Assert.True(ActionValidator.Redundant(new ApplyAction("choose", "f0e1", "Não"), pair with { Value = "Não" }));

        var uncheckedBox = new PageElement("f0e2", "checkbox", "Sim");
        Assert.True(ActionValidator.Redundant(new ApplyAction("uncheck", "f0e2"), uncheckedBox));
        Assert.False(ActionValidator.Redundant(new ApplyAction("check", "f0e2"), uncheckedBox));
        Assert.True(ActionValidator.Redundant(new ApplyAction("check", "f0e2"), uncheckedBox with { Checked = true }));
        Assert.True(ActionValidator.Redundant(new ApplyAction("fill", "f0e3", "Ana"), new PageElement("f0e3", "text", "First name", Value: "Ana")));

        // Escolher de novo a opção já escolhida desfaria a escolha no clique: não pode chegar à página.
        var answered = Page(pair with { Value = "Não" });
        var again = ActionValidator.Validate(new AgentStep("form", [new("choose", "f0e1", "Não", "cfg:candidate_country")], ""), answered, Facts, false);
        Assert.Empty(again.Ready);
        Assert.Contains(again.Rejected, r => r.Contains("já está escolhido"));
    }
}

public class PageDetectorsTests
{
    private static PageSnapshot Page(string url = "https://a.test/", string title = "", string text = "", IReadOnlyList<string>? frames = null, bool password = false, params PageElement[] elements) =>
        new(url, title, text, elements, frames ?? [], password);

    [Fact]
    public void Visible_recaptcha_is_a_captcha_but_the_invisible_badge_is_not()
    {
        Assert.NotEmpty(PageDetectors.Captcha(Page(frames: ["https://www.google.com/recaptcha/api2/anchor?ar=1&k=x&size=normal"])));
        Assert.Empty(PageDetectors.Captcha(Page(frames: ["https://www.google.com/recaptcha/api2/anchor?ar=1&k=x&size=invisible"])));
        Assert.NotEmpty(PageDetectors.Captcha(Page(frames: ["https://challenges.cloudflare.com/cdn-cgi/challenge-platform/turnstile"])));
        Assert.NotEmpty(PageDetectors.Captcha(Page(title: "Just a moment...")));
        Assert.NotEmpty(PageDetectors.Captcha(Page(url: "https://www.linkedin.com/checkpoint/challenge/abc")));
        Assert.Empty(PageDetectors.Captcha(Page(text: "Senior engineer. We value robots.")));
    }

    [Fact]
    public void A_challenge_modal_over_a_started_form_blocks_the_page_but_the_embedded_widget_does_not()
    {
        var turnstile = new[] { "https://challenges.cloudflare.com/cdn-cgi/challenge-platform/h/b/turnstile/if/ov2/av0/rcv/x/light/normal/auto/" };
        var city = new PageElement("f0e277", "combobox", "Cidade *", Required: true);
        var name = new PageElement("f0e1", "text", "Nome completo *", Required: true, Value: "Ana");

        // Caso real (InHire, vaga 1972): "Confirme que você é humano" numa janela por cima do formulário; "Cidade" coberto.
        var modal = Page(text: "Candidatar-se para a vaga Confirme que você é humano Marque a caixa abaixo para continuar.", frames: turnstile,
            elements: [name, city with { Covered = true }]);
        Assert.True(PageDetectors.CaptchaBlocksPage(modal));

        // A mesma caixinha embutida no formulário, nada coberto: só importa na hora de enviar.
        Assert.False(PageDetectors.CaptchaBlocksPage(Page(frames: turnstile, elements: [name, city])));
        // Banner de cookies cobrindo um campo, com a caixinha embutida: também não bloqueia.
        Assert.False(PageDetectors.CaptchaBlocksPage(Page(text: "Aceitar cookies", frames: turnstile, elements: [name, city with { Covered = true }])));
        // Campo coberto sem desafio nenhum: não é captcha.
        Assert.False(PageDetectors.CaptchaBlocksPage(Page(text: "Aceitar cookies", elements: [name, city with { Covered = true }])));
        // Janela aberta sem o texto, mas com o quadro do desafio e campos cobertos: bloqueia.
        Assert.True(PageDetectors.CaptchaBlocksPage(new PageSnapshot("https://a.test/", "", "", [name with { Covered = true }], turnstile, Overlay: "Verificação")));
    }

    [Fact]
    public void An_open_invisible_hcaptcha_challenge_counts_but_its_silent_widget_does_not()
    {
        // Caso real (iCIMS/Danone, vaga 2239): o hCaptcha invisível marca size=invisible também no quadro do quebra-cabeça.
        const string Hcaptcha = "https://newassets.hcaptcha.com/captcha/v1/abc/static/hcaptcha.html";
        var challenge = new[] { Hcaptcha + "#frame=challenge&id=1&sitekey=k&size=invisible&theme=light" };
        var consent = new PageElement("f0e1", "select", "Consentimento", Required: true, Covered: true);

        Assert.NotEmpty(PageDetectors.Captcha(Page(frames: challenge)));
        Assert.True(PageDetectors.CaptchaBlocksPage(Page(frames: challenge, elements: [consent])));
        Assert.Empty(PageDetectors.Captcha(Page(frames: [Hcaptcha + "#frame=checkbox-invisible&id=1&sitekey=k&size=invisible"])));
    }

    [Fact]
    public void A_solved_captcha_no_longer_counts_even_with_the_widget_on_the_page()
    {
        var frames = new[] { "https://www.google.com/recaptcha/api2/anchor?ar=1&k=x&size=normal" };
        Assert.NotEmpty(PageDetectors.Captcha(Page(frames: frames)));
        Assert.Empty(PageDetectors.Captcha(new PageSnapshot("https://a.test/", "", "", [], frames, ChallengeSolved: true)));
    }

    [Fact]
    public void A_login_page_that_offers_another_way_in_is_not_a_wall()
    {
        var login = Page(url: "https://www.jobbol.com.br/login", password: true, elements: new PageElement("f0e1", "button", "Entrar"));
        Assert.True(PageDetectors.LoginWall(login));
        var withGuest = Page(url: "https://www.jobbol.com.br/login", password: true, elements: [new PageElement("f0e1", "button", "Entrar"), new PageElement("f0e2", "button", "Enviar meu currículo")]);
        Assert.False(PageDetectors.LoginWall(withGuest));
        Assert.Equal("f0e2", PageDetectors.GuestOption(withGuest)?.Id);
        var withUpload = Page(url: "https://jobs.x.com/login", password: true, elements: [new PageElement("f0e1", "button", "Sign in"), new PageElement("f0e3", "file", "Resume")]);
        Assert.False(PageDetectors.LoginWall(withUpload));
        Assert.Equal("f0e1", PageDetectors.GuestOption(Page(elements: [new PageElement("f0e1", "link", "Continue without an account"), new PageElement("f0e2", "button", "x")]))?.Id);
    }

    [Fact]
    public void Login_wall_needs_a_password_field_and_a_login_signal()
    {
        Assert.True(PageDetectors.LoginWall(Page(url: "https://acme.myworkdayjobs.com/en-US/login", password: true)));
        Assert.True(PageDetectors.LoginWall(Page(text: "Faça login para continuar", password: true)));
        Assert.False(PageDetectors.LoginWall(Page(text: "Faça login para continuar", password: false)));
        Assert.True(PageDetectors.LoginWall(Page(url: "https://www.linkedin.com/authwall?trk=x")));
    }

    [Fact]
    public void Login_wall_without_password_when_the_email_already_has_an_account()
    {
        var file = new PageElement("f0e1", "file", "Currículo");
        Assert.True(PageDetectors.LoginWall(Page(text: "Você já tem conta e currículo aqui. Entre na sua conta para se candidatar.", elements: [file])));
        Assert.True(PageDetectors.LoginWall(Page(elements: [new PageElement("f0e2", "text", "E-mail", Error: "ESTE E-MAIL JÁ TEM CONTA NO JOBBOL. ENTRE PARA ENVIAR A CANDIDATURA."), file])));
        Assert.False(PageDetectors.LoginWall(Page(text: "Já tem conta? Entrar. Envie seu currículo.", elements: [file])));
        Assert.False(PageDetectors.LoginWall(Page(text: "Já tem uma conta? Entre para se candidatar", elements: [file])));
        Assert.False(PageDetectors.LoginWall(Page(text: "Você já tem conta na Acme? Entre para se candidatar", elements: [file])));
    }

    [Fact]
    public void Confirmation_requires_the_success_message_and_no_empty_required_field()
    {
        Assert.True(PageDetectors.Confirmation(Page(text: "Thank you for applying! We will be in touch.")));
        Assert.True(PageDetectors.Confirmation(Page(text: "Sua candidatura foi enviada com sucesso")));
        Assert.True(PageDetectors.Confirmation(Page(text: "Your application was sent to Acme")));
        Assert.False(PageDetectors.Confirmation(Page(text: "Thank you for applying", elements: new PageElement("f0e1", "text", "Email", Required: true))));
        Assert.False(PageDetectors.Confirmation(Page(text: "Apply now")));
    }

    // A revisão do Indeed ("Verificar sua candidatura") traz esta frase de privacidade: "empresas para as quais você se candidatou".
    // Ela sozinha fazia a candidatura ser dada como enviada sem nunca ter clicado em enviar (vaga 1170).
    [Fact]
    public void The_privacy_sentence_of_the_review_page_is_not_a_confirmation()
    {
        var review = "Verifique os seus dados antes de enviar. No momento, a opção de receber ligações das empresas para as quais você se candidatou está ativada.";
        Assert.False(PageDetectors.Confirmation(Page(text: review)));
        Assert.False(PageDetectors.Confirmation(Page(text: review, elements: new PageElement("f0e1", "button", "Enviar sua candidatura"))));
    }

    // Enquanto o botão que envia está na tela, a página pede para conferir e enviar: não é confirmação, é a revisão.
    [Fact]
    public void A_confirmation_message_with_the_send_button_still_on_the_page_is_a_review()
    {
        var page = Page(text: "Thank you for applying! Your application has been received.", elements: new PageElement("f0e1", "button", "Submit application"));
        Assert.False(PageDetectors.Confirmation(page));
        Assert.Equal("f0e1", PageDetectors.SubmitButton(page)?.Id);
        Assert.Null(PageDetectors.SubmitButton(Page(text: "Thank you for applying!")));
    }

    // O token de sessão do LinkedIn não pode ir para o navegador da automação: usado por dois navegadores ao mesmo tempo, o
    // LinkedIn o invalida e derruba o login no navegador do usuário. No Indeed a sessão copiada funciona e continua indo.
    [Fact]
    public void The_session_token_of_the_site_never_goes_to_the_automation_browser()
    {
        Assert.False(PageDetectors.Copyable("linkedin.com", "li_at"));
        Assert.False(PageDetectors.Copyable("linkedin.com", "li_rm"));
        Assert.True(PageDetectors.Copyable("linkedin.com", "bcookie"));
        Assert.True(PageDetectors.Copyable("indeed.com", "SHOE"));
        Assert.True(PageDetectors.Copyable("jobs.acme.test", "sid"));
    }

    [Theory]
    [InlineData("https://jobs.acme.com.br/vaga/1", "acme.com.br")]
    [InlineData("https://acme.wd5.myworkdayjobs.com/x", "myworkdayjobs.com")]
    [InlineData("https://www.linkedin.com/jobs/view/1", "linkedin.com")]
    [InlineData("https://br.indeed.com/viewjob?jk=1", "indeed.com")]
    [InlineData("https://boards.greenhouse.io/acme/jobs/1", "greenhouse.io")]
    public void Registrable_domain(string url, string expected) => Assert.Equal(expected, PageDetectors.RegistrableDomain(url));
}

/// <summary>Uma página falsa com estados (vaga → formulário → confirmação) e a IA roteirizada: o laço inteiro sem navegador.</summary>
internal sealed class FakeSession : IApplySession
{
    public string Page = "posting";
    /// <summary>Página inventada pelo teste, no lugar do roteiro.</summary>
    public Func<FakeSession, PageSnapshot>? Custom;
    public readonly Dictionary<string, string> Values = [];
    public readonly HashSet<string> Checked = [];
    public readonly List<string> Log = [];
    public bool CaptchaOnce;
    public bool FormCaptcha;
    public bool RedirectToListing;
    public bool LoginFirst;
    public bool LoggedIn;
    public string LoginUrl = "https://jobs.acme.test/login";
    public string CurrentUrl => Page switch { "posting" => "https://jobs.acme.test/1", "login" => LoginUrl, "done" => "https://jobs.acme.test/thanks", "review" => "https://jobs.acme.test/1/review", _ => "https://jobs.acme.test/1/apply" };

    public Task GotoAsync(string url, CancellationToken ct)
    {
        Log.Add($"goto {url}");
        if (LoginFirst && !LoggedIn) Page = "login";
        else if (Page == "login") Page = "posting";
        return Task.CompletedTask;
    }

    public Task SettleAsync(TimeSpan max, CancellationToken ct) => Task.CompletedTask;

    private string V(string id) => Values.GetValueOrDefault(id, "");

    public Task<PageSnapshot> SnapshotAsync(CancellationToken ct)
    {
        if (Custom is not null) return Task.FromResult(Custom(this));
        if (CaptchaOnce && ChallengeRoundsLeft <= 0 && ChallengeActions.Count > 0) CaptchaOnce = false; // resolvido pelo solucionador
        if (CaptchaOnce)
        {
            if (ChallengeRoundsLeft <= 0) CaptchaOnce = false;
            return Task.FromResult(new PageSnapshot(CurrentUrl, "Just a moment...", "", [], ["https://challenges.cloudflare.com/turnstile/x"]));
        }
        var formFrames = FormCaptcha && ChallengeRoundsLeft > 0 ? new[] { "https://www.google.com/recaptcha/api2/anchor?k=x&size=normal" } : Array.Empty<string>();
        return Task.FromResult(Page switch
        {
            "login" => new PageSnapshot(CurrentUrl, "Sign in", "Sign in to continue", [new("f0e1", "text", "Email"), new("f0e2", "button", "Sign in")], [], HasPasswordField: true),
            "posting" => new PageSnapshot(CurrentUrl, "Engineer", "Senior engineer at Acme", [new("f0e1", "link", "Apply for this job"), new("f0e9", "text", "Newsletter e-mail")], []),
            "listing" => new PageSnapshot("https://jobs.acme.test/vagas", "Vagas", "Vagas abertas: Engineer, Designer", [new("f0e1", "link", "Engineer")], []),
            // A revisão do site, noutro endereço, com a frase de privacidade que parece confirmação e o botão que envia.
            "review" => new PageSnapshot(CurrentUrl, "Verificar sua candidatura",
                "Verifique os seus dados antes de enviar. No momento, as empresas para as quais você se candidatou podem entrar em contato.",
                [new("f0e7", "button", "Enviar sua candidatura")], []),
            "form" => new PageSnapshot(CurrentUrl, "Apply", "Application form", [
                new("f0e2", "text", "First name *", Required: true, Value: V("f0e2")),
                new("f0e3", "text", "Email *", Required: true, Value: V("f0e3")),
                new("f0e4", "radio", "Do you have a driver's license? *", Required: true, Value: V("f0e4"), Options: ["Yes", "No"]),
                new("f0e5", "text", "Earliest start date *", Required: true, Value: V("f0e5")),
                new("f0e6", "file", "Resume", Value: V("f0e6")),
                new("f0e7", "button", "Submit application"),
            ], formFrames, ChallengeSolved: FormCaptcha && ChallengeRoundsLeft <= 0),
            _ => new PageSnapshot(CurrentUrl, "Thanks", "Thank you for applying! Your application has been received.", [], []),
        });
    }

    public Task<int> PrefillAsync(JsonObject message, CancellationToken ct)
    {
        Log.Add($"prefill {Page}");
        if (Page != "form" || V("f0e2").Length > 0) return Task.FromResult(0);
        Values["f0e2"] = message["profile"]!["firstName"]!.GetValue<string>(); // o motor da extensão reconhece o nome
        return Task.FromResult(1);
    }

    /// <summary>Campos em que a escrita "dá certo" mas nada fica na página (o site recusou em silêncio).</summary>
    public HashSet<string> Ignores = [];
    public string Html = "";
    public Task<string> PageHtmlAsync(CancellationToken ct) => Task.FromResult(Html);
    /// <summary>Ação que o teste faz a página recusar.</summary>
    public Func<ApplyAction, ActionOutcome?>? Refuse;

    public Task<ActionOutcome> ExecuteAsync(ApplyAction action, ApplyFiles files, CancellationToken ct)
    {
        Log.Add($"{action.Op} {action.Id} {action.Value}");
        if (Ignores.Contains(action.Id)) return Task.FromResult(new ActionOutcome(true));
        if (Refuse?.Invoke(action) is { } refused) return Task.FromResult(refused);
        switch (action.Op)
        {
            case "click" when action.Id == "f0e1" && Page == "posting": Page = "form"; break;
            case "fill" or "choose": Values[action.Id] = action.Value; break;
            case "upload": Values[action.Id] = Path.GetFileName(files.ResumePath ?? "cv.pdf"); break;
            case "check": Checked.Add(action.Id); break;
            case "submit" when Page is "form" or "review": Page = new[] { "f0e2", "f0e3", "f0e4", "f0e5" }.All(id => V(id).Length > 0) || Page == "review" ? (RedirectToListing ? "listing" : "done") : "form"; break;
        }
        return Task.FromResult(new ActionOutcome(true));
    }

    public Task<byte[]> ScreenshotAsync(CancellationToken ct) => Task.FromResult(new byte[] { 1, 2, 3 });
    public bool CanShowWindow;
    public readonly List<bool> Windows = [];
    public Task<bool> ShowWindowAsync(bool visible, CancellationToken ct)
    {
        if (CanShowWindow) Windows.Add(visible);
        return Task.FromResult(CanShowWindow);
    }
    public readonly List<RescueAction> RescueActions = [];
    public Task<ActionOutcome> RescueActAsync(RescueAction action, CancellationToken ct)
    {
        RescueActions.Add(action);
        return Task.FromResult(new ActionOutcome(true));
    }
    public Task AddCookiesAsync(IReadOnlyList<BrowserCookie> cookies, CancellationToken ct)
    {
        Kept = cookies.Select(c => c.Name).Where(name => !SiteDrops.Contains(name)).ToList();
        LoggedIn = SiteDrops.Count == 0;
        Log.Add($"cookies {cookies.Count}");
        return Task.CompletedTask;
    }
    public List<string> Kept = [];
    public HashSet<string> SiteDrops = [];
    public Task<IReadOnlyList<string>> CookieNamesAsync(string domain, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(Kept);
    public Task WaitForCloseAsync(TimeSpan max, CancellationToken ct) => Task.CompletedTask;
    public int ChallengeRoundsLeft;
    public readonly List<ChallengeAction> ChallengeActions = [];
    public Task<ChallengeView?> CaptureChallengeAsync(CancellationToken ct) =>
        Task.FromResult(ChallengeRoundsLeft > 0 ? new ChallengeView("challenges.cloudflare.com", "Verify you are human", [1], [new ChallengeMark("1", "checkbox", "Verify")]) : null);
    public Task<ActionOutcome> ChallengeActAsync(ChallengeAction action, CancellationToken ct)
    {
        ChallengeActions.Add(action);
        ChallengeRoundsLeft--;
        return Task.FromResult(new ActionOutcome(true));
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public class ApplyAgentTests
{
    private static readonly List<CandidateFact> Facts = [new("cfg:first_name", "First name", "Ana"), new("cfg:candidate_email", "Email", "ana@example.com")];
    private static readonly JsonObject Prefill = new() { ["profile"] = new JsonObject { ["firstName"] = "Ana" } };

    /// <summary>A IA de mentira: na vaga clica em Apply; no formulário preenche, pede respostas, anexa e envia.</summary>
    private static Task<(JsonObject, string)> Script(string prompt, JsonObject schema, CancellationToken ct)
    {
        JsonObject Action(string op, string id, string fact = "", string option = "", string value = "") => new() { ["op"] = op, ["id"] = id, ["fact"] = fact, ["option"] = option, ["value"] = value };
        JsonObject reply;
        if (prompt.Contains("| Apply for this job |")) reply = new JsonObject { ["page_kind"] = "posting", ["notes"] = "open form", ["actions"] = new JsonArray(Action("click", "f0e1")) };
        else if (prompt.Contains("| Submit application |"))
            reply = new JsonObject
            {
                ["page_kind"] = "form", ["notes"] = "fill",
                ["actions"] = new JsonArray(Action("fill", "f0e3", "cfg:candidate_email"), Action("answer", "f0e4"), Action("answer", "f0e5"), Action("upload", "f0e6", value: "resume"), Action("submit", "f0e7")),
            };
        else reply = new JsonObject { ["page_kind"] = "other", ["notes"] = "", ["actions"] = new JsonArray() };
        return Task.FromResult((reply, "gemini/test"));
    }

    // O Assistente sabe da habilitação (está no perfil), mas não da data de início.
    private static Task<(string, string)> Assistant(string question, CancellationToken ct) =>
        Task.FromResult(question.Contains("license") ? ("Yes", "gemini/test") : ("MISSING: earliest start date", "gemini/test"));

    private static ApplyAgent Agent(FakeSession session, IReadOnlyList<(long, string, string)> answers, ApplyAgentOptions? options = null, long runId = 1) =>
        new ApplyAgent(session, Script, new ApplyAnswers(Assistant, answers), Facts, Prefill, new ApplyFiles("C:/x/CV_Ana_PT.pdf", null),
            options ?? new ApplyAgentOptions { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero },
            _ => { }, (_, _) => { }).ForRun(runId);

    private static readonly ApplyJob Job = new(1, 1, "Engineer", "Acme", "https://jobs.acme.test/1", "Build things.");

    [Fact]
    public async Task Unknown_question_pauses_and_the_saved_answer_completes_the_next_run()
    {
        var session = new FakeSession();
        var first = await Agent(session, []).RunAsync(Job, default);
        Assert.Equal(ApplyStates.Question, first.State);
        var question = Assert.Single(first.Questions);
        Assert.Equal("Earliest start date *", question.Question);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("submit"));

        var again = new FakeSession();
        var second = await Agent(again, [(7, "Earliest start date *", "Imediato")]).RunAsync(Job, default);
        Assert.Equal(ApplyStates.Submitted, second.State);
        Assert.Equal("Ana", again.Values["f0e2"]);            // motor da extensão
        Assert.Equal("ana@example.com", again.Values["f0e3"]); // fato citado
        Assert.Equal("Yes", again.Values["f0e4"]);             // Assistente
        Assert.Equal("Imediato", again.Values["f0e5"]);        // resposta salva do usuário
        Assert.Equal("CV_Ana_PT.pdf", again.Values["f0e6"]);
        Assert.True(second.SubmitClicked);
        Assert.Contains(second.Filled, f => f.Source == "user" && f.Answer == "Imediato");
    }

    [Fact]
    public async Task A_question_waits_with_the_page_open_and_continues_from_the_same_step()
    {
        var session = new FakeSession();
        IReadOnlyList<OpenQuestion>? asked = null;
        var agent = new ApplyAgent(session, Script, new ApplyAnswers(Assistant, []), Facts, Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero, QuestionWait = TimeSpan.FromSeconds(10) },
            _ => { }, (_, _) => { }, null, null, questions => asked = questions).ForRun(903);
        var run = agent.RunAsync(Job, default);
        for (var i = 0; i < 300 && !ApplyRuntime.IsWaitingAnswers(903); i++) await Task.Delay(10);
        Assert.Equal("Earliest start date *", Assert.Single(asked!).Question);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("submit", StringComparison.Ordinal));
        // O que já tinha resposta foi para a página antes da espera.
        Assert.Equal("ana@example.com", session.Values["f0e3"]);
        Assert.Equal("Yes", session.Values["f0e4"]);
        Assert.True(ApplyRuntime.DeliverAnswers(903, new Dictionary<string, string> { ["Earliest start date *"] = "Imediato" }));
        var outcome = await run;
        Assert.Equal(ApplyStates.Submitted, outcome.State);
        Assert.Equal("Imediato", session.Values["f0e5"]);
        Assert.Single(session.Log, l => l.StartsWith("goto", StringComparison.Ordinal)); // não reabriu a vaga: seguiu na mesma página
    }

    [Fact]
    public async Task An_unanswered_question_parks_the_run_after_the_wait()
    {
        var agent = new ApplyAgent(new FakeSession(), Script, new ApplyAnswers(Assistant, []), Facts, Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero, QuestionWait = TimeSpan.FromMilliseconds(50) },
            _ => { }, (_, _) => { }, null, null, _ => { }).ForRun(904);
        Assert.Equal(ApplyStates.Question, (await agent.RunAsync(Job, default)).State);
        Assert.False(ApplyRuntime.IsWaitingAnswers(904));
    }

    // Vaga 1255 (Vortigo): "2 anos" num campo que só aceita número, com o "Valor inválido" do LinkedIn.
    private const string Years = "Há quantos anos você já usa JavaScript no trabalho?";

    private static FakeSession YearsForm(Func<string, string> errorFor) => new()
    {
        Custom = session =>
        {
            var value = session.Values.GetValueOrDefault("f0e2", "");
            return new PageSnapshot("https://jobs.acme.test/1/apply", "Apply", "", [
                new("f0e2", "text", Years, Required: true, Value: value, Error: value.Length > 0 ? errorFor(value) : ""),
                new("f0e7", "button", "Avaliar"),
            ], []);
        },
    };

    private static Task<(JsonObject, string)> FillAndReview(string prompt, JsonObject schema, CancellationToken ct) => Task.FromResult((new JsonObject
    {
        ["page_kind"] = "form", ["notes"] = "years",
        ["actions"] = new JsonArray(
            new JsonObject { ["op"] = "answer", ["id"] = "f0e2", ["fact"] = "", ["option"] = "", ["value"] = "" },
            new JsonObject { ["op"] = "click", ["id"] = "f0e7", ["fact"] = "", ["option"] = "", ["value"] = "" }),
    }, "gemini/test"));

    private static ApplyAgent YearsAgent(FakeSession session, Func<string, string> assistant, List<string> log) =>
        new ApplyAgent(session, FillAndReview, new ApplyAnswers((question, _) => Task.FromResult((assistant(question), "gemini/test")), []), Facts, Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, log.Add, (_, _) => { }).ForRun(1);

    [Fact]
    public async Task A_years_field_gets_only_the_number()
    {
        var session = YearsForm(_ => "");
        await YearsAgent(session, _ => "cerca de 2 anos", []).RunAsync(Job, default);
        Assert.Equal("2", session.Values["f0e2"]);
    }

    [Theory]
    [InlineData("6 meses", "1")]
    [InlineData("Aproximadamente 1 ano e 8 meses, desde novembro de 2024.", "2")]
    [InlineData("2 anos e 1 mês", "3")]
    [InlineData("1,5", "2")]
    [InlineData("less than 1 year", "1")]
    [InlineData("2 anos", "2")]
    [InlineData("0", "0")]
    public void Experience_time_rounds_up_to_whole_years(string answer, string expected) =>
        Assert.Equal(expected, ApplyAnswers.ToAction(new PageElement("f0e2", "text", Years), answer)!.Value);

    [Fact]
    public async Task A_rejected_value_is_told_to_the_assistant_and_replaced()
    {
        var session = YearsForm(value => value == "2" ? "" : "Valor inválido");
        var questions = new List<string>();
        await YearsAgent(session, question =>
        {
            questions.Add(question);
            return question.Contains("rejected the value \"dois\"") ? "2" : "dois";
        }, []).RunAsync(Job, default);
        Assert.Equal("2", session.Values["f0e2"]);
        Assert.Contains("Valor inválido", questions[1]);
    }

    [Fact]
    public async Task A_value_the_site_keeps_rejecting_goes_to_the_user()
    {
        var log = new List<string>();
        var session = YearsForm(_ => "Valor inválido");
        var outcome = await YearsAgent(session, _ => "dois", log).RunAsync(Job, default);
        Assert.Equal(ApplyStates.Question, outcome.State);
        Assert.Equal(Years, Assert.Single(outcome.Questions).Question);
        Assert.Contains(log, line => line.StartsWith("O site recusou", StringComparison.Ordinal));
    }

    // Salário e anos já vêm preenchidos pelo site (o LinkedIn repete respostas antigas) e a IA só quer avançar.
    private static FakeSession PrefilledForm()
    {
        var session = new FakeSession
        {
            Custom = s => new PageSnapshot("https://jobs.acme.test/1/apply", "Apply", "", [
                new("f0e2", "text", "Há quantos anos você já usa PHP no trabalho?", Required: true, Value: s.Values["f0e2"]),
                new("f0e3", "text", "Qual sua expectativa salarial?", Required: true, Value: s.Values["f0e3"]),
                new("f0e7", "button", "Avaliar"),
            ], []),
        };
        session.Values["f0e2"] = "3";
        session.Values["f0e3"] = "3000";
        return session;
    }

    private static Task<(JsonObject, string)> OnlyNext(string prompt, JsonObject schema, CancellationToken ct) => Task.FromResult((new JsonObject
    {
        ["page_kind"] = "form", ["notes"] = "next",
        ["actions"] = new JsonArray(new JsonObject { ["op"] = "click", ["id"] = "f0e7", ["fact"] = "", ["option"] = "", ["value"] = "" }),
    }, "gemini/test"));

    // Vaga 2760 (Indeed): a lista não foi lida na abertura, "Júnior" não existia nela e a pergunta voltava sem opções.
    [Fact]
    public async Task A_refused_list_choice_puts_the_options_on_the_question_and_saves_the_page()
    {
        var session = new FakeSession
        {
            Custom = _ => new PageSnapshot("https://jobs.acme.test/1/apply", "Apply", "", [
                new("f0e2", "combobox", "Nível de experiência * obrigatório", Required: true),
                new("f0e7", "button", "Avaliar"),
            ], []),
            Refuse = action => action.Op == "choose" ? new ActionOutcome(false, "opção não está na lista", ["Estágio", "Pleno"], "<html></html>") : null,
        };
        var saved = new List<string>();
        var outcome = await new ApplyAgent(session, OnlyNext, new ApplyAnswers((_, _) => Task.FromResult(("Júnior", "gemini/test")), []), Facts, Prefill,
            new ApplyFiles(null, null), new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, _ => { }, (_, _) => { }, saveDiagnostic: (name, _) => saved.Add(name))
            .ForRun(1).RunAsync(Job, default);

        Assert.Equal(ApplyStates.Question, outcome.State);
        Assert.Equal(["Estágio", "Pleno"], Assert.Single(outcome.Questions).Options);
        Assert.StartsWith("pagina-lista-sem-opcao-", Assert.Single(saved));
    }

    [Fact]
    public async Task A_user_answer_outside_the_list_read_later_is_asked_again_with_the_options()
    {
        var answers = new ApplyAnswers((_, _) => Task.FromResult(("MISSING: nivel", "gemini/test")), []);
        answers.AddUserAnswers(new Dictionary<string, string> { ["Nível de experiência * obrigatório"] = "Júnior" });
        var (answered, open) = await answers.ResolveAsync(
            [new PageElement("f0e2", "combobox", "Nível de experiência * obrigatório", Required: true, Options: ["Estágio", "Pleno"])], "Vaga", default);

        Assert.Empty(answered);
        Assert.Equal(["Estágio", "Pleno"], Assert.Single(open).Options);
    }

    // Vaga 2188 (Indeed): "Qual o último segmento trabalhado?" ficou em "Selecione uma opção" e a IA só repetia um campo já preenchido,
    // até a candidatura travar. Obrigatório e vazio, o campo vai para a resposta mesmo que a IA não o cite.
    [Fact]
    public async Task A_required_select_the_ai_never_touches_still_gets_answered_or_asked()
    {
        var session = new FakeSession
        {
            Custom = _ => new PageSnapshot("https://jobs.acme.test/1/apply", "Apply", "", [
                new("f0e2", "select", "Qual o último segmento trabalhado? *", Required: true, Options: ["Financeiro", "Saúde"]),
                new("f0e7", "button", "Continuar"),
            ], []),
        };
        var agent = new ApplyAgent(session, OnlyNext, new ApplyAnswers((_, _) => Task.FromResult(("MISSING: segmento", "gemini/test")), []), Facts, Prefill,
            new ApplyFiles(null, null), new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, _ => { }, (_, _) => { }).ForRun(1);
        var outcome = await agent.RunAsync(Job, default);
        Assert.Equal(ApplyStates.Question, outcome.State);
        Assert.Equal("Qual o último segmento trabalhado? *", Assert.Single(outcome.Questions).Question);
    }

    private static readonly ApplyJob PhpJob = new(1255, 1, "Desenvolvedor PHP Pleno", "Vortigo", "https://jobs.acme.test/1", "Contratação CLT, salário em R$.");

    [Fact]
    public async Task A_salary_the_user_did_not_give_is_asked_with_level_contract_and_currency()
    {
        var session = PrefilledForm();
        var asked = new List<string>();
        var outcome = await new ApplyAgent(session, OnlyNext, new ApplyAnswers((question, _) => { asked.Add(question); return Task.FromResult(("0", "gemini/test")); }, []),
            Facts, Prefill, new ApplyFiles(null, null), new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, _ => { }, (_, _) => { }).RunAsync(PhpJob, default);

        Assert.Equal(ApplyStates.Question, outcome.State);
        var question = Assert.Single(outcome.Questions);
        Assert.Contains("senioridade: Pleno · contratação: CLT · moeda: BRL (R$)", question.Question);
        Assert.Contains("#1255", question.Question);
        Assert.Equal("0", session.Values["f0e2"]);   // o "3" que o site trouxe foi conferido
        Assert.Equal("3000", session.Values["f0e3"]); // o salário só muda com a sua resposta (e nada avançou)
        Assert.DoesNotContain(asked, q => q.Contains("salarial"));
        Assert.DoesNotContain(session.Log, l => l.StartsWith("click", StringComparison.Ordinal));

        // A resposta vale para esta vaga; na seguinte a pergunta volta.
        var answers = new[] { (1L, question.Question, "4500") };
        var again = PrefilledForm();
        await new ApplyAgent(again, OnlyNext, new ApplyAnswers((_, _) => Task.FromResult(("0", "gemini/test")), answers), Facts, Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, _ => { }, (_, _) => { }).RunAsync(PhpJob, default);
        Assert.Equal("4500", again.Values["f0e3"]);
        var other = await new ApplyAgent(PrefilledForm(), OnlyNext, new ApplyAnswers((_, _) => Task.FromResult(("0", "gemini/test")), answers), Facts, Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, _ => { }, (_, _) => { }).RunAsync(PhpJob with { JobId = 9 }, default);
        Assert.Equal(ApplyStates.Question, other.State);
    }

    [Fact]
    public void Salary_never_reaches_the_facts_or_the_autofill_engine()
    {
        var cfg = new Dictionary<string, string>
        {
            ["salary_expectation_brl"] = "3000", ["salary_expectation_usd"] = "1000",
            [ApplyProfile.SettingKey] = """{"profile":{"firstName":"Ana","salaryExpectation":"3000"}}""",
        };
        var facts = ApplyProfile.Facts(cfg, [(1, "Pretensão salarial", "3000")]);
        Assert.DoesNotContain(facts, f => f.Value is "3000" or "1000");
        Assert.Null(ApplyProfile.PrefillMessage(cfg, "https://jobs.acme.test/1")["profile"]!["salaryExpectation"]);
        Assert.False(SensitiveFields.IsSalaryQuestion("A qual tipo de contrato essa remuneração se refere?"));
    }

    [Fact]
    public async Task Submit_waits_for_approval_and_times_out_into_awaiting_approval()
    {
        var options = new ApplyAgentOptions { ConfirmBeforeSubmit = true, ApprovalWait = TimeSpan.FromMilliseconds(50), ActionPause = () => TimeSpan.Zero };
        var session = new FakeSession();
        var outcome = await Agent(session, [(7, "Earliest start date", "Imediato")], options, runId: 901).RunAsync(Job, default);
        Assert.Equal(ApplyStates.AwaitingApproval, outcome.State);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("submit"));
    }

    [Fact]
    public async Task Approval_lets_the_submit_through()
    {
        var options = new ApplyAgentOptions { ConfirmBeforeSubmit = true, ApprovalWait = TimeSpan.FromSeconds(10), ActionPause = () => TimeSpan.Zero };
        var session = new FakeSession();
        var run = Agent(session, [(7, "Earliest start date", "Imediato")], options, runId: 902).RunAsync(Job, default);
        for (var i = 0; i < 200 && !ApplyRuntime.IsWaitingApproval(902); i++) await Task.Delay(10);
        Assert.True(ApplyRuntime.Decide(902, true));
        Assert.Equal(ApplyStates.Submitted, (await run).State);
    }

    [Fact]
    public async Task Approved_runs_skip_the_confirmation()
    {
        var options = new ApplyAgentOptions { ConfirmBeforeSubmit = true, SubmitApproved = true, ActionPause = () => TimeSpan.Zero };
        Assert.Equal(ApplyStates.Submitted, (await Agent(new FakeSession(), [(7, "Earliest start date", "Imediato")], options).RunAsync(Job, default)).State);
    }

    // Depois do envio a página diz "Sending…" por <paramref name="sendingReads"/> leituras antes da confirmação.
    private static (FakeSession Session, Func<int> Reads) SlowSend(int sendingReads)
    {
        var reads = 0;
        var session = new FakeSession();
        Func<FakeSession, PageSnapshot> custom = null!;
        custom = s =>
        {
            if (s.Page == "done" && reads++ < sendingReads)
                return new PageSnapshot("https://jobs.acme.test/1/apply", "Apply", "Sending your application... Please keep this page open.", [], []);
            s.Custom = null;
            var page = s.SnapshotAsync(default).Result;
            s.Custom = custom;
            return page;
        };
        session.Custom = custom;
        return (session, () => reads);
    }

    private static ApplyAgentOptions Sent => new() { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero, SendingPoll = TimeSpan.Zero };

    [Fact]
    public async Task The_application_is_not_done_while_the_page_is_still_sending()
    {
        var (session, reads) = SlowSend(3);
        var outcome = await Agent(session, [(7, "Earliest start date", "Imediato")], Sent).RunAsync(Job, default);
        Assert.Equal(ApplyStates.Submitted, outcome.State);
        Assert.True(reads() > 3);
    }

    [Fact]
    public async Task A_send_that_never_ends_goes_to_the_user_and_is_not_repeated()
    {
        var (session, _) = SlowSend(int.MaxValue);
        var outcome = await Agent(session, [(7, "Earliest start date", "Imediato")], Sent).RunAsync(Job, default);
        Assert.Equal(ApplyStates.Manual, outcome.State);
        Assert.Single(session.Log, l => l.StartsWith("submit"));
    }

    [Fact]
    public async Task Captcha_hands_the_application_to_the_user_without_waiting()
    {
        var session = new FakeSession { CaptchaOnce = true };
        var outcome = await Agent(session, [(7, "Earliest start date", "Imediato")]).RunAsync(Job, default);
        Assert.Equal(ApplyStates.Manual, outcome.State);
        Assert.StartsWith("captcha", outcome.Detail);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("submit"));
    }

    private static ApplyAgent AgentWithSolver(FakeSession session, Func<string, byte[], JsonObject, CancellationToken, Task<(JsonObject, string)>> see) =>
        new ApplyAgent(session, Script, new ApplyAnswers(Assistant, [(7, "Earliest start date", "Imediato")]), Facts, Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero }, _ => { }, (_, _) => { }, null,
            new CaptchaSolver(see, _ => { }, maxRounds: 3, pause: () => TimeSpan.Zero));

    [Fact]
    public async Task The_ai_can_clear_a_captcha_and_the_application_continues()
    {
        var session = new FakeSession { CaptchaOnce = true, ChallengeRoundsLeft = 1 };
        var images = 0;
        var outcome = await AgentWithSolver(session, (prompt, png, schema, ct) =>
        {
            images++;
            Assert.Contains("1 | checkbox | Verify", prompt);
            return Task.FromResult((new JsonObject
            {
                ["status"] = "act", ["notes"] = "checkbox",
                ["actions"] = new JsonArray(new JsonObject { ["op"] = "click", ["mark"] = "1", ["x"] = 0, ["y"] = 0, ["text"] = "" }, new JsonObject { ["op"] = "click", ["mark"] = "99", ["x"] = 0, ["y"] = 0, ["text"] = "" }),
            }, "gemini/test"));
        }).RunAsync(Job, default);
        Assert.Equal(1, images);
        Assert.Equal("1", Assert.Single(session.ChallengeActions).Mark); // a marca 99 não existe: descartada
        Assert.Equal(ApplyStates.Submitted, outcome.State);
    }

    [Fact]
    public async Task When_the_ai_gives_up_the_captcha_goes_to_the_user()
    {
        var session = new FakeSession { CaptchaOnce = true, ChallengeRoundsLeft = 5 };
        var outcome = await AgentWithSolver(session, (_, _, _, _) =>
            Task.FromResult((new JsonObject { ["status"] = "cannot", ["notes"] = "rotation puzzle", ["actions"] = new JsonArray() }, "gemini/test"))).RunAsync(Job, default);
        Assert.Equal(ApplyStates.Manual, outcome.State);
        Assert.Empty(session.ChallengeActions);
    }

    private static Task<(JsonObject, string)> ClickCheckbox(string prompt, byte[] png, JsonObject schema, CancellationToken ct) =>
        Task.FromResult((new JsonObject { ["status"] = "act", ["notes"] = "", ["actions"] = new JsonArray(new JsonObject { ["op"] = "click", ["mark"] = "1", ["x"] = 0, ["y"] = 0, ["text"] = "" }) }, "gemini/test"));

    [Fact]
    public async Task A_captcha_inside_the_application_form_is_solved_right_before_submitting()
    {
        var session = new FakeSession { FormCaptcha = true, ChallengeRoundsLeft = 1 };
        var outcome = await AgentWithSolver(session, ClickCheckbox).RunAsync(Job, default);
        Assert.Equal(ApplyStates.Submitted, outcome.State);
        Assert.Single(session.ChallengeActions);
        var solvedAt = session.Log.FindIndex(l => l.StartsWith("fill f0e3", StringComparison.Ordinal));
        Assert.True(solvedAt >= 0 && session.Log.FindIndex(l => l.StartsWith("submit", StringComparison.Ordinal)) > solvedAt); // campos, captcha, envio
    }

    [Fact]
    public async Task An_unsolved_form_captcha_never_submits()
    {
        var session = new FakeSession { FormCaptcha = true, ChallengeRoundsLeft = 99 };
        var outcome = await AgentWithSolver(session, (_, _, _, _) =>
            Task.FromResult((new JsonObject { ["status"] = "cannot", ["notes"] = "grid", ["actions"] = new JsonArray() }, "m"))).RunAsync(Job, default);
        Assert.Equal(ApplyStates.Manual, outcome.State);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("submit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_autofill_engine_never_runs_on_pages_that_are_not_the_application_form()
    {
        var session = new FakeSession();
        await Agent(session, [(7, "Earliest start date", "Imediato")]).RunAsync(Job, default);
        Assert.DoesNotContain("prefill posting", session.Log); // a newsletter da página da vaga fica em paz
        Assert.Contains("prefill form", session.Log);
    }

    [Fact]
    public async Task Landing_on_the_job_list_after_our_submit_counts_as_sent()
    {
        var session = new FakeSession { RedirectToListing = true };
        var outcome = await Agent(session, [(7, "Earliest start date", "Imediato")]).RunAsync(Job, default);
        Assert.Equal(ApplyStates.Submitted, outcome.State);
        Assert.Contains("lista de vagas", outcome.Detail);
    }

    [Fact]
    public void Captcha_points_are_clamped_to_the_image()
    {
        var view = new ChallengeView("x", "", [], []);
        var actions = CaptchaSolver.ParseActions(new JsonObject
        {
            ["actions"] = new JsonArray(new JsonObject { ["op"] = "click_point", ["mark"] = "", ["x"] = 1500, ["y"] = 30, ["text"] = "" }, new JsonObject { ["op"] = "type", ["mark"] = "4", ["x"] = 0, ["y"] = 0, ["text"] = "abc" }),
        }, view);
        Assert.Equal((1000d, 30d), (Assert.Single(actions).X, actions[0].Y)); // "type" na marca 4, que não existe, sai
    }

    [Theory]
    [InlineData("https://www.linkedin.com/jobs/view/1", "https://www.linkedin.com/jobs/view/1/apply/?step=3", "https://www.linkedin.com/jobs/view/1")]
    [InlineData("https://www.linkedin.com/jobs/view/1", "https://boards.greenhouse.io/acme/jobs/9", "https://boards.greenhouse.io/acme/jobs/9")]
    [InlineData("https://acme.com/jobs/1", "about:blank", "https://acme.com/jobs/1")]
    public void Manual_continuation_opens_the_page_where_it_stopped_except_on_job_boards(string job, string stopped, string expected) =>
        Assert.Equal(expected, ApplyRunner.ManualUrl(job, stopped));

    [Fact]
    public async Task Login_uses_the_browser_session_from_the_extension()
    {
        var session = new FakeSession { LoginFirst = true };
        var options = new ApplyAgentOptions { ConfirmBeforeSubmit = false, CookieWait = TimeSpan.FromSeconds(10), ActionPause = () => TimeSpan.Zero };
        var run = Agent(session, [(7, "Earliest start date", "Imediato")], options).RunAsync(Job with { Url = "https://jobs.acme.test/1" }, default);
        for (var i = 0; i < 300 && !ApplyRuntime.PendingDomains().Contains("acme.test"); i++) await Task.Delay(10);
        Assert.True(ApplyRuntime.Deliver("acme.test", [new BrowserCookie("sid", "1", ".acme.test", "/", null, true, true, "lax"), new BrowserCookie("x", "1", ".other.test", "/", null, true, true, "lax")]));
        var outcome = await run;
        Assert.Contains("cookies 1", session.Log); // só os do domínio pedido
        Assert.Equal(ApplyStates.Submitted, outcome.State);
        ApplyRuntime.Forget("acme.test");
    }

    [Fact]
    public async Task A_site_that_drops_the_copied_session_asks_for_a_login_in_the_automation_browser()
    {
        // O site descarta o cookie de sessão que a extensão mandou: entrar de novo no navegador do usuário não adianta.
        var session = new FakeSession { LoginFirst = true, LoginUrl = "https://secure.indeed.com/auth", SiteDrops = ["SHOE"] };
        var options = new ApplyAgentOptions { CookieWait = TimeSpan.FromSeconds(10), ActionPause = () => TimeSpan.Zero };
        var run = Agent(session, [], options).RunAsync(Job, default);
        for (var i = 0; i < 300 && !ApplyRuntime.PendingDomains().Contains("indeed.com"); i++) await Task.Delay(10);
        ApplyRuntime.Deliver("indeed.com", [new BrowserCookie("SHOE", "x", ".indeed.com", "/", null, true, true, "no_restriction"), new BrowserCookie("PPID", "y", ".indeed.com", "/", null, true, false, "no_restriction")]);
        var outcome = await run;
        Assert.Equal(ApplyStates.NeedsLogin, outcome.State);
        Assert.Contains("não aceitou a sessão", outcome.Detail);
        Assert.Contains("goto https://jobs.acme.test/1", session.Log.Skip(1)); // volta para a vaga, não para a página de login
        ApplyRuntime.Forget("indeed.com");
    }

    // Copiar o li_at do navegador do usuário fazia o LinkedIn invalidar a sessão e derrubar o login no navegador dele a cada
    // candidatura. A sessão do LinkedIn nunca sai do navegador do usuário: a automação tem a dela, feita uma vez na janela de login.
    [Fact]
    public async Task The_linkedin_session_is_never_copied_out_of_the_users_browser()
    {
        var session = new FakeSession { LoginFirst = true, LoginUrl = "https://www.linkedin.com/login" };
        var options = new ApplyAgentOptions { CookieWait = TimeSpan.FromSeconds(5), ActionPause = () => TimeSpan.Zero };
        var run = new ApplyAgent(session, Script, new ApplyAnswers(Assistant, []), Facts, Prefill, new ApplyFiles(null, null), options, _ => { }, (_, _) => { })
            .ForRun(6).RunAsync(Job, default);
        // A extensão manda a sessão do LinkedIn: nem o pedido nem o cookie podem existir (era o li_at copiado que derrubava o login).
        for (var i = 0; i < 200 && !ApplyRuntime.PendingDomains().Contains("linkedin.com"); i++) await Task.Delay(10);
        ApplyRuntime.Deliver("linkedin.com", [new BrowserCookie("li_at", "secret", ".linkedin.com", "/", null, true, true, "no_restriction")]);
        var outcome = await run;
        Assert.Equal(ApplyStates.NeedsLogin, outcome.State);
        Assert.Contains("feito uma vez no navegador da automação", outcome.Detail);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("cookies", StringComparison.Ordinal));
        Assert.Single(session.Log, l => l.StartsWith("goto", StringComparison.Ordinal)); // só abriu a vaga: nenhuma sessão foi copiada
    }

    [Theory]
    [InlineData("https://br.linkedin.com/jobs/view/consultor-de-implanta%C3%A7%C3%A3o-zendesk-at-jobbol-4499285347?position=7&pageNum=0&refId=D8S", "https://www.linkedin.com/jobs/view/4499285347/")]
    [InlineData("https://www.linkedin.com/jobs/view/4499285347/", "https://www.linkedin.com/jobs/view/4499285347/")]
    [InlineData("https://www.linkedin.com/jobs/collections/recommended/?currentJobId=4499285347", "https://www.linkedin.com/jobs/view/4499285347/")]
    [InlineData("https://boards.greenhouse.io/acme/jobs/4499285347", "https://boards.greenhouse.io/acme/jobs/4499285347")]
    public void LinkedIn_jobs_open_on_the_logged_in_page(string url, string expected) => Assert.Equal(expected, PageDetectors.CanonicalJobUrl(url));

    [Fact]
    public async Task Login_without_a_session_asks_the_user_and_watches_the_domain()
    {
        var session = new FakeSession { LoginFirst = true };
        var options = new ApplyAgentOptions { CookieWait = TimeSpan.FromMilliseconds(30), ActionPause = () => TimeSpan.Zero };
        var job = Job with { Url = "https://jobs.nologin.test/1" };
        var outcome = await new ApplyAgent(session, Script, new ApplyAnswers(Assistant, []), Facts, Prefill, new ApplyFiles(null, null), options, _ => { }, (_, _) => { })
            .ForRun(5).RunAsync(job, default);
        Assert.Equal(ApplyStates.NeedsLogin, outcome.State);
        Assert.Equal("acme.test", outcome.Domain); // o domínio da página de login, não o da vaga
        Assert.Contains("acme.test", ApplyRuntime.PendingDomains());
        ApplyRuntime.Forget("acme.test");
    }

    // Cadence e Infios: o visitante sem conta também tem PLAY_SESSION, e cada "sessão nova" dele recomeçava a execução à toa.
    [Fact]
    public async Task A_workday_company_that_still_asks_for_login_waits_for_its_own_account()
    {
        const string domain = "acme.wd1.myworkdayjobs.com";
        var session = new FakeSession { LoginFirst = true, LoginUrl = $"https://{domain}/careers/login", SiteDrops = ["any"] };
        var options = new ApplyAgentOptions { CookieWait = TimeSpan.FromSeconds(10), ActionPause = () => TimeSpan.Zero };
        var run = Agent(session, [], options).RunAsync(Job, default);
        for (var i = 0; i < 300 && !ApplyRuntime.PendingDomains().Contains(domain); i++) await Task.Delay(10);
        ApplyRuntime.Deliver(domain, [new BrowserCookie("PLAY_SESSION", "x", domain, "/", null, true, true, "lax")]);
        var outcome = await run;
        Assert.Equal(ApplyStates.NeedsLogin, outcome.State);
        Assert.Contains(PageDetectors.CopyUselessMark, outcome.Detail);
        Assert.False(outcome.RetryWithSession);
        ApplyRuntime.Forget(domain);
    }

    [Fact]
    public async Task A_workday_job_page_taken_for_a_login_is_applied_without_copying_cookies()
    {
        const string url = "https://acme.wd1.myworkdayjobs.com/careers/job/Engineer_R12345";
        var session = new FakeSession
        {
            Custom = s => s.Log.Any(l => l.Contains("f0e1"))
                ? new PageSnapshot(url + "/apply", "Engineer", "Closed", [], [])
                : new PageSnapshot(url, "Engineer", "Sign In Engineer", [new("f0e0", "button", "Sign In"), new("f0e1", "link", "Apply")], []),
        };
        Task<(JsonObject, string)> Decide(string prompt, JsonObject schema, CancellationToken ct) => Task.FromResult((new JsonObject
        {
            ["page_kind"] = prompt.Contains("| Sign In |") ? "login" : "closed", ["notes"] = "", ["actions"] = new JsonArray(),
        }, "gemini/test"));
        var logs = new List<string>();
        await new ApplyAgent(session, Decide, new ApplyAnswers(Assistant, []), Facts, Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, logs.Add, (_, _) => { }).ForRun(9).RunAsync(Job with { Url = url }, default);
        Assert.Contains(logs, l => l.Contains("não pede senha"));
        Assert.DoesNotContain(session.Log, l => l.StartsWith("cookies", StringComparison.Ordinal));
    }

    // BairesDev: a extensão mandou só estatística (o login do site não fica em cookies) e o cf_clearance, preso ao navegador do usuário.
    // O site seguia pedindo login e a mensagem mandava o usuário entrar de novo no navegador dele, o que nunca resolveria.
    [Fact]
    public async Task A_site_that_still_asks_for_login_after_the_copied_cookies_points_to_the_automation_browser()
    {
        var session = new FakeSession { LoginFirst = true, SiteDrops = ["any"] };
        var logs = new List<string>();
        var options = new ApplyAgentOptions { CookieWait = TimeSpan.FromSeconds(10), ActionPause = () => TimeSpan.Zero };
        var run = new ApplyAgent(session, Script, new ApplyAnswers(Assistant, []), Facts, Prefill, new ApplyFiles(null, null), options, logs.Add, (_, _) => { })
            .ForRun(8).RunAsync(Job, default);
        for (var i = 0; i < 300 && !ApplyRuntime.PendingDomains().Contains("acme.test"); i++) await Task.Delay(10);
        ApplyRuntime.Deliver("acme.test",
        [
            new BrowserCookie("_ga", "1", ".acme.test", "/", null, false, false, "lax"),
            new BrowserCookie("_hjSession_1", "1", ".acme.test", "/", null, true, false, "lax"),
            new BrowserCookie("cf_clearance", "secret", ".acme.test", "/", null, true, true, "no_restriction"),
        ]);
        var outcome = await run;
        Assert.Equal(ApplyStates.NeedsLogin, outcome.State);
        Assert.Contains("não aceitou a sessão copiada", outcome.Detail);
        Assert.DoesNotContain("no seu navegador (a extensão", outcome.Detail); // não manda esperar uma sessão que não vai adiantar
        Assert.True(outcome.RetryWithSession); // o executor tenta uma vez sozinho antes de pedir o login ao usuário
        Assert.Contains("cookies 2", session.Log); // o cf_clearance não é copiado
        Assert.Contains(logs, l => l.Contains("(_ga, _hjSession_1)") && !l.Contains("secret"));
        Assert.Contains(logs, l => l.Contains("parece de sessão"));
        ApplyRuntime.Forget("acme.test");
    }

    [Fact]
    public void A_login_that_persists_after_the_copied_session_is_retried_once_on_its_own()
    {
        AgentOutcome Outcome(string state, bool retry) => new(state, "d", "u", "gupy.io", "m", [], [], null, RetryWithSession: retry);
        ApplyRun Run(long attempts, long atRetry) => new(1, 1, ApplyStates.Running, "", "", "gupy.io", 0, attempts, "", "", "", "", false, "", "", "", "", null, AttemptsAtRetry: atRetry);
        Assert.True(ApplyRunner.RetriesLoginOnce(Outcome(ApplyStates.NeedsLogin, true), Run(1, 0)));
        Assert.False(ApplyRunner.RetriesLoginOnce(Outcome(ApplyStates.NeedsLogin, true), Run(2, 0))); // já tentou de novo: agora é com o usuário
        Assert.True(ApplyRunner.RetriesLoginOnce(Outcome(ApplyStates.NeedsLogin, true), Run(5, 4))); // o usuário pediu de novo: vale outra vez
        Assert.False(ApplyRunner.RetriesLoginOnce(Outcome(ApplyStates.NeedsLogin, false), Run(1, 0))); // login comum, sem sessão copiada
        Assert.False(ApplyRunner.RetriesLoginOnce(Outcome(ApplyStates.Manual, true), Run(1, 0)));
    }

    [Theory]
    [InlineData("cf_clearance", true)]
    [InlineData("__cf_bm", true)]
    [InlineData("__cflb", true)]
    [InlineData("sessionid", false)]
    [InlineData("li_at", false)]
    public void Cloudflare_challenge_cookies_are_tied_to_the_browser_that_solved_them(string name, bool bound)
    {
        Assert.Equal(bound, PageDetectors.ClientBound(name));
        Assert.Equal(!bound, PageDetectors.Copyable("acme.test", name));
    }

    [Theory]
    [InlineData("_ga", false)]
    [InlineData("_ga_98V5KJ8ZQ3", false)]
    [InlineData("_gid", false)]
    [InlineData("_fbp", false)]
    [InlineData("_hjSession_2685701", false)]
    [InlineData("_hjSessionUser_2685701", false)]
    [InlineData("__batsc__", false)]
    [InlineData("ph_phc_I9maKGbPJUQs0EPuebn4dzquSCqbMSUdoiC3LuPwSO2_posthog", false)]
    [InlineData("cf_clearance", false)]
    [InlineData("OptanonConsent", false)]
    [InlineData("sessionid", true)]
    [InlineData("sid", true)]
    [InlineData("auth_token", true)]
    [InlineData("JSESSIONID", true)]
    [InlineData("_session_id", true)]
    public void Only_cookies_that_can_carry_a_login_count_as_a_session(string name, bool session) =>
        Assert.Equal(session, PageDetectors.LooksLikeSession(name));

    [Fact]
    public void Analytics_cookies_changing_do_not_count_as_a_new_session()
    {
        var fired = 0;
        void Count(string domain) { if (domain == "fair2.example") fired++; }
        ApplyRuntime.CookiesArrived += Count;
        try
        {
            ApplyRuntime.Watch("fair2.example");
            BrowserCookie C(string name) => new(name, "1", ".fair2.example", "/", null, true, false, "lax");
            ApplyRuntime.Deliver("fair2.example", [C("sid"), C("_ga")]);
            Assert.Equal(1, fired);
            ApplyRuntime.Deliver("fair2.example", [C("sid"), C("_ga"), C("_gat_1"), C("_hjSession_9"), C("__cf_bm")]); // só estatística nova
            Assert.Equal(1, fired);
            ApplyRuntime.Deliver("fair2.example", [C("_ga"), C("_gid")]); // só estatística: nunca é uma sessão
            Assert.Equal("", ApplyRuntime.SessionSignature("fair2.example", [C("_ga"), C("_gid"), C("cf_clearance")]));
            ApplyRuntime.Deliver("fair2.example", [C("_ga"), C("sid"), C("token")]); // entrou de verdade
            Assert.Equal(2, fired);
        }
        finally { ApplyRuntime.CookiesArrived -= Count; ApplyRuntime.Forget("fair2.example"); }
    }

    // A página muda a cada passo (o erro e a máscara vão e voltam), então nunca fica "igual três vezes" (vaga 1090).
    [Fact]
    public async Task A_form_that_changes_without_advancing_is_reported_as_stalled()
    {
        var looks = 0;
        var calls = 0;
        var session = new FakeSession
        {
            Custom = _ => new PageSnapshot("https://jobs.acme.test/curriculo", "Currículo", "Campos obrigatórios faltando: CEP", [
                new("f0e1", "text", "Celular *", Value: ++looks % 2 == 0 ? "31 (97) 13395-18" : "55 (31) 97133-9518", Error: looks % 2 == 0 ? "O celular deve conter 9 dígitos" : "O celular é inválido"),
                new("f0e2", "button", "Avançar"),
            ], []),
        };
        Task<(JsonObject, string)> Insisting(string p, JsonObject s, CancellationToken c)
        {
            calls++;
            var click = new JsonObject { ["op"] = "click", ["id"] = "f0e2", ["fact"] = "", ["option"] = "", ["value"] = "" };
            return Task.FromResult((new JsonObject { ["page_kind"] = "form", ["notes"] = "filling address", ["actions"] = new JsonArray(click) }, "m"));
        }
        var outcome = await new ApplyAgent(session, Insisting, new ApplyAnswers(Assistant, []), Facts, Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, _ => { }, (_, _) => { }).RunAsync(Job, default);
        Assert.Equal(ApplyStates.Stalled, outcome.State);
        Assert.Contains("parou de avançar", outcome.Detail);
        Assert.Contains("Celular", outcome.Detail);
        Assert.True(calls <= 6, $"{calls} chamadas à IA");
    }

    [Fact]
    public async Task A_page_that_never_changes_is_reported_as_stalled()
    {
        var session = new FakeSession();
        Task<(JsonObject, string)> Idle(string p, JsonObject s, CancellationToken c) =>
            Task.FromResult((new JsonObject { ["page_kind"] = "other", ["notes"] = "", ["actions"] = new JsonArray() }, "m"));
        var outcome = await new ApplyAgent(session, Idle, new ApplyAnswers(Assistant, []), Facts, Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, _ => { }, (_, _) => { }).RunAsync(Job, default);
        Assert.Equal(ApplyStates.Stalled, outcome.State);
    }

    // A revisão do Indeed ("Verificar sua candidatura") tem o botão "Enviar sua candidatura" e a frase de privacidade que parece
    // confirmação. Sem nenhum envio nosso, a candidatura era dada como enviada e a vaga marcada como aplicada (vaga 1170, que
    // o usuário teve de fazer à mão).
    [Fact]
    public async Task A_review_page_is_never_reported_as_sent_without_our_submit()
    {
        Task<(JsonObject, string)> Idle(string p, JsonObject s, CancellationToken c) =>
            Task.FromResult((new JsonObject { ["page_kind"] = "other", ["notes"] = "", ["actions"] = new JsonArray() }, "m"));
        var session = new FakeSession { Page = "review" };
        var outcome = await new ApplyAgent(session, Idle, new ApplyAnswers(Assistant, []), Facts, Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, _ => { }, (_, _) => { }).RunAsync(Job, default);
        Assert.NotEqual(ApplyStates.Submitted, outcome.State);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("submit", StringComparison.Ordinal));
    }

    // A revisão fica noutro endereço e a IA a chama de "confirmation": o envio era recusado ("a página não foi confirmada como
    // formulário") e a candidatura travava sem nunca clicar em enviar (vaga 1151).
    [Fact]
    public async Task The_review_page_of_the_site_is_still_submitted()
    {
        Task<(JsonObject, string)> Ai(string prompt, JsonObject schema, CancellationToken ct)
        {
            var reply = prompt.Contains("| Enviar sua candidatura |")
                ? new JsonObject
                {
                    ["page_kind"] = "confirmation", ["notes"] = "review page; submitting",
                    ["actions"] = new JsonArray(new JsonObject { ["op"] = "submit", ["id"] = "f0e7", ["fact"] = "", ["option"] = "", ["value"] = "" }),
                }
                : new JsonObject { ["page_kind"] = "other", ["notes"] = "", ["actions"] = new JsonArray() };
            return Task.FromResult((reply, "m"));
        }
        var session = new FakeSession { Page = "review" };
        var outcome = await new ApplyAgent(session, Ai, new ApplyAnswers(Assistant, []), Facts, Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero }, _ => { }, (_, _) => { }).RunAsync(Job, default);
        Assert.Equal(ApplyStates.Submitted, outcome.State);
        Assert.Contains(session.Log, l => l.StartsWith("submit", StringComparison.Ordinal));
        Assert.DoesNotContain(session.Log, l => l.Contains("Envio ignorado"));
    }

    [Fact]
    public async Task An_apply_on_company_site_button_is_not_mistaken_for_no_online_application()
    {
        var calls = 0;
        // Primeiro a IA erra ("no_online_apply" com o botão na tela); depois segue o roteiro normal.
        Task<(JsonObject, string)> Confused(string prompt, JsonObject schema, CancellationToken ct) =>
            ++calls == 1 ? Task.FromResult((new JsonObject { ["page_kind"] = "no_online_apply", ["notes"] = "external", ["actions"] = new JsonArray() }, "m")) : Script(prompt, schema, ct);
        var session = new FakeSession();
        var outcome = await new ApplyAgent(session, Confused, new ApplyAnswers(Assistant, [(7, "Earliest start date", "Imediato")]), Facts, Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero }, _ => { }, (_, _) => { }).RunAsync(Job, default);
        Assert.True(outcome.State == ApplyStates.Submitted, $"{outcome.State}: {outcome.Detail} | {string.Join(" / ", session.Log)}");
        Assert.Contains("click f0e1 ", session.Log);
    }

    [Fact]
    public async Task Closed_posting_goes_back_to_the_user()
    {
        Task<(JsonObject, string)> Closed(string p, JsonObject s, CancellationToken c) =>
            Task.FromResult((new JsonObject { ["page_kind"] = "closed", ["notes"] = "expired", ["actions"] = new JsonArray() }, "m"));
        var outcome = await new ApplyAgent(new FakeSession(), Closed, new ApplyAnswers(Assistant, []), Facts, Prefill, new ApplyFiles(null, null),
            new ApplyAgentOptions(), _ => { }, (_, _) => { }).RunAsync(Job, default);
        Assert.Equal(ApplyStates.Manual, outcome.State);
    }
}

public class ApplyStoreTests
{
    [Fact]
    public void Enqueue_reuses_the_active_run_and_skips_applied_jobs()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        var job = t.AddJob();
        var id = store.Enqueue(job);
        Assert.NotNull(id);
        Assert.Equal(id, store.Enqueue(job));
        Assert.Contains(t.Changes, c => c is ApplyRunsChanged);
        var applied = t.AddJob(status: "applied");
        Assert.Null(store.Enqueue(applied));
    }

    [Fact]
    public void List_puts_runs_waiting_for_the_user_first()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        var done = store.Enqueue(t.AddJob(title: "Done"))!.Value;
        store.SetState(done, ApplyStates.Submitted, "ok");
        var asking = store.Enqueue(t.AddJob(title: "Asking"))!.Value;
        store.SetState(asking, ApplyStates.Question, "1 pergunta");
        var list = store.List();
        Assert.Equal([asking, done], list.Select(r => r.Id));
        Assert.Equal("Asking", list[0].Title);
        Assert.Equal("Acme", list[0].Company);
        Assert.NotNull(list[1].FinishedAt);
    }

    [Fact]
    public void Claim_run_and_record_a_submitted_result()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        var job = t.AddJob();
        var id = store.Enqueue(job)!.Value;
        var run = store.ClaimNext(DateTime.UtcNow.AddSeconds(1))!;
        Assert.Equal(ApplyStates.Running, run.State);
        Assert.Equal(1, run.Attempts);
        Assert.Null(store.ClaimNext(DateTime.UtcNow.AddSeconds(1)));

        store.SetState(id, ApplyStates.Submitted, "ok", domain: "acme.test");
        store.RecordResult(id, job, "submitted", "https://jobs.acme.test/thanks?x=1", [("Email", "ana@example.com", "fact:cfg:candidate_email")], "gemini/x");
        Assert.Equal("applied", t.Scalar<string>("SELECT status FROM jobs WHERE id=@job", new { job }));
        Assert.Equal("sent", t.Scalar<string>("SELECT status FROM applications WHERE job_id=@job", new { job }));
        Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM form_answers WHERE job_id=@job", new { job }));
        var payload = t.Scalar<string>("SELECT payload FROM qpid_application_results WHERE job_id=@job", new { job });
        Assert.Contains("\"automatic\":true", payload);
        Assert.DoesNotContain("x=1", payload); // sem query string
        Assert.Equal((1, 1), store.SubmittedToday("acme.test", DateTime.Now));
        Assert.Equal((1, 0), store.SubmittedToday("other.test", DateTime.Now));
    }

    [Fact]
    public void User_answers_are_saved_once_per_question_and_reused()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        var job = t.AddJob();
        var id = store.Enqueue(job)!.Value;
        store.SetState(id, ApplyStates.Question, "1 pergunta", questionJson: ApplyStore.QuestionsJson([new OpenQuestion("f0e5", "Earliest start date? *", [], true)]));
        Assert.Equal("Earliest start date? *", Assert.Single(store.Get(id)!.Questions).Question);
        store.Answer(id, new Dictionary<string, string> { ["Earliest start date? *"] = "Imediato" });
        store.SaveUserAnswer("earliest start date", "Em 15 dias");
        var saved = Assert.Single(store.UserAnswers());
        Assert.Equal("Em 15 dias", saved.Answer);
        Assert.Equal(ApplyStates.Pending, store.Get(id)!.State);
    }

    [Fact]
    public void Interrupted_runs_return_to_the_queue_and_manual_jobs_go_back_to_worth()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        var job = t.AddJob(status: "prepared");
        var id = store.Enqueue(job)!.Value;
        store.ClaimNext(DateTime.UtcNow.AddSeconds(1));
        Assert.Equal(1, store.RecoverInterrupted());
        Assert.Equal(ApplyStates.Pending, store.Get(id)!.State);
        store.MarkManual(job, "captcha não resolvido");
        Assert.Equal("worth", t.Scalar<string>("SELECT status FROM jobs WHERE id=@job", new { job }));
        Assert.StartsWith("Aplicar manualmente: captcha", t.Scalar<string>("SELECT notes FROM jobs WHERE id=@job", new { job }));
    }

    [Fact]
    public void Worth_jobs_enter_the_queue_only_with_the_setting_on()
    {
        using var t = new TempDb();
        var triage = new Odradek.Core.Engines.TriageService(t.Db, new Odradek.Core.Ai.AiClient(new HttpClient()), _ => "");
        var job = t.AddJob(status: "prepared");
        triage.MarkWorthLooking(job, 80, "ok", "detalhe");
        Assert.Equal(0, t.Scalar<long>("SELECT COUNT(*) FROM apply_runs"));
        new SettingsStore(t.Db).Set("auto_apply_browser", "1");
        triage.MarkWorthLooking(job, 80, "ok", "detalhe");
        Assert.Equal(1, t.Scalar<long>("SELECT COUNT(*) FROM apply_runs WHERE job_id=@job AND state='pending'", new { job }));
    }
}

public class ApplyProfileTests
{
    [Fact]
    public void Facts_come_from_the_panel_the_extension_and_saved_answers()
    {
        var cfg = new Dictionary<string, string>
        {
            ["candidate_name"] = "Ana Maria Silva", ["candidate_email"] = "ana@example.com", ["candidate_gender"] = "not_informed", ["candidate_contract_type"] = "ask",
            [ApplyProfile.SettingKey] = """{"profile":{"github":"https://github.com/ana","birthDate":"1995-04-02"},"fields":[{"key":"github","label":"GitHub URL"}],"educations":[{"institution":"USP","course":"Computação"}]}""",
        };
        var facts = ApplyProfile.Facts(cfg, [(3, "Earliest start date?", "Imediato")], "Dear team");
        Assert.Contains(facts, f => f.Id == "cfg:first_name" && f.Value == "Ana");
        Assert.Contains(facts, f => f.Id == "cfg:last_name" && f.Value == "Maria Silva");
        Assert.Contains(facts, f => f.Id == "cfg:candidate_gender" && f.Value == "Prefer not to say");
        Assert.DoesNotContain(facts, f => f.Id == "cfg:candidate_contract_type");
        Assert.Contains(facts, f => f.Id == "ext:github" && f.Label == "GitHub URL");
        Assert.Contains(facts, f => f.Id == "edu:1:institution" && f.Value == "USP");
        Assert.Contains(facts, f => f.Id == "answer:3" && f.Value == "Imediato");
        Assert.Contains(facts, f => f.Id == "cover_letter");
    }

    [Fact]
    public void Prefill_uses_the_synced_extension_profile_and_its_phone_notation()
    {
        var cfg = new Dictionary<string, string>
        {
            [ApplyProfile.SettingKey] = """{"profile":{"firstName":"Ana"},"phoneFormats":{"https://*.inhire.app":"international","https://jobs.x.com":"national"}}""",
        };
        Assert.Equal("international", ApplyProfile.PrefillMessage(cfg, "https://acme.inhire.app/vagas/1")["phoneFormat"]!.GetValue<string>());
        Assert.Equal("national", ApplyProfile.PrefillMessage(cfg, "https://jobs.x.com/a")["phoneFormat"]!.GetValue<string>());
        Assert.Equal("auto", ApplyProfile.PrefillMessage(cfg, "https://other.com/")["phoneFormat"]!.GetValue<string>());
        var panelOnly = ApplyProfile.PrefillMessage(new Dictionary<string, string> { ["candidate_name"] = "Ana Silva" }, "https://a.com");
        Assert.Equal("Silva", panelOnly["profile"]!["lastName"]!.GetValue<string>());
    }
}

public class AutoApplyRoutesTests
{
    [Fact]
    public async Task Cookie_routes_need_the_pairing_token_and_only_accept_requested_domains()
    {
        using var api = ApiHarness.Start();
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await api.Json("GET", "/api/auto-apply/cookie-requests", token: null)).Status);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await api.Json("POST", "/api/auto-apply/cookies", token: ApiHarness.QpidToken, body: "{}")).Status);
        var token = new Odradek.Core.Actions.ExtensionTokenActions(api.Temp.Db).Issue();

        const string cookies = """{"domain":"routes-test.example","cookies":[{"name":"sid","value":"abc","domain":".routes-test.example","path":"/","secure":true,"httpOnly":true,"sameSite":"lax","expirationDate":1999999999.5}]}""";
        var (_, refused) = await api.Json("POST", "/api/auto-apply/cookies", token, cookies);
        Assert.False(refused!["ok"]!.GetValue<bool>()); // ninguém pediu esse domínio

        var waiting = ApplyRuntime.RequestCookiesAsync("routes-test.example", TimeSpan.FromSeconds(10), default);
        var (_, list) = await api.Json("GET", "/api/auto-apply/cookie-requests", token);
        Assert.Contains("routes-test.example", list!["domains"]!.AsArray().Select(d => d!.GetValue<string>()));
        var (_, accepted) = await api.Json("POST", "/api/auto-apply/cookies", token, cookies);
        Assert.True(accepted!["ok"]!.GetValue<bool>());
        var received = Assert.Single((await waiting)!);
        Assert.Equal(("sid", "abc", true), (received.Name, received.Value, received.HttpOnly));
        ApplyRuntime.Forget("routes-test.example");
    }

    [Fact]
    public async Task The_extension_profile_is_saved_for_the_background_applications()
    {
        using var api = ApiHarness.Start();
        var token = new Odradek.Core.Actions.ExtensionTokenActions(api.Temp.Db).Issue();
        var (status, _) = await api.Json("POST", "/api/autofill-profile", token, """{"profile":{"firstName":"Ana"},"fields":[],"secret":"x"}""");
        Assert.Equal(System.Net.HttpStatusCode.OK, status);
        var saved = new SettingsStore(api.Temp.Db).Get(ApplyProfile.SettingKey);
        Assert.Contains("\"firstName\":\"Ana\"", saved);
        Assert.DoesNotContain("secret", saved); // só as chaves do perfil
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await api.Json("POST", "/api/autofill-profile", token, """{"fields":[]}""")).Status);
    }
}

public class ApplyQueueFairnessTests
{
    [Fact]
    public void Answered_runs_go_first_and_only_real_submissions_space_the_queue()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        var waiting = store.Enqueue(t.AddJob())!.Value;   // na fila desde antes
        var answered = store.Enqueue(t.AddJob())!.Value;
        store.SetState(answered, ApplyStates.Question, "1 pergunta");
        store.Answer(answered, new Dictionary<string, string> { ["Excel avançado"] = "Intermediário" });
        Assert.Equal(answered, store.ClaimNext(DateTime.UtcNow.AddSeconds(1))!.Id);
        store.SetState(answered, ApplyStates.Manual, "voltou para você");
        Assert.Null(store.LastFinished()); // devolver ao usuário não conta como envio
        Assert.Equal(waiting, store.ClaimNext(DateTime.UtcNow.AddSeconds(1))!.Id);
    }

    [Fact]
    public void Repeated_cookie_deliveries_without_a_new_session_do_not_restart_login_runs()
    {
        var fired = 0;
        void Count(string domain) { if (domain == "fair.example") fired++; }
        ApplyRuntime.CookiesArrived += Count;
        try
        {
            ApplyRuntime.Watch("fair.example");
            var cookies = new List<BrowserCookie> { new("a", "1", ".fair.example", "/", null, true, false, "lax") };
            ApplyRuntime.Deliver("fair.example", cookies);
            ApplyRuntime.Deliver("fair.example", cookies);
            ApplyRuntime.Deliver("fair.example", cookies);
            Assert.Equal(1, fired);
            ApplyRuntime.Deliver("fair.example", [.. cookies, new("session", "x", ".fair.example", "/", null, true, true, "lax")]); // entrou no site
            Assert.Equal(2, fired);
            Assert.Equal("", ApplyRuntime.SessionSignature("linkedin.com", [new("bcookie", "1", ".linkedin.com", "/", null, true, false, "lax")])); // sem li_at = sem sessão
        }
        finally { ApplyRuntime.CookiesArrived -= Count; ApplyRuntime.Forget("fair.example"); }
    }

    // A sessão do LinkedIn que a extensão manda não entra em lugar nenhum: o domínio nem é pedido (Watch) e a entrega é
    // recusada, então nenhum caminho (início da execução ou página de login) põe o token do usuário no navegador da automação.
    [Fact]
    public void Cookies_from_the_extension_never_carry_the_linkedin_session()
    {
        Assert.False(ApplyRuntime.Deliver("linkedin.com", [new("li_at", "secret", ".linkedin.com", "/", null, true, true, "no_restriction")]));
        Assert.Empty(ApplyRuntime.Latest("linkedin.com"));

        // Num site comum a entrega continua valendo: o filtro não é um bloqueio geral.
        ApplyRuntime.Watch("fair.example");
        try
        {
            Assert.True(ApplyRuntime.Deliver("fair.example", [new("sid", "1", ".fair.example", "/", null, true, false, "lax")]));
            Assert.Single(ApplyRuntime.Latest("fair.example"));
        }
        finally { ApplyRuntime.Forget("fair.example"); }
    }

    // Nada de LinkedIn é pedido à extensão: sem sessão copiada, não há por que a extensão ler os cookies do usuário nesse site.
    [Fact]
    public async Task The_extension_is_never_asked_for_the_linkedin_session()
    {
        ApplyRuntime.Watch("linkedin.com");
        ApplyRuntime.Watch("other.example");
        try
        {
            Assert.DoesNotContain("linkedin.com", ApplyRuntime.PendingDomains());
            Assert.Contains("other.example", ApplyRuntime.PendingDomains());
            Assert.Empty((await ApplyRuntime.RequestCookiesAsync("linkedin.com", TimeSpan.FromMilliseconds(50), default))!);
            Assert.DoesNotContain("linkedin.com", ApplyRuntime.PendingDomains());
        }
        finally { ApplyRuntime.Forget("linkedin.com"); ApplyRuntime.Forget("other.example"); }
    }

    [Fact]
    public async Task Consent_questions_follow_the_setting()    {
        var consent = new PageElement("f0e1", "radio", "Data Privacy Policy*", Required: true, Options: ["Sim", "Não"]);
        Task<(string, string)> Yes(string q, CancellationToken ct) => Task.FromResult(("Sim", "m"));
        var asked = await new ApplyAnswers(Yes, []).ResolveAsync([consent], "", default);
        Assert.Single(asked.Open);
        var auto = await new ApplyAnswers(Yes, [], allowConsent: true).ResolveAsync([consent], "", default);
        Assert.Equal("Sim", Assert.Single(auto.Answered).Action.Value);
    }
}

public class ApplyLogTests
{
    private const string Log = """
        16:20:01 Tentativa 3: Full Stack Developer — MOST
        16:20:02 Abrindo https://br.indeed.com/viewjob?jk=1
        16:20:10 Passo 1 (posting): clicking to apply on the company's site.
        16:20:13 Motor da extensão preencheu 5 campo(s)
        16:20:14 Passo 2 (form): filling out the form.
        16:20:16 Resposta (Assistente): Authorized? → Yes
        16:20:18 Aplicar manualmente: captcha (desafio de verificação (www.google.com)): continue no seu navegador
        16:21:00 Sessão de linkedin.com recebida do seu navegador; recomeçando
        16:21:21 Tentativa 4: Full Stack Developer — MOST
        16:21:22 Abrindo https://br.indeed.com/viewjob?jk=1
        16:21:29 Passo 1 (posting): clicking
        """;

    [Fact]
    public void History_is_grouped_by_attempt_and_step()
    {
        var attempts = ApplyLog.Parse(Log);
        Assert.Equal([3, 4], attempts.Select(a => a.Number));
        var third = attempts[0];
        Assert.Equal("16:20:01", third.Time);
        Assert.Single(third.Setup); // "Abrindo …"
        Assert.Equal([1, 2], third.Steps.Select(s => s.Number));
        Assert.Equal("form", third.Steps[1].PageKind);
        Assert.Equal("Motor da extensão preencheu 5 campo(s)", Assert.Single(third.Steps[0].Lines).Text);
        Assert.StartsWith("Aplicar manualmente: captcha", third.Outcome!.Text);
        Assert.Contains("recomeçando", Assert.Single(third.After).Text);
        Assert.Null(attempts[1].Outcome);
        Assert.Equal("passo 1 · página da vaga", attempts[1].CurrentStep);
    }

    [Fact]
    public void Old_or_empty_histories_still_read()
    {
        Assert.Empty(ApplyLog.Parse(""));
        var legacy = Assert.Single(ApplyLog.Parse("10:00:00 Abrindo x\n10:00:05 Passo 1 (form): y"));
        Assert.Equal(1, legacy.Number);
        Assert.Single(legacy.Steps);
        Assert.True(ApplyLog.IsOutcome("Enviada: mensagem na página"));
        Assert.True(ApplyLog.IsOutcome("Erro: timeout"));
        Assert.False(ApplyLog.IsOutcome("Enviando a candidatura"));
    }
}

/// <summary>Candidatura no Gupy (vaga 1951, 10/12/2026): aviso de tamanho lido como erro, rótulos que eram opções e perguntas pessoais respondidas pelo Assistente.</summary>
public class GupyQuestionsTests
{
    private static ApplyAnswers Answers(List<string> asked, string reply = "Sim") =>
        new((question, _) => { asked.Add(question); return Task.FromResult((reply, "gemini/test")); }, [])
        {
            Job = new ApplyJob(1951, 80, "Analista Field Service", "Hitss", "https://br.indeed.com/viewjob?jk=699334955b60fb5e", ""),
        };

    [Fact]
    public void A_length_hint_is_not_an_error_while_the_value_fits()
    {
        Assert.Equal("", ActionValidator.RealError("Máx. 1000 caracteres", "2500"));
        Assert.Equal("", ActionValidator.RealError("Máx. 1000 caracteres", ""));
        Assert.Equal("", ActionValidator.RealError("4/1000", "2500"));
        Assert.Equal("", ActionValidator.RealError("Maximum 255 characters", "Ana"));
        Assert.Equal("Máx. 3 caracteres", ActionValidator.RealError("Máx. 3 caracteres", "2500"));
        Assert.Equal("Este campo é obrigatório", ActionValidator.RealError("Este campo é obrigatório", ""));
    }

    [Fact]
    public void A_label_that_is_one_of_the_options_is_unreadable()
    {
        Assert.True(ActionValidator.UnreadableQuestion(new PageElement("f0e1", "radio", "Não", Options: ["Sim", "Não"])));
        Assert.True(ActionValidator.UnreadableQuestion(new PageElement("f0e2", "checkbox", "Não")));
        Assert.False(ActionValidator.UnreadableQuestion(new PageElement("f0e3", "radio", "2. Você já trabalhou na Global Hitss?", Options: ["Sim", "Não"])));
        Assert.False(ActionValidator.UnreadableQuestion(new PageElement("f0e4", "checkbox", "3. Disponibilidade — Remota")));
        Assert.False(ActionValidator.UnreadableQuestion(new PageElement("f0e5", "text", "Não")));
        // Caso da execução 80: o rádio "Não" já tinha "Não" escolhido; nada a perguntar.
        Assert.False(ActionValidator.UnreadableQuestion(new PageElement("f0e1", "radio", "Não", Value: "Não", Options: ["Sim", "Não"])));
    }

    [Fact]
    public async Task Current_benefits_go_to_the_user_and_never_to_the_assistant()
    {
        var asked = new List<string>();
        var field = new PageElement("f0e7", "textarea", "7. Informe seu pacote de benefícios atual ou último: * (Digite sua resposta aqui)", Required: true);
        var (answered, open) = await Answers(asked).ResolveAsync([field], "job", CancellationToken.None);
        Assert.Empty(answered);
        Assert.Single(open);
        Assert.Empty(asked);
        Assert.True(SensitiveFields.IsOwnCompensation("What benefits do you currently receive?"));
        Assert.True(SensitiveFields.IsOwnCompensation("Salário atual"));
        Assert.False(SensitiveFields.IsOwnCompensation("Conheça nossos benefícios"));
    }

    [Fact]
    public async Task How_did_you_hear_comes_from_the_job_source_or_goes_to_the_user()
    {
        var asked = new List<string>();
        var answers = Answers(asked, "LinkedIn");
        var withIndeed = new PageElement("f0e4", "radio", "4. Como soube da vaga? *", Required: true, Options: ["LinkedIn", "Indeed", "Outros"]);
        var (answered, open) = await answers.ResolveAsync([withIndeed], "job", CancellationToken.None);
        Assert.Empty(open);
        Assert.Equal("Indeed", Assert.Single(answered).Action.Value);
        Assert.Equal("job-source", answered[0].Source);

        var noIndeed = withIndeed with { Options = ["LinkedIn", "Site da empresa"] };
        (answered, open) = await answers.ResolveAsync([noIndeed], "job", CancellationToken.None);
        Assert.Empty(answered);
        Assert.Single(open);
        Assert.Empty(asked);
    }

    [Fact]
    public async Task Availability_and_work_model_questions_go_to_the_user()
    {
        var asked = new List<string>();
        PageElement[] fields =
        [
            new("f0e1", "radio", "Você tem disponibilidade para trabalhar no modelo remoto?*", Required: true, Options: ["Sim", "Não"]),
            new("f0e2", "checkbox", "3. Qual a sua disponibilidade para trabalho? * — Remota"),
            new("f0e3", "radio", "Modelo preferido", Required: true, Options: ["Remota", "Presencial", "Híbrida"]),
            new("f0e4", "radio", "Are you willing to relocate?", Required: true, Options: ["Yes", "No"]),
            new("f0e5", "checkbox", "Presencial"),
        ];
        var (answered, open) = await Answers(asked).ResolveAsync(fields, "job", CancellationToken.None);
        Assert.Empty(answered);
        Assert.Empty(asked);
        Assert.Equal(5, open.Count);
        Assert.True(open.Single(q => q.ElementId == "f0e2").Required); // o asterisco é da pergunta
        Assert.Equal(["Sim", "Não"], open.Single(q => q.ElementId == "f0e2").Options);

        // Fora do tema: continua com o Assistente.
        Assert.False(SensitiveFields.IsAvailability(new PageElement("f0e9", "radio", "Você já trabalhou na Global Hitss?", Options: ["Sim", "Não"])));
        Assert.False(SensitiveFields.IsAvailability(new PageElement("f0e8", "radio", "4. Como soube da vaga?", Options: ["LinkedIn", "Indeed"])));
    }

    [Fact]
    public async Task An_unreadable_choice_already_answered_is_not_asked_again()
    {
        var asked = new List<string>();
        var radio = new PageElement("f0e2", "radio", "Não", Required: true, Value: "Não", Options: ["Sim", "Não"]);
        var (_, open) = await Answers(asked, "Não").ResolveAsync([radio], "job", CancellationToken.None);
        Assert.Empty(open);
    }

    [Fact]
    public async Task An_unreadable_choice_goes_to_the_user_with_its_options()
    {
        var asked = new List<string>();
        var radio = new PageElement("f0e2", "radio", "Não", Required: true, Options: ["Sim", "Não"]);
        var (answered, open) = await Answers(asked).ResolveAsync([radio], "job", CancellationToken.None);
        Assert.Empty(answered);
        Assert.Equal(["Sim", "Não"], Assert.Single(open).Options);
        Assert.Empty(asked);
    }
}

/// <summary>Cidade na InHire (vaga 1972): lista de 5 570 cidades que só desenha as 10 primeiras; a opção tem a UF junto.</summary>
public class InhireCityTests
{
    [Fact]
    public void A_city_with_the_state_suffix_matches_and_counts_as_chosen()
    {
        Assert.Equal("Belo Horizonte - MG", ActionValidator.PickOption(["Belo Horizonte - MG", "Belo Oriente - MG"], "Belo Horizonte"));
        var city = new PageElement("f0e277", "combobox", "Cidade *", Required: true, Value: "Belo Horizonte - MG");
        Assert.True(ActionValidator.AlreadyChosen(city, "Belo Horizonte"));
        Assert.False(ActionValidator.AlreadyChosen(city with { Value = "Belo Horizonte do Sul Paulista - SP" }, "Belo Horizonte"));
        Assert.False(ActionValidator.AlreadyChosen(city with { Value = "Rio de Janeiro - RJ" }, "Rio"));
    }
}

/// <summary>Gupy (vaga 1951, execução 83): Sim/Não e as opções de disponibilidade desenhados como caixas soltas, cada uma com "pergunta — opção".</summary>
public class CheckboxGroupsTests
{
    private static PageSnapshot Page(params PageElement[] elements) => new("https://hitss.gupy.io/candidates/jobs/1/questions", "", "", elements, []);

    private static readonly PageElement Yes = new("f0e30", "checkbox", "2. Você ja trabalhou na Global Hitss? * — Sim");
    private static readonly PageElement No = new("f0e31", "checkbox", "2. Você ja trabalhou na Global Hitss? * — Não");
    private static readonly PageElement Presencial = new("f0e32", "checkbox", "3. Sua disponibilidade de trabalho é: * — Presencial");
    private static readonly PageElement Remota = new("f0e33", "checkbox", "3. Sua disponibilidade de trabalho é: * — Remota");
    private static readonly PageElement Hibrida = new("f0e34", "checkbox", "3. Sua disponibilidade de trabalho é: * — Híbrida");

    [Fact]
    public void Yes_no_boxes_become_one_single_choice_and_the_rest_a_multiple_choice()
    {
        var groups = CheckboxGroups.Find(Page(Yes, No, Presencial, Remota, Hibrida, new PageElement("f0e40", "checkbox", "Li e aceito a política")));
        Assert.Equal(2, groups.Count);
        var toAnswer = new List<PageElement> { Yes }; // a IA citou só a caixa "Sim"
        CheckboxGroups.Collapse(toAnswer, groups);
        var single = toAnswer.Single(e => e.Label.StartsWith("2."));
        Assert.Equal(("radio", true), (single.Kind, single.Required));
        Assert.Equal(["Sim", "Não"], single.OptionList);
        // O grupo obrigatório sem nada marcado entra mesmo sem a IA citar.
        var multi = toAnswer.Single(e => e.Label.StartsWith("3."));
        Assert.Equal(CheckboxGroups.Multi, multi.Kind);
        Assert.DoesNotContain(toAnswer, e => e.Kind == "checkbox");
    }

    [Fact]
    public void Answering_no_checks_the_no_box_instead_of_unchecking_the_yes_box()
    {
        var groups = CheckboxGroups.Find(Page(Yes, No));
        var actions = CheckboxGroups.ToChecks(new ApplyAction("choose", groups[0].Id, "Não", "assistant"), groups);
        Assert.Equal(["check f0e31"], actions.Select(a => $"{a.Op} {a.Id}"));
        // Já marcada: nada a fazer.
        Assert.Empty(CheckboxGroups.ToChecks(new ApplyAction("choose", groups[0].Id, "Não"), CheckboxGroups.Find(Page(Yes, No with { Checked = true }))));
        // Trocar de Sim para Não desmarca o Sim primeiro.
        var swap = CheckboxGroups.ToChecks(new ApplyAction("choose", groups[0].Id, "Não"), CheckboxGroups.Find(Page(Yes with { Checked = true }, No)));
        Assert.Equal(["uncheck f0e30", "check f0e31"], swap.Select(a => $"{a.Op} {a.Id}"));
    }

    [Fact]
    public void A_multiple_choice_marks_every_option_given()
    {
        var groups = CheckboxGroups.Find(Page(Presencial, Remota, Hibrida with { Checked = true }));
        var actions = CheckboxGroups.ToChecks(new ApplyAction("choose", groups[0].Id, "Remota; Híbrida", "user"), groups);
        Assert.Equal(["check f0e33"], actions.Select(a => $"{a.Op} {a.Id}"));
        Assert.Equal(["Remota", "Híbrida"], CheckboxGroups.Picked(["Presencial", "Remota", "Híbrida"], "Remota, Híbrida"));
    }

    [Fact]
    public async Task The_availability_group_goes_to_the_user_as_a_multiple_choice()
    {
        var asked = new List<string>();
        var answers = new ApplyAnswers((q, _) => { asked.Add(q); return Task.FromResult(("Sim", "gemini/test")); }, []);
        var toAnswer = new List<PageElement>();
        CheckboxGroups.Collapse(toAnswer, CheckboxGroups.Find(Page(Presencial, Remota, Hibrida)));
        var (_, open) = await answers.ResolveAsync(toAnswer, "job", CancellationToken.None);
        var question = Assert.Single(open);
        Assert.True(question.Multiple);
        Assert.True(question.Required);
        Assert.Equal(["Presencial", "Remota", "Híbrida"], question.Options);
        Assert.Empty(asked);
        // A resposta do usuário volta como escolha múltipla.
        answers.AddUserAnswers(new Dictionary<string, string> { [question.Question] = "Remota; Híbrida" });
        var (answered, _) = await answers.ResolveAsync(toAnswer, "job", CancellationToken.None);
        Assert.Equal("Remota; Híbrida", Assert.Single(answered).Action.Value);
        // E a pergunta guardada mantém o "várias".
        Assert.True(ApplyStore.ParseQuestions(ApplyStore.QuestionsJson(open)).Single().Multiple);
    }

    [Fact]
    public async Task Relatives_at_the_company_go_to_the_user()
    {
        var asked = new List<string>();
        var answers = new ApplyAnswers((q, _) => { asked.Add(q); return Task.FromResult(("Não tenho", "gemini/test")); }, []);
        var field = new PageElement("f0e50", "textarea", "5. Em caso de possuir parentes/familiares na Empresa, por favor, qual nome completo e área?", Required: true);
        var (answered, open) = await answers.ResolveAsync([field], "job", CancellationToken.None);
        Assert.Empty(answered);
        Assert.Single(open);
        Assert.Empty(asked);
        Assert.False(SensitiveFields.IsPersonalTies("Você já trabalhou na Global Hitss?"));
    }

    [Fact]
    public async Task The_agent_checks_the_no_box_when_the_assistant_answers_no()
    {
        var session = new FakeSession();
        session.Custom = fake => new PageSnapshot("https://hitss.gupy.io/candidates/jobs/1/questions", "Perguntas", "Perguntas da empresa",
            [Yes with { Checked = fake.Checked.Contains(Yes.Id) }, No with { Checked = fake.Checked.Contains(No.Id) }, new("f0e60", "button", "Salvar e continuar")], []);
        Task<(System.Text.Json.Nodes.JsonObject, string)> Decide(string prompt, System.Text.Json.Nodes.JsonObject schema, CancellationToken ct) =>
            Task.FromResult((new System.Text.Json.Nodes.JsonObject
            {
                ["page_kind"] = "form", ["notes"] = "answer the question",
                ["actions"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["op"] = "answer", ["id"] = "f0e30", ["fact"] = "", ["option"] = "", ["value"] = "" }),
            }, "gemini/test"));
        var log = new List<string>();
        var agent = new ApplyAgent(session, Decide, new ApplyAnswers((_, _) => Task.FromResult(("Não", "gemini/test")), []), [], new System.Text.Json.Nodes.JsonObject(),
            new ApplyFiles(null, null), new ApplyAgentOptions { ConfirmBeforeSubmit = false, ActionPause = () => TimeSpan.Zero, MaxSteps = 3 }, log.Add, (_, _) => { });
        await agent.RunAsync(new ApplyJob(1951, 83, "Analista", "Hitss", "https://br.indeed.com/viewjob?jk=1", ""), default);
        Assert.Contains("check f0e31 ", session.Log);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("uncheck"));
    }
}

/// <summary>Diversidade na InHire (vaga 1972, execução 85): o perfil guarda "male", "white", "no"; as opções são frases em português.</summary>
public class DeclaredOptionsTests
{
    private static readonly string[] Genders =
    [
        "Homem Cisgênero Nasceu homem e se identifica como homem.", "Mulher Cisgênero Nasceu mulher e se identifica como mulher.",
        "Homem Transgênero Sexo atribuído no nascimento foi feminino; identifica-se como homem.",
        "Mulher Transgênero Sexo atribuído no nascimento foi masculino; identifica-se como mulher.",
        "Não binário Não se identifica só como homem ou só como mulher.", "Prefiro não responder",
    ];
    private static readonly string[] Races =
    [
        "Amarela Tem origem asiática oriental (japonesa, chinesa, coreana etc.).", "Indígena Pertence a um povo originário do Brasil, dentro ou fora de aldeia.",
        "Branca Tem traços de origem europeia.", "Parda Tem mistura de raças, incluindo traços negros.", "Preta Tem ascendência predominantemente africana.",
        "Prefiro não responder",
    ];

    [Fact]
    public void Profile_values_map_to_the_one_matching_option_and_never_guess()
    {
        Assert.Equal("Branca Tem traços de origem europeia.", SensitiveFields.DeclaredOption(Races, "white"));
        Assert.Equal("Não", SensitiveFields.DeclaredOption(["Sim", "Não"], "no"));
        Assert.Null(SensitiveFields.DeclaredOption(Genders, "male")); // cis ou trans: o perfil não diz
        Assert.Equal(Genders[0], SensitiveFields.DeclaredOption(Genders, Genders[0])); // a resposta salva do usuário
        Assert.Equal("Masculino", SensitiveFields.DeclaredOption(["Masculino", "Feminino"], "male"));
        Assert.Null(SensitiveFields.DeclaredOption(Races, "Prefer not to say"));
        Assert.Null(SensitiveFields.DeclaredOption([], "white"));
    }

    [Fact]
    public async Task Diversity_questions_use_the_profile_when_unique_and_ask_otherwise()
    {
        var asked = new List<string>();
        var answers = new ApplyAnswers((q, _) => { asked.Add(q); return Task.FromResult(("Male", "gemini/test")); }, [])
        {
            Declared = new Dictionary<string, string> { ["cfg:candidate_gender"] = "male", ["cfg:candidate_race"] = "white", ["cfg:candidate_pcd"] = "no" },
        };
        PageElement[] fields =
        [
            new("f0e32", "combobox", "Qual é a sua identidade de gênero? *", Required: true, Options: Genders),
            new("f0e34", "combobox", "Qual é a sua cor ou raça?", Required: true, Options: Races),
            new("f0e35", "combobox", "Deseja se candidatar para a vaga como pessoa com deficiência?", Required: true, Options: ["Sim", "Não"]),
        ];
        var (answered, open) = await answers.ResolveAsync(fields, "job", CancellationToken.None);
        Assert.Equal(["f0e34=Branca Tem traços de origem europeia.", "f0e35=Não"], answered.Select(a => $"{a.Action.Id}={a.Action.Value}"));
        Assert.All(answered, a => Assert.Equal("profile", a.Source));
        Assert.Equal("f0e32", Assert.Single(open).ElementId);
        Assert.Empty(asked);
    }

    [Fact]
    public void The_validator_never_writes_a_profile_value_into_a_diversity_field()
    {
        var page = new PageSnapshot("https://educbank.inhire.app/vagas/1", "", "", [new("f0e32", "combobox", "Qual é a sua identidade de gênero? *", Required: true)], []);
        var step = new AgentStep("form", [new ApplyAction("choose", "f0e32", "male", "cfg:candidate_gender")], "");
        var result = ActionValidator.Validate(step, page, [new CandidateFact("cfg:candidate_gender", "Gender (self-declared)", "male")], false);
        Assert.Empty(result.Ready);
        Assert.Single(result.ToAnswer);
    }
}

/// <summary>InHire (execução 85): o Turnstile abriu em janela depois de "Continuar inscrição" e a candidatura desistiu. Agora o captcha vai para o usuário na janela da automação.</summary>
public class CaptchaHandoffTests
{
    private static readonly string[] Turnstile = ["https://challenges.cloudflare.com/cdn-cgi/challenge-platform/h/b/turnstile/if/ov2/av0/rcv/x/light/normal/auto/"];

    private static (ApplyAgent Agent, FakeSession Session, List<string> Log, List<string> States) Build(bool canShow, int pollsUntilSolved)
    {
        var session = new FakeSession { CanShowWindow = canShow };
        var polls = 0;
        session.Custom = fake =>
        {
            if (fake.Windows.Contains(true) && ++polls > pollsUntilSolved)
                return new PageSnapshot("https://educbank.inhire.app/vagas/1", "Educbank", "Recebemos sua candidatura!", [], []);
            return new PageSnapshot("https://educbank.inhire.app/vagas/1", "Educbank", "Candidatar-se Confirme que você é humano Marque a caixa abaixo para continuar.",
                [new("f0e40", "button", "Continuar inscrição", Covered: true)], Turnstile);
        };
        var log = new List<string>();
        var states = new List<string>();
        Task<(System.Text.Json.Nodes.JsonObject, string)> Decide(string prompt, System.Text.Json.Nodes.JsonObject schema, CancellationToken ct) =>
            Task.FromResult((new System.Text.Json.Nodes.JsonObject { ["page_kind"] = "other", ["notes"] = "", ["actions"] = new System.Text.Json.Nodes.JsonArray() }, "gemini/test"));
        var agent = new ApplyAgent(session, Decide, new ApplyAnswers((_, _) => Task.FromResult(("", "gemini/test")), []), [], new System.Text.Json.Nodes.JsonObject(),
            new ApplyFiles(null, null), new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero, MaxSteps = 3, CaptchaPoll = TimeSpan.Zero, Settle = TimeSpan.Zero },
            log.Add, (state, _) => states.Add(state));
        return (agent, session, log, states);
    }

    [Fact]
    public async Task The_challenge_goes_to_the_user_in_the_automation_window_and_the_run_continues()
    {
        var (agent, session, log, states) = Build(canShow: true, pollsUntilSolved: 2);
        await agent.RunAsync(new ApplyJob(1972, 85, "Backend", "Educbank", "https://educbank.inhire.app/vagas/1", ""), default);
        Assert.Equal([true, false], session.Windows); // mostrou e escondeu de novo
        Assert.Contains(ApplyStates.NeedsCaptcha, states);
        Assert.Contains(log, l => l.StartsWith("Captcha resolvido por você"));
    }

    [Fact]
    public async Task Without_a_window_to_show_the_run_hands_over_as_before()
    {
        var (agent, session, log, _) = Build(canShow: false, pollsUntilSolved: 0);
        var outcome = await agent.RunAsync(new ApplyJob(1972, 85, "Backend", "Educbank", "https://educbank.inhire.app/vagas/1", ""), default);
        Assert.Equal(ApplyStates.Manual, outcome.State);
        Assert.Contains("captcha", outcome.Detail);
        Assert.Empty(session.Windows);
    }
}
