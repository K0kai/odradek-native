using System.Text.RegularExpressions;

namespace Odradek.Core.Apply;

/// <summary>
/// A porta do Jobicy até o site da empresa, sem IA: "Apply Now" → "Continue without an account" → verificação de segurança → "Continue"
/// (que abre o site da empresa em outra aba). Com a IA decidindo, ela clicava no "Apply for this job" do topo (só rola a página),
/// enviava o currículo ao perfil do próprio Jobicy e tomava a janela da verificação por login (vaga 3340).
/// </summary>
public static partial class JobicyGate
{
    public static bool OnPosting(PageSnapshot page) =>
        Uri.TryCreate(page.Url, UriKind.Absolute, out var uri) && PageDetectors.RegistrableDomain(page.Url) == "jobicy.com"
        && uri.AbsolutePath.StartsWith("/jobs/", StringComparison.OrdinalIgnoreCase);

    /// <summary>O botão que abre a janela, com nenhuma aberta.</summary>
    public static PageElement? Trigger(PageSnapshot page) => page.Overlay.Length > 0 ? null : Button(page, TriggerLabel());

    /// <summary>"Continue without an account": o outro caminho da janela pede o currículo para criar um perfil no Jobicy.</summary>
    public static PageElement? Guest(PageSnapshot page) => Button(page, GuestLabel());

    /// <summary>O "Continue" da verificação: desativado até o site aceitar a resposta dela. Nulo fora desse passo.</summary>
    public static PageElement? Continue(PageSnapshot page) => page.Overlay.Length == 0 ? null : Button(page, ContinueLabel());

    private static PageElement? Button(PageSnapshot page, Regex label) =>
        page.Elements.FirstOrDefault(e => e.Kind is "button" or "link" && !e.Covered && label.IsMatch(e.Label.Trim()));

    [GeneratedRegex(@"^apply now$", RegexOptions.IgnoreCase)]
    private static partial Regex TriggerLabel();

    [GeneratedRegex(@"^continue without an account$", RegexOptions.IgnoreCase)]
    private static partial Regex GuestLabel();

    [GeneratedRegex(@"^continue( ›| to the employer.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex ContinueLabel();
}
