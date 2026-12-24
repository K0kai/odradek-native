using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Odradek.Core.Candidate;

/// <summary>
/// Informações curtas que o usuário escreve em Configurações › Perfil (uma por linha): CNH, viagens, ferramentas. Valem na triagem como
/// evidência citável (ids F1, F2...), sem precisar estar no currículo nem em documento de apoio. O que a linha nega ("Não tenho CNH B")
/// nunca é evidência: senão o modelo citaria "CNH B" e a vaga contaria como atendida.
/// </summary>
public static partial class DeclaredFacts
{
    public const string Source = "fact";
    private const int MaxFacts = 60, MaxChars = 300;

    [GeneratedRegex(@"^(?!n[ãa]o (tenho |h[áa] )?(restri|problema|impedimento)|n[ãa]o me importo)(n[ãa]o|no|not|nunca|never)\b|^sem\b(?! (restri|problema|impedimento))|\b(n[ãa]o) (tenho(?! (restri|problema|impedimento))|possuo(?! (restri|impedimento))|sei|falo|estou|posso|conhe[çc]o)\b|\bI (do not|don't|am not|cannot|can't|have no)\b|[:=–—-]\s*(n[ãa]o|no|nenhum[a]?|none|nunca|never)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex Denial();

    public static bool Denies(string line) => Denial().IsMatch(line);

    /// <summary>As linhas dos dois campos (português e inglês): um fato vale para a vaga em qualquer idioma.</summary>
    public static List<string> Lines(IReadOnlyDictionary<string, string> cfg) =>
        new[] { "candidate_facts_pt", "candidate_facts_en" }
            .SelectMany(key => (cfg.GetValueOrDefault(key) ?? "").Split(['\n', ';'], StringSplitOptions.RemoveEmptyEntries))
            .Select(line => Text.Take(line.Trim().TrimStart('-', '*', '•').Trim(), MaxChars))
            .Where(line => line.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxFacts)
            .ToList();

    /// <summary>O perfil com os fatos afirmativos como evidência (cópia; o perfil guardado não muda, e editar o campo vale na hora).</summary>
    public static JsonObject AddTo(JsonObject profile, IReadOnlyDictionary<string, string> cfg)
    {
        var lines = Lines(cfg).Where(line => !Denies(line)).ToList();
        if (lines.Count == 0) return profile;
        var copy = (JsonObject)profile.DeepClone();
        copy["declared_facts"] = new JsonArray(lines.Select((line, i) =>
            (JsonNode)new JsonObject { ["id"] = $"F{i + 1}", ["text"] = line, ["quote"] = line, ["source"] = Source }).ToArray());
        return copy;
    }
}
