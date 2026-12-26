namespace Odradek.Core.Apply;

/// <summary>
/// O "formulário" da Sólides (<c>perfil.vagas.solides.com.br/curriculo</c>) é o currículo salvo do candidato, reaproveitado em todas as vagas:
/// um valor errado fica gravado no perfil (vaga 3007: o nome da empresa foi para o resumo). Na candidatura ele é somente leitura. Só se escreve
/// o que é da vaga (nível das habilidades exigidas, pretensão salarial e tipo de contrato) e o app navega sem perguntar à IA.
/// </summary>
public static partial class SolidesResume
{
    // Os cliques permitidos: navegar entre etapas, abrir as seções e fechar janelas. O resto (lápis e lixeira de cada item, sem rótulo) não.
    [System.Text.RegularExpressions.GeneratedRegex(@"^(avancar|voltar|cancelar|fechar|close|sobre voce.*|suas experiencias.*|suas habilidades.*|outras informacoes.*|habilidades para a vaga|seus idiomas)$")]
    private static partial System.Text.RegularExpressions.Regex SafeButton();

    public static bool OnResume(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Host.Equals("perfil.vagas.solides.com.br", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.StartsWith("/curriculo", StringComparison.OrdinalIgnoreCase);

    public static bool JobField(PageElement element) =>
        SensitiveFields.IsSkillLevel(element) || SensitiveFields.IsSalary(element) || SensitiveFields.IsContractChoice(element)
        || SensitiveFields.IsPersonalTies(element.Label)
        || element.Kind == "checkbox" && ActionValidator.IsConsent(element.Label);

    /// <summary>Por que esta ação não pode ser feita no currículo salvo; <c>null</c> = pode.</summary>
    public static string? Refusal(string op, PageElement element)
    {
        const string Saved = "é do seu currículo salvo no site, que a candidatura não altera";
        if (op is "fill" or "choose" or "check" or "uncheck" or "upload") return JobField(element) ? null : Saved;
        if (op != "click") return null;
        if (element.Kind is "radio" or "checkbox" or "option" or "select") return JobField(element) ? null : Saved;
        var label = ActionValidator.Fold(element.Label).Trim();
        return SafeButton().IsMatch(label) || ActionValidator.LooksLikeSubmit(element.Label) ? null : "pode alterar o seu currículo salvo";
    }

    /// <summary>
    /// Campos do currículo que o próprio site recusou nesta etapa: só o usuário corrige, no site. "Obrigatório e vazio" não serve de sinal: o
    /// valor salvo chega depois da tela. Vazio de verdade, o "Avançar" faz o site marcar o erro.
    /// </summary>
    public static IReadOnlyList<PageElement> Missing(PageSnapshot page) => page.Elements.Where(e =>
        e.Kind is "text" or "textarea" or "select" or "combobox" or "radio" or "file" && !e.Disabled && !JobField(e)
        && e.Error.Length > 0).ToList();

    /// <summary>
    /// O passo desta etapa sem a IA: o único botão de envio, senão o único "Avançar". Com janela aberta ou botões que não se reconhece, <c>null</c>
    /// (a IA decide, ainda sem poder escrever no currículo).
    /// </summary>
    public static AgentStep? Step(PageSnapshot page)
    {
        if (!OnResume(page.Url) || page.Overlay.Length > 0) return null;
        var buttons = page.Elements.Where(e => e.Kind == "button" && !e.Disabled).ToList();
        var send = buttons.Where(e => ActionValidator.LooksLikeSubmit(e.Label)).ToList();
        var next = buttons.Where(e => ActionValidator.Fold(e.Label) is "avancar").ToList();
        var button = send.Count == 1 ? send[0] : send.Count == 0 && next.Count == 1 ? next[0] : null;
        if (button is null) return null;
        return new AgentStep("form", [new ApplyAction(send.Count == 1 ? "submit" : "click", button.Id)],
            "currículo salvo da Sólides: nada é alterado; seguindo pelo botão da etapa");
    }
}
