using System.Text.RegularExpressions;

namespace Odradek.Core.Apply;

/// <summary>
/// Currículos que o site guarda entre candidaturas (o LinkedIn mostra os já enviados como cartões de escolha no passo "Currículo").
/// Enviar o arquivo de novo a cada vaga enche a lista do site; o agente escolhe o cartão do idioma certo e só envia quando ele não existe.
/// O idioma vem do nome do arquivo preparado para a vaga (<c>CV_Ana_PT.pdf</c> / <c>CV_Ana_EN.pdf</c>).
/// </summary>
public static partial class StoredResumes
{
    [GeneratedRegex(@"[^\s/\\]+\.(pdf|docx?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DocumentName();

    [GeneratedRegex(@"(?<![a-z0-9])(pt|en)(?![a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex LanguageToken();

    [GeneratedRegex(@"(show|mostrar|exibir|ver|see)\b.*\b(more|mais)\b.*(resum|curr[ií]cul)|(more|mais)\s+(resum|curr[ií]cul)", RegexOptions.IgnoreCase)]
    private static partial Regex ShowMoreLabel();

    /// <summary>O site guarda os currículos enviados e oferece escolher um deles (por enquanto só o LinkedIn).</summary>
    public static bool Applies(string url) => PageDetectors.RegistrableDomain(url) == "linkedin.com";

    /// <summary>O grupo de escolha cujas opções são nomes de documento: os currículos guardados no site.</summary>
    public static PageElement? Cards(PageSnapshot page) => page.Elements.FirstOrDefault(e => e.Kind == "radio" && e.OptionList.Count > 0
        && e.OptionList.All(o => DocumentName().IsMatch(o)));

    /// <summary>O campo de envio do currículo (não o da carta).</summary>
    public static IEnumerable<PageElement> UploadFields(PageSnapshot page) =>
        page.Elements.Where(e => e.Kind == "file" && ActionValidator.UploadSlot(e.Label, "resume") == "resume");

    /// <summary>O botão que abre o resto da lista recolhida ("Show 2 more resumes", "Mostrar mais currículos").</summary>
    public static PageElement? ShowMore(PageSnapshot page) => page.Elements.FirstOrDefault(e => e.Kind is "button" or "link" && !e.Disabled
        && ShowMoreLabel().IsMatch(e.Label));

    /// <summary>Idioma do arquivo (<c>pt</c>/<c>en</c>) pelo sufixo do nome; vazio quando o nome não diz.</summary>
    public static string Language(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var tokens = LanguageToken().Matches(stem);
        return tokens.Count == 0 ? "" : tokens[^1].Value.ToLowerInvariant();
    }

    /// <summary>
    /// A opção do grupo que é o currículo desta vaga: o mesmo nome de arquivo; sem ele, um documento do mesmo idioma pelo nome.
    /// <c>null</c> quando nenhum serve (o arquivo é enviado uma vez e passa a ser um cartão).
    /// </summary>
    public static string? Pick(PageElement cards, string resumePath)
    {
        var wanted = Path.GetFileName(resumePath);
        var exact = cards.OptionList.FirstOrDefault(o => DocumentName().Matches(o).Any(m => m.Value.Equals(wanted, StringComparison.OrdinalIgnoreCase)));
        if (exact is not null) return exact;
        var language = Language(wanted);
        if (language.Length == 0) return null;
        return cards.OptionList.FirstOrDefault(o => DocumentName().Match(o) is { Success: true } m && Language(m.Value) == language);
    }

    /// <summary>A opção já está marcada na página.</summary>
    public static bool Selected(PageElement cards, string option) =>
        cards.Value.Length > 0 && ActionValidator.Fold(cards.Value) == ActionValidator.Fold(option);
}
