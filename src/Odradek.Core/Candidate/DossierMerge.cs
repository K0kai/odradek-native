using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Odradek.Core.Candidate;

/// <summary>
/// Junta os dossiês dos currículos PT e EN sem repetir o que os dois dizem. O mais completo vai inteiro; do outro entra só o que
/// o primeiro não cobre. Um item "está coberto" quando os termos que não mudam de idioma (números, siglas, nomes de tecnologia, empresa e
/// projeto, palavras com maiúscula no meio da frase) aparecem no dossiê principal. Item só em prosa, sem termo desse tipo, é dado como coberto
/// apenas se o principal tem pelo menos tantos itens quanto o outro; sem essa garantia ele fica no resumo, porque perder fato é pior que repetir.
/// </summary>
public static partial class DossierMerge
{
    /// <param name="Primary">Dossiê do currículo mais completo, no formato de <see cref="ResumeAnalysis.ComposeDossier"/>.</param>
    /// <param name="Addendum">O que o outro currículo acrescenta; vazio quando não acrescenta nada.</param>
    public sealed record Result(string PrimaryLanguage, string Primary, string SecondaryLanguage, string Addendum);

    /// <summary>Listas; <c>Translatable</c> são as de texto que muda na tradução (formação, idiomas), em que um nome curto também só vale pela contagem.</summary>
    private static readonly (string Key, string Label, bool Translatable)[] Lists =
    [
        ("technical_skills", "Technical skills", false), ("tools", "Tools and platforms", false), ("soft_skills", "Soft skills", true), ("projects", "Projects", false),
        ("achievements", "Achievements", true), ("education", "Education", true), ("certifications", "Certifications", true), ("languages", "Languages", true), ("domains", "Domains", false),
    ];

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}.#+/\-]*")]
    private static partial Regex Token();

    [GeneratedRegex(@"(?<=[.!?])\s+")]
    private static partial Regex Sentence();

    private static string S(JsonNode? node) => Text.PyStr(node).Trim();

    private static IEnumerable<string> Items(JsonNode? node) =>
        node is JsonArray array ? array.Select(v => Text.PyStrRaw(v).Trim()).Where(v => v.Length > 0) : [];

    /// <summary>Termos que sobrevivem à tradução: com dígito, sigla, # + /, maiúscula no meio ou no meio da frase.</summary>
    internal static List<string> Anchors(string text)
    {
        var found = new List<string>();
        var index = 0;
        foreach (Match match in Token().Matches(text ?? ""))
        {
            var token = match.Value.TrimEnd('.', '-', '/');
            var position = index++;
            if (token.Length == 0) continue;
            var anchor = token.Any(char.IsDigit) || token.IndexOfAny(['#', '+', '/']) >= 0
                || (token.Length >= 2 && token.All(c => !char.IsLetter(c) || char.IsUpper(c)) && token.Any(char.IsLetter))
                || token.Skip(1).Any(char.IsUpper)
                || (position > 0 && char.IsUpper(token[0]));
            var norm = Text.NormalizeText(token);
            if (anchor && norm.Length > 0) found.Add(norm);
        }
        return found.Distinct().ToList();
    }

    private static string Haystack(string text) => " " + Text.NormalizeText(text) + " ";

    private static bool Covered(string text, string haystack, bool fallback, bool translatable = false)
    {
        var anchors = Anchors(text);
        if (anchors.Count > 0) return anchors.All(a => haystack.Contains(" " + a + " ", StringComparison.Ordinal));
        // Nome curto (uma habilidade, uma ferramenta) não muda na tradução: se não está no texto principal, falta. Só frase longa depende da contagem.
        return (translatable || text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 3) && fallback;
    }

    private static string RoleText(JsonObject role) =>
        string.Join(' ', new[] { S(role["role"]), S(role["employer"]) }.Concat(Items(role["responsibilities"])).Concat(Items(role["highlights"])));

    private static bool SameEmployer(JsonObject a, JsonObject b)
    {
        var (x, y) = (Text.NormalizeText(S(a["employer"])), Text.NormalizeText(S(b["employer"])));
        return x.Length > 0 && y.Length > 0 && (x == y || x.Contains(y, StringComparison.Ordinal) || y.Contains(x, StringComparison.Ordinal));
    }

    /// <summary>Escolhe o dossiê mais completo como principal e lista o que o outro acrescenta. Não faz nada de IA.</summary>
    public static Result Compose(JsonObject first, string firstLanguage, JsonObject second, string secondLanguage)
    {
        var (firstText, secondText) = (ResumeAnalysis.ComposeDossier(first, firstLanguage), ResumeAnalysis.ComposeDossier(second, secondLanguage));
        var swap = secondText.Length > firstText.Length;
        var (main, mainLanguage, mainText, other, otherLanguage) = swap ? (second, secondLanguage, secondText, first, firstLanguage) : (first, firstLanguage, firstText, second, secondLanguage);
        var haystack = Haystack(mainText);
        var parts = new List<string>();

        var mainRoles = (main["experience"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var roleLines = new List<string>();
        foreach (var role in (other["experience"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var match = mainRoles.FirstOrDefault(r => SameEmployer(r, role));
            if (match is null) { roleLines.Add(ResumeAnalysis.FormatExperienceItem(role)); continue; }
            var covered = Haystack(RoleText(match));
            var mainCount = Items(match["responsibilities"]).Count();
            var lines = Items(role["responsibilities"]).ToList();
            var missing = lines.Where(line => !Covered(line, covered, mainCount >= lines.Count)).ToList();
            if (missing.Count == 0) continue;
            var head = string.Join(" — ", new[] { S(role["role"]), S(role["employer"]) }.Where(p => p.Length > 0));
            roleLines.Add(head + "\n" + string.Join("\n", missing.Select(m => $"  - {Text.Take(m, 300)}")));
        }
        if (roleLines.Count > 0) parts.Add("Experience:\n- " + string.Join("\n- ", roleLines));

        foreach (var (key, label, translatable) in Lists)
        {
            var ours = Items(key == "technical_skills" && !Text.Truthy(other[key]) ? other["skills"] : other[key]).ToList();
            var theirs = Items(key == "technical_skills" && !Text.Truthy(main[key]) ? main["skills"] : main[key]).Count();
            var missing = ours.Where(item => !(item.Length <= 60 && haystack.Contains(" " + Text.NormalizeText(item) + " ", StringComparison.Ordinal)) && !Covered(item, haystack, theirs >= ours.Count, translatable)).ToList();
            if (missing.Count > 0) parts.Add($"{label}:\n- " + string.Join("\n- ", missing));
        }

        var notes = new[] { S(other["headline"]), S(other["professional_profile"]) }.SelectMany(block => Sentence().Split(block))
            .Where(sentence => sentence.Trim().Length > 0 && !Covered(sentence, haystack, true) && sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 3 || Anchors(sentence).Count > 0 && !Covered(sentence, haystack, true)).ToList();
        if (notes.Count > 0) parts.Add("Profile notes:\n" + string.Join(" ", notes));
        foreach (var (key, label) in new[] { ("work_authorization_notes", "Work authorization"), ("location_notes", "Location") })
            if (S(main[key]).Length == 0 && S(other[key]) is { Length: > 0 } note) parts.Add($"{label}: {note}");

        return new Result(mainLanguage, mainText, otherLanguage, string.Join("\n\n", parts));
    }
}
