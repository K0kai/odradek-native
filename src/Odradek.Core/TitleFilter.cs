namespace Odradek.Core;

/// <summary>
/// Lista negra de títulos: vaga cujo título contém um dos termos configurados (<c>title_blocklist</c>) sai antes de qualquer chamada de IA.
/// Casa palavra ou frase inteira, sem acento e sem diferença de maiúsculas ("vendas" não casa "vendasoft").
/// </summary>
public static class TitleFilter
{
    public const string SettingKey = "title_blocklist";

    /// <summary>Termos da configuração (vírgula ou quebra de linha), já normalizados, sem repetição e sem vazios.</summary>
    public static IReadOnlyList<string> Terms(string? setting) =>
        (setting ?? "").Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .Select(Text.NormalizeText).Where(term => term.Length > 0).Distinct().ToList();

    /// <summary>O termo que casou com o título, ou "" quando nenhum casa.</summary>
    public static string BlockedTerm(string? title, string? setting) => BlockedTerm(title, Terms(setting));

    public static string BlockedTerm(string? title, IReadOnlyList<string> terms)
    {
        if (terms.Count == 0) return "";
        var padded = $" {Text.NormalizeText(title)} ";
        foreach (var term in terms)
            if (padded.Contains($" {term} ", StringComparison.Ordinal)) return term;
        return "";
    }

    /// <summary>Acrescenta termos novos à configuração, sem repetir os que já estão nela.</summary>
    public static string Append(string? setting, string added)
    {
        var current = (setting ?? "").Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
        var known = Terms(setting).ToHashSet();
        foreach (var piece in added.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim()))
            if (Text.NormalizeText(piece) is { Length: > 0 } normalized && known.Add(normalized)) current.Add(piece.ToLowerInvariant());
        return string.Join(", ", current);
    }
}
