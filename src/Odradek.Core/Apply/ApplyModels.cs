using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Odradek.Core.Apply;

/// <summary>
/// Um controle visível da página, como o <c>snapshot.js</c> o descreve. <see cref="Id"/> é o <c>data-odr-id</c> gravado no elemento
/// (<c>f{quadro}e{n}</c>); grupos de rádio aparecem como um elemento só, com as opções.
/// </summary>
/// <param name="Prefix">Texto fixo desenhado colado ao campo, fora do valor dele ("www.linkedin.com/in/"): o que se digita vem depois dele.</param>
/// <param name="Covered">Outro elemento está por cima no ponto de clique (uma janela/sobreposição aberta): clicar nele não faz nada.</param>
public sealed record PageElement(
    string Id, string Kind, string Label, string Type = "", bool Required = false, string Value = "", IReadOnlyList<string>? Options = null,
    string Error = "", bool Checked = false, bool Disabled = false, bool Covered = false, string Placeholder = "", string Prefix = "")
{
    public IReadOnlyList<string> OptionList => Options ?? [];
}

/// <summary>O que o agente vê de uma página: endereço, título, texto visível e os controles de todos os quadros relevantes.</summary>
/// <param name="ChallengeSolved">A página já tem o token de um captcha resolvido (o quadro do reCAPTCHA continua visível, com o ✓ verde).</param>
/// <param name="Overlay">Título da janela/diálogo aberto sobre a página, se houver (a candidatura em etapas costuma ser um modal).</param>
public sealed record PageSnapshot(string Url, string Title, string Text, IReadOnlyList<PageElement> Elements, IReadOnlyList<string> FrameUrls, bool HasPasswordField = false,
    bool ChallengeSolved = false, string Overlay = "")
{
    /// <summary>Resumo estável da página: mesmo endereço, mesmos controles e mesmos valores. Três iguais seguidos = travou.</summary>
    public string Fingerprint()
    {
        var builder = new StringBuilder(Url.Split('#')[0]);
        foreach (var element in Elements) builder.Append('|').Append(element.Id).Append(':').Append(element.Label).Append('=').Append(element.Value).Append(element.Checked ? "*" : "").Append(element.Error);
        builder.Append('|').Append(Odradek.Core.Text.Take(Text, 1500));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))[..24];
    }

    public PageElement? Find(string id) => Elements.FirstOrDefault(e => e.Id == id);
}

/// <summary>Uma ação pedida pela IA (ou já resolvida pelo validador, com o valor que vai para a página).</summary>
/// <param name="Op">click, fill, choose, check, uncheck, upload, submit, answer, wait.</param>
/// <param name="Source">De onde veio o valor: <c>fact:&lt;id&gt;</c>, <c>answer:&lt;n&gt;</c>, <c>assistant</c>, <c>resume</c>, <c>cover_letter</c>.</param>
public sealed record ApplyAction(string Op, string Id = "", string Value = "", string Source = "", string Reason = "");

/// <summary>Pergunta do formulário que o perfil não responde: a execução para e espera a resposta do usuário.</summary>
/// <param name="Multiple">Várias opções podem ser marcadas (caixas de uma pergunta de múltipla escolha); a resposta as junta com "; ".</param>
public sealed record OpenQuestion(string ElementId, string Question, IReadOnlyList<string> Options, bool Required, bool Multiple = false);

/// <summary>Resposta da IA para um passo.</summary>
public sealed record AgentStep(string PageKind, IReadOnlyList<ApplyAction> Actions, string Notes, string LoginDomain = "");

/// <summary>Um fato do candidato que pode ir para um campo. <see cref="Id"/> é o que a IA cita; o valor nunca vem dela.</summary>
public sealed record CandidateFact(string Id, string Label, string Value);

/// <summary>Cookie vindo da extensão (formato do <c>chrome.cookies.Cookie</c>).</summary>
public sealed record BrowserCookie(string Name, string Value, string Domain, string Path, double? ExpirationDate, bool Secure, bool HttpOnly, string SameSite);

/// <summary>Resultado da execução de uma ação na página.</summary>
/// <param name="Offered">Escolha recusada: as opções que a lista mostrou, quando são a lista inteira (senão <c>null</c>).</param>
/// <param name="Html">Escolha recusada: a página com a lista ainda aberta, para corrigir a leitura.</param>
public sealed record ActionOutcome(bool Ok, string Detail = "", IReadOnlyList<string>? Offered = null, string Html = "");

/// <summary>Opções de abertura do navegador da candidatura.</summary>
/// <param name="Visible">Janela na tela (login feito pelo usuário no próprio navegador da automação); senão fica fora dela.</param>
public sealed record ApplyBrowserOptions(string ProfileDir, bool Headless, string? ExecutablePath = null, bool Visible = false);

/// <summary>Arquivos que a página pode pedir.</summary>
/// <param name="Tailored">O currículo é o desta vaga: só o arquivo com o mesmo nome serve, nunca outro do mesmo idioma.</param>
public sealed record ApplyFiles(string? ResumePath, string? CoverLetterPath, bool Tailored = false);

/// <summary>Uma parte clicável de um captcha, com o número desenhado na imagem.</summary>
public sealed record ChallengeMark(string Id, string Kind, string Label);

/// <summary>O captcha como a IA o vê: a imagem do quadro do desafio com os números, o texto de instrução e as marcas.</summary>
public sealed record ChallengeView(string Host, string Instruction, byte[] Png, IReadOnlyList<ChallengeMark> Marks);

/// <summary>Uma ação num captcha: clicar numa marca, clicar num ponto (0–1000 da imagem) ou digitar numa marca.</summary>
public sealed record ChallengeAction(string Op, string Mark = "", double X = 0, double Y = 0, string Text = "");

/// <summary>
/// Uma ação do resgate que só a sessão sabe fazer: <c>click_point</c> (X e Y de 0 a 1000 sobre a imagem), <c>type</c> (digita no campo em foco),
/// <c>press</c> (tecla em <see cref="Text"/>), <c>scroll</c> (<see cref="Text"/> = up/down) e <c>pick_option</c> (clica a opção visível com o texto de <see cref="Text"/>).
/// Cliques e escrita por id passam pelo <see cref="ApplyAction"/> de sempre.
/// </summary>
public sealed record RescueAction(string Op, double X = 0, double Y = 0, string Text = "");

/// <summary>Abre um navegador para as candidaturas (implementado com Playwright em <c>Odradek.Apply</c>; os testes usam um falso).</summary>
public interface IApplyBrowserFactory
{
    Task<IApplySession> OpenAsync(ApplyBrowserOptions options, CancellationToken ct);
}

/// <summary>Uma aba controlada pelo agente.</summary>
public interface IApplySession : IAsyncDisposable
{
    string CurrentUrl { get; }
    Task GotoAsync(string url, CancellationToken ct);
    Task<PageSnapshot> SnapshotAsync(CancellationToken ct);
    /// <summary>Roda o motor de preenchimento da extensão (<c>__odradekFill</c>) em todos os quadros; devolve quantos campos ele preencheu.</summary>
    Task<int> PrefillAsync(JsonObject message, CancellationToken ct);
    /// <summary>O campo lido continua na página (mesmo que remontado pelo site)?</summary>
    Task<bool> PresentAsync(string id, CancellationToken ct) => Task.FromResult(true);
    Task<ActionOutcome> ExecuteAsync(ApplyAction action, ApplyFiles files, CancellationToken ct);
    /// <summary>As opções de uma lista fechada (abre, lê e fecha); vazio quando ela só mostra opções depois de digitar.</summary>
    Task<IReadOnlyList<string>> OptionsAsync(string id, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
    Task<byte[]> ScreenshotAsync(CancellationToken ct);
    /// <summary>
    /// Põe a janela da automação na tela (true) ou a minimiza na barra de tarefas (false), para o usuário resolver um captcha nela. Devolve false
    /// quando não há janela para mostrar (navegador sem janela).
    /// </summary>
    Task<bool> ShowWindowAsync(bool visible, CancellationToken ct) => Task.FromResult(false);
    /// <summary>As opções de uma lista de múltipla escolha (todas, mesmo com busca); vazio quando o campo não é uma.</summary>
    Task<IReadOnlyList<string>> MultiOptionsAsync(string id, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
    /// <summary>O HTML da página e dos quadros, para diagnóstico de uma leitura errada; vazio quando a sessão não sabe dar.</summary>
    Task<string> PageHtmlAsync(CancellationToken ct) => Task.FromResult("");
    /// <summary>A parte visível da página (o que as coordenadas do resgate enxergam), não a página inteira.</summary>
    Task<byte[]> ViewportScreenshotAsync(CancellationToken ct) => ScreenshotAsync(ct);
    /// <summary>Executa uma ação do resgate (clique por ponto, digitar, tecla, rolagem, opção da lista aberta).</summary>
    Task<ActionOutcome> RescueActAsync(RescueAction action, CancellationToken ct) => Task.FromResult(new ActionOutcome(false, "o resgate não é suportado por esta sessão"));
    Task AddCookiesAsync(IReadOnlyList<BrowserCookie> cookies, CancellationToken ct);
    /// <summary>Nomes dos cookies que o navegador guarda agora para o domínio (para conferir se o site aceitou a sessão; nunca os valores).</summary>
    Task<IReadOnlyList<string>> CookieNamesAsync(string domain, CancellationToken ct);
    /// <summary>O captcha visível (o maior quadro de desafio), numerado para a IA; <c>null</c> quando não há.</summary>
    Task<ChallengeView?> CaptureChallengeAsync(CancellationToken ct);
    /// <summary>Executa uma ação no último captcha capturado.</summary>
    Task<ActionOutcome> ChallengeActAsync(ChallengeAction action, CancellationToken ct);
    /// <summary>Espera o usuário fechar a janela (login no navegador da automação), no máximo o prazo dado.</summary>
    Task WaitForCloseAsync(TimeSpan max, CancellationToken ct);
    /// <summary>Espera a página parar de carregar (navegação depois de um clique), no máximo o prazo dado.</summary>
    Task SettleAsync(TimeSpan max, CancellationToken ct);
}
