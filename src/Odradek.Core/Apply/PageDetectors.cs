using System.Text.RegularExpressions;

namespace Odradek.Core.Apply;

/// <summary>
/// Heurísticas que não dependem da IA: captcha, parede de login e página de confirmação. Elas decidem antes da IA (captcha e login
/// nunca são "resolvidos" pelo agente) e conferem o que a IA diz (envio só conta com a mensagem de sucesso na página).
/// </summary>
public static partial class PageDetectors
{
    // Quadros de desafio visíveis. O selo do reCAPTCHA invisível (size=invisible) aparece em muitos formulários e não pede nada.
    // O hCaptcha invisível põe size=invisible também no quadro do desafio (frame=challenge): esse conta, e só chega aqui quando está na tela.
    private static readonly string[] CaptchaFrames =
    [
        "google.com/recaptcha/api2/anchor", "google.com/recaptcha/api2/bframe", "google.com/recaptcha/enterprise/anchor",
        "google.com/recaptcha/enterprise/bframe", "recaptcha.net/recaptcha/", "hcaptcha.com/captcha", "newassets.hcaptcha.com",
        "challenges.cloudflare.com", "arkoselabs.com", "funcaptcha.com", "geo.captcha-delivery.com", "captcha.px-cdn.net",
    ];

    [GeneratedRegex(@"verify (that )?you are (a )?human|i'?m not a robot|n[ãa]o sou um rob[ôo]|verifique se voc[êe] [ée] humano|confirme que voc[êe] [ée] humano|complete the security check|press (&|and) hold|security verification|let'?s confirm you are human|checking (if the site connection is secure|your browser)",
        RegexOptions.IgnoreCase)]
    private static partial Regex CaptchaText();

    [GeneratedRegex(@"^(just a moment|um momento|attention required|access denied|verifica[çc][ãa]o de seguran[çc]a)", RegexOptions.IgnoreCase)]
    private static partial Regex CaptchaTitle();

    [GeneratedRegex(@"thank(s| you) for (your )?(appl(ying|ication)|submitting|your interest)|application (has been |was )?(received|submitted|sent|complete)|we('ve| have) received your application|your application (was|has been) (sent|submitted|received)|candidatura (foi )?(enviada|recebida|realizada|conclu[íi]da|registrada)|obrigad[oa] (por|pela) (se candidatar|sua candidatura|candidatura|seu interesse)|inscri[çc][ãa]o (foi )?(realizada|conclu[íi]da|enviada|confirmada)|recebemos (a )?sua candidatura|recebemos seu curr[íi]culo",
        RegexOptions.IgnoreCase)]
    private static partial Regex ConfirmationText();

    [GeneratedRegex(@"\b(log ?in|sign ?in|signin|entrar|acessar sua conta|fa[çc]a login|iniciar sess[ãa]o|create (an )?account|criar (uma )?conta|cadastre-se|sign up)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LoginText();

    [GeneratedRegex(@"/(login|signin|sign-in|log-in|auth|authwall|uas/login|account/login|entrar|session/new)(\b|/|\?|$)", RegexOptions.IgnoreCase)]
    private static partial Regex LoginUrl();

    // Jobbol deslogado: nenhum campo de senha (o acesso é por link no e-mail), só o aviso de que o e-mail já tem conta e que é preciso
    // entrar para enviar. As duas frases juntas: "já tem conta? entre" solto é convite, não bloqueio.
    [GeneratedRegex(@"(e-?mail|voc[êe]) j[áa] tem (uma )?conta(?![^.!]{0,60}\?)", RegexOptions.IgnoreCase)]
    private static partial Regex AccountExistsText();

    [GeneratedRegex(@"entr(e|ar) (na (sua )?conta )?para (se candidatar|enviar (a |sua )?candidatura)", RegexOptions.IgnoreCase)]
    private static partial Regex LoginToApplyText();

    [GeneratedRegex(@"\b(apply|candidat|inscrev|inscri[çc][ãa]o|aplicar|postular|easy apply)", RegexOptions.IgnoreCase)]
    private static partial Regex ApplyLabel();

    /// <summary>Botão ou link de candidatura visível (inclusive "no site da empresa"): a vaga tem candidatura online.</summary>
    public static PageElement? ApplyButton(PageSnapshot page) =>
        page.Elements.FirstOrDefault(e => e.Kind is "button" or "link" && !e.Disabled && e.Label.Length <= 80 && ApplyLabel().IsMatch(e.Label));

    /// <summary>O endereço é de um quadro de desafio que pede algo (o selo do reCAPTCHA invisível não conta).</summary>
    public static bool IsChallengeFrame(string url)
    {
        var lower = url.ToLowerInvariant();
        var silent = lower.Contains("size=invisible", StringComparison.Ordinal) && !lower.Contains("frame=challenge", StringComparison.Ordinal);
        return !silent && CaptchaFrames.Any(lower.Contains);
    }

    /// <summary>Há um desafio visível (captcha, Cloudflare, checkpoint do LinkedIn)? Devolve o motivo, ou vazio.</summary>
    public static string Captcha(PageSnapshot page)
    {
        if (page.ChallengeSolved) return ""; // resolvido: o widget fica na página, mas o site já tem o token
        if (page.FrameUrls.FirstOrDefault(IsChallengeFrame) is { } challenge) return $"desafio de verificação ({HostOf(challenge)})";
        if (page.Url.Contains("/checkpoint/", StringComparison.OrdinalIgnoreCase)) return "verificação de segurança do LinkedIn";
        if (CaptchaTitle().IsMatch(page.Title.Trim())) return $"verificação do site ({page.Title.Trim()})";
        if (CaptchaText().IsMatch(Text.Take(page.Text, 4000))) return "a página pede para confirmar que você é humano";
        return "";
    }

    /// <summary>
    /// Desafio que toma a página (Cloudflare "Just a moment", checkpoint do LinkedIn, grade de imagens aberta): impede qualquer passo e é tratado
    /// na hora. A caixinha embutida num formulário (reCAPTCHA, Turnstile, hCaptcha) não conta: ela só importa na hora de enviar esse formulário.
    /// </summary>
    public static bool CaptchaBlocksPage(PageSnapshot page)
    {
        if (page.ChallengeSolved) return false;
        if (page.Url.Contains("/checkpoint/", StringComparison.OrdinalIgnoreCase) || CaptchaTitle().IsMatch(page.Title.Trim())) return true;
        if (page.FrameUrls.Any(u => IsChallengeFrame(u) && (u.Contains("/bframe", StringComparison.OrdinalIgnoreCase) || u.Contains("hcaptcha.com/captcha/v1", StringComparison.OrdinalIgnoreCase) && u.Contains("frame=challenge", StringComparison.OrdinalIgnoreCase)))) return true;
        var asksHuman = CaptchaText().IsMatch(Text.Take(page.Text, 4000));
        if (asksHuman && page.Elements.Count(e => e.Kind is "text" or "textarea" or "select") == 0) return true;
        // Desafio aberto numa janela por cima de um formulário já começado (Turnstile em modal, como no InHire): os campos ficam cobertos
        // e nenhum passo anda. Pede uma janela aberta ou o texto de "confirme que é humano" na própria página, para que um banner de
        // cookies sobre um campo não transforme a caixinha embutida no formulário em bloqueio.
        return Captcha(page).Length > 0 && page.Elements.Any(e => e.Covered) && (asksHuman || page.Overlay.Length > 0);
    }

    [GeneratedRegex(@"/(vagas|jobs|careers|carreiras|trabalhe-conosco|oportunidades|job-openings|open-positions)(/|\?|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ListingUrl();

    [GeneratedRegex(@"vagas abertas|todas as vagas|nossas vagas|oportunidades abertas|open positions|job openings|current openings|all jobs|ver vagas", RegexOptions.IgnoreCase)]
    private static partial Regex ListingText();

    /// <summary>Página de lista de vagas/carreiras: muitos sites mandam para ela depois de receber a candidatura, sem mensagem.</summary>
    public static bool JobListing(PageSnapshot page) => ListingUrl().IsMatch(page.Url) || ListingText().IsMatch(Text.Take(page.Text, 3000)) || ListingText().IsMatch(page.Title);

    [GeneratedRegex(@"banco de talentos|talent (pool|network|community)|join (our|the) talent|cadastre-se (no|em) (nosso|o) banco", RegexOptions.IgnoreCase)]
    private static partial Regex TalentPoolText();

    /// <summary>Janela "Vaga afirmativa" (Sólides): continuar é declarar que se atende ao requisito. Só o usuário declara.</summary>
    public static bool AffirmativeDeclaration(PageSnapshot page) => ActionValidator.Fold(page.Overlay).Contains("vaga afirmativa", StringComparison.Ordinal);

    /// <summary>
    /// Importação de currículo opcional na Sólides: o arquivo enviado substitui experiências e formações já cadastradas (vaga 2764:
    /// as formações ficaram sem o ano e a página abriu "Deseja importar um novo arquivo?"). Não se envia.
    /// </summary>
    public static bool OptionalImport(string url, string label) => RegistrableDomain(url) == "jobicy.com" // o envio lá monta um perfil no Jobicy
        || RegistrableDomain(url) == "solides.com.br"
        && ActionValidator.Fold(label) is var text && text.Contains("importe", StringComparison.Ordinal) && text.Contains("opcional", StringComparison.Ordinal);

    /// <summary>
    /// Cadastro geral da empresa ("Cadastre-se no nosso banco de talentos"), não a candidatura da vaga: o formulário não cita a vaga
    /// (candidatura 160, PROAUTO: o link "Enviar currículo" do menu levou a ele e a execução ficou pronta para enviar).
    /// </summary>
    public static bool TalentPool(PageSnapshot page, string jobTitle)
    {
        if (!TalentPoolText().IsMatch(page.Title) && !TalentPoolText().IsMatch(Text.Take(page.Text, 1500))) return false;
        var key = Text.NormalizeText(jobTitle);
        return key.Length < 8 || !Text.NormalizeText(page.Title + " " + Text.Take(page.Text, 3000)).Contains(key[..Math.Min(key.Length, 30)], StringComparison.Ordinal);
    }

    [GeneratedRegex(@"sem (cadastro|login|conta|se cadastrar)|como convidado|guest|without (an )?(account|login|signing in)|continu(e|ar) sem|(enviar|anexar|carregar|subir|usar) (o |seu |meu )?(pr[óo]prio )?curr[íi]culo|upload (your |a )?(own )?(resume|cv)|use (my|your) (own )?(resume|cv)|apply with (your )?(resume|cv)|candidatura r[áa]pida|candidatar-se sem|candidatar-se manualmente|apply manually", RegexOptions.IgnoreCase)]
    private static partial Regex GuestLabel();

    /// <summary>Caminho sem login oferecido na própria página (enviar o próprio currículo, continuar sem conta): o login é opcional.</summary>
    public static PageElement? GuestOption(PageSnapshot page) =>
        page.Elements.FirstOrDefault(e => e.Kind is "button" or "link" && !e.Disabled && e.Label.Length <= 100 && GuestLabel().IsMatch(e.Label))
        ?? page.Elements.FirstOrDefault(e => e.Kind == "file");

    /// <summary>
    /// A página exige login (ou criação de conta) para continuar? Precisa de um campo de senha visível e de sinais de login, e de não haver
    /// outro caminho na página (enviar o próprio currículo, continuar sem conta).
    /// </summary>
    public static bool LoginWall(PageSnapshot page)
    {
        if (page.Url.Contains("linkedin.com/authwall", StringComparison.OrdinalIgnoreCase)) return true;
        // Antes da saída sem login: o formulário bloqueado continua mostrando o campo de anexar currículo.
        var shown = Text.Take(page.Text, 6000) + " " + string.Join(' ', page.Elements.Select(e => e.Error).Where(e => e.Length > 0).Distinct());
        if (AccountExistsText().IsMatch(shown) && LoginToApplyText().IsMatch(shown)) return true;
        if (!page.HasPasswordField || GuestOption(page) is not null) return false;
        return LoginUrl().IsMatch(page.Url) || LoginText().IsMatch(page.Title) || LoginText().IsMatch(Text.Take(page.Text, 3000))
            || page.Elements.Any(e => e.Kind == "button" && LoginText().IsMatch(e.Label));
    }

    /// <summary>Botão ou link que envia a candidatura, ainda na tela e clicável. Numa confirmação de verdade ele não existe mais.</summary>
    public static PageElement? SubmitButton(PageSnapshot page) =>
        page.Elements.FirstOrDefault(e => e.Kind is "button" or "link" && !e.Disabled && e.Label.Length <= 80 && ActionValidator.LooksLikeSubmit(e.Label));

    [GeneratedRegex(@"(?<!\b(for|by|when|after|before|upon|por|ao) )\b((sending|submitting) (your |the |my )?application|enviando (a |sua |a sua )?candidatura)[^.!?…\n]{0,60}(\.{3}|…)|keep this (page|window|tab) open|do(n'?t| not) close (this|the) (page|window|tab)|n[ãa]o feche (est[ae]|a) (p[áa]gina|janela|aba|guia)", RegexOptions.IgnoreCase)]
    private static partial Regex SendingText();

    [GeneratedRegex(@"^\W*(sending|submitting|enviando)\s*(\.{2,}|…)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SendingLabel();

    /// <summary>O envio ainda está em andamento ("Sending…", "keep this page open"): fechar a janela agora pode perder a candidatura (vaga 3024).</summary>
    public static bool Sending(PageSnapshot page) =>
        // Com erro de campo na tela o envio foi recusado, não está em andamento.
        page.Elements.All(e => e.Error.Length == 0)
        && (SendingText().IsMatch(Text.Take(page.Text, 6000)) || page.Elements.Any(e => e.Kind == "button" && SendingLabel().IsMatch(e.Label)));

    /// <summary>
    /// A página mostra a mensagem de candidatura enviada, sem mais campo obrigatório para preencher e sem o botão de envio na tela
    /// (a revisão do Indeed, por exemplo, diz "enviar sua candidatura" e traz frases de privacidade que parecem confirmação).
    /// </summary>
    public static bool Confirmation(PageSnapshot page)
    {
        if (!ConfirmationText().IsMatch(Text.Take(page.Text, 6000)) && !ConfirmationText().IsMatch(page.Title)) return false;
        if (page.Elements.Any(e => e.Required && e.Kind is "text" or "textarea" or "select" && e.Value.Trim().Length == 0)) return false;
        return SubmitButton(page) is null;
    }

    [GeneratedRegex(@"/jobs/view/(?:[^/?#]*-)?(\d{6,})(?:[/?#]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex LinkedInJobPath();

    [GeneratedRegex(@"[?&]currentJobId=(\d{6,})", RegexOptions.IgnoreCase)]
    private static partial Regex LinkedInCurrentJob();

    /// <summary>
    /// A página da vaga que o LinkedIn mostra logado. As vagas chegam pela página pública (<c>br.linkedin.com/jobs/view/titulo-123</c>),
    /// que fica sempre deslogada: a sessão (<c>li_at</c>) é só de <c>www.linkedin.com</c>. Outros endereços voltam iguais.
    /// </summary>
    public static string CanonicalJobUrl(string url)
    {
        var host = HostOf(url);
        if (host != "linkedin.com" && !host.EndsWith(".linkedin.com", StringComparison.Ordinal)) return url;
        var match = LinkedInJobPath().Match(url);
        if (!match.Success) match = LinkedInCurrentJob().Match(url);
        return match.Success ? $"https://www.linkedin.com/jobs/view/{match.Groups[1].Value}/" : url;
    }

    /// <summary>Cookies que indicam sessão aberta em sites conhecidos (para dizer se o site aceitou a sessão copiada).</summary>
    public static IReadOnlyList<string> SessionCookies(string domain) => domain switch
    {
        "linkedin.com" => ["li_at"],
        "indeed.com" => ["SHOE", "PPID"],
        _ => [],
    };

    /// <summary>
    /// Cookies que <b>nunca</b> podem ser copiados para o navegador da automação: são o token de sessão do próprio site.
    /// Um token de sessão usado por dois navegadores ao mesmo tempo é invalidado pelo site — o LinkedIn invalida o <c>li_at</c> —
    /// e o login cai no navegador do usuário (era o que acontecia a cada candidatura). Nesses sites a sessão é feita uma vez no
    /// navegador da automação, que guarda a dele no perfil <c>apply-browser</c>.
    /// </summary>
    public static IReadOnlyList<string> NeverCopy(string domain) => domain switch
    {
        "linkedin.com" => ["li_at", "li_rm"],
        _ => [],
    };

    /// <summary>
    /// Cookies da Cloudflare que provam que <b>aquele</b> navegador passou no desafio (preso ao navegador e à rede que o resolveram): copiados para
    /// outro, não servem para nada, e quem os traz de fora pode cair em desafio de novo. Quem emite o próprio é o navegador da automação.
    /// </summary>
    public static bool ClientBound(string name) =>
        name.StartsWith("cf_clearance", StringComparison.OrdinalIgnoreCase) || name.StartsWith("__cf_bm", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("__cflb", StringComparison.OrdinalIgnoreCase) || name.StartsWith("__cfruid", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("cf_chl", StringComparison.OrdinalIgnoreCase);

    // Estatística, publicidade e consentimento: mudam o tempo todo e não dizem nada sobre estar logado.
    [GeneratedRegex(@"^(_ga|_gid|_gcl_|_gac_|_fbp$|_fbc$|_hj|_vwo|_vis_opt|ph_|__cf|cf_|__bat|_clck|_clsk|_uet|_pin_|_tt_|_scid|ajs_|amplitude|mp_|optimizely|utm_|__hs|hubspot|_dd_s|__stripe|_rdt_|__qca|OptanonConsent|OptanonAlertBoxClosed|CookieConsent|cookieconsent|euconsent)",
        RegexOptions.IgnoreCase)]
    private static partial Regex NonSessionCookie();

    /// <summary>O cookie pode ser de sessão (não é do desafio da Cloudflare nem de estatística/publicidade/consentimento).</summary>
    public static bool LooksLikeSession(string name) => !ClientBound(name) && !NonSessionCookie().IsMatch(name);

    /// <summary>Pode copiar este cookie do navegador do usuário para o navegador da automação?</summary>
    public static bool Copyable(string domain, string name) =>
        !NeverCopy(domain).Contains(name, StringComparer.OrdinalIgnoreCase) && !ClientBound(name);

    public static string HostOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host.ToLowerInvariant() : "";

    // Sufixos de dois níveis comuns nas vagas (o resto usa os dois últimos rótulos).
    private static readonly HashSet<string> SecondLevel =
    [
        "com.br", "net.br", "org.br", "gov.br", "co.uk", "org.uk", "ac.uk", "com.au", "net.au", "co.nz", "co.jp", "co.in", "com.mx", "com.ar",
        "com.co", "com.pe", "com.cl", "co.za", "com.sg", "com.hk", "com.tr", "com.pt", "co.il", "co.kr",
    ];

    [GeneratedRegex(@"\bvoc[êe] j[áa] se candidatou (a|para) (est[ea]|ess[ea]) (cargo|vaga|posi[çc][ãa]o)|\byou(['’]ve| have)? already applied (for|to) this (job|position|role)", RegexOptions.IgnoreCase)]
    private static partial Regex AlreadyAppliedText();

    /// <summary>A página é o aviso de que a candidatura já existe: a frase na tela e nenhum campo para preencher.</summary>
    public static bool AlreadyApplied(PageSnapshot page) =>
        AlreadyAppliedText().IsMatch(Text.Take(page.Text, 3000)) && !page.Elements.Any(e => e.Kind is "text" or "textarea" or "file" or "select" or "radio");

    /// <summary>Chave (<see cref="SiteKey"/>) de um site em que cada empresa exige conta própria: hoje, o Workday.</summary>
    public static bool PerCompanyAccount(string domain) => domain.EndsWith(".myworkdayjobs.com", StringComparison.Ordinal);

    /// <summary>Marca do aviso em que copiar a sessão não adiantou: a chegada de cookies novos não recomeça essa execução.</summary>
    public const string CopyUselessMark = "a sessão do seu navegador não serviu";

    public static string OwnAccountNotice(string domain) =>
        $"cada empresa no Workday tem conta própria e {CopyUselessMark}: entre ou crie a conta em {domain} pelo \"Entrar no navegador da automação\"";

    /// <summary>O domínio registrável de um endereço ("jobs.acme.com.br" → "acme.com.br"): é por ele que os cookies são pedidos à extensão.</summary>
    public static string SiteKey(string url)
    {
        // No Workday cada empresa (cada endereço) tem conta e sessão próprias: tratar todas como um site só acordava a Cadence com o login da RELX.
        var domain = RegistrableDomain(url);
        return domain == "myworkdayjobs.com" && HostOf(url) is { Length: > 0 } host ? host : domain;
    }

    [GeneratedRegex(@"myworkdayjobs\.com/.*?_(?<req>(?:JR|R|JREQ-)?-?\d{4,})(?:-\d{1,2})?(?=/|\?|$)", RegexOptions.IgnoreCase)]
    private static partial Regex WorkdayRequisition();

    /// <summary>Número da vaga no endereço do Workday (<c>…_R122009/apply</c>); vazio em outros sites.</summary>
    public static string Requisition(string url) => WorkdayRequisition().Match(url) is { Success: true } match ? match.Groups["req"].Value : "";

    public static string RegistrableDomain(string url)
    {
        var host = HostOf(url);
        if (host.Length == 0) host = url.Trim().ToLowerInvariant().TrimStart('.');
        var labels = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length <= 2) return host;
        var lastTwo = $"{labels[^2]}.{labels[^1]}";
        return SecondLevel.Contains(lastTwo) && labels.Length >= 3 ? $"{labels[^3]}.{lastTwo}" : lastTwo;
    }
}
