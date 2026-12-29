using System.Text.RegularExpressions;

namespace Odradek.Core.Collector;

/// <summary>
/// Idioma da vaga (pt/en). O Python usa o Lingua quando instalado; aqui vale o mesmo plano B por palavras comuns que o <c>app.py:69</c> já tem
/// (no banco atual ele concorda com a coluna <c>jobs.language</c> em ~98,5% das vagas).
/// </summary>
public static partial class LanguageDetector
{
    private static readonly string[] Portuguese = ["de", "para", "com", "uma", "não", "você", "experiência", "responsabilidades", "requisitos", "benefícios", "trabalho"];
    private static readonly string[] English = ["the", "and", "with", "for", "you", "experience", "responsibilities", "requirements", "benefits", "work", "team"];

    [GeneratedRegex(@"<[^>]+>")] private static partial Regex Tags();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"[^a-záàâãéêíóôõúüç ]")] private static partial Regex Other();

    private static int Count(string haystack, string needle)
    {
        var count = 0;
        for (var index = haystack.IndexOf(needle, StringComparison.Ordinal); index >= 0; index = haystack.IndexOf(needle, index + needle.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    // Palavras que o português e o inglês não usam (espanhol, francês, alemão, italiano) contra as que só o português usa: "de" e "para"
    // são de vários, e a vaga em espanhol saía como "pt".
    private static readonly string[] OtherWords =
    [
        "el", "la", "un", "los", "las", "y", "del", "con", "una", "más", "experiencia", "conocimientos", "buscamos", "nuestro", "nuestra", "trabajo",
        "le", "les", "des", "est", "vous", "nous", "avec", "pour", "une", "et",
        "und", "der", "mit", "für", "wir", "sie", "ist", "nicht",
        "il", "gli", "della", "che", "sono", "nostro", "esperienza",
    ];
    private static readonly string[] OnlyPortuguese = ["uma", "não", "você", "com", "em", "experiência", "ou", "ao", "dos", "das", "são", "mais", "benefícios", "conhecimento"];

    // Sem a lista de cada idioma (holandês saía como "pt" pelo "de"): um texto longo quase sem palavra que só o português ou só o inglês
    // usa é de outro idioma. "de", "para" e "team" ficam de fora por serem de vários. Anúncio em tópicos quase não tem essas palavras:
    // as com "ã"/"õ" (manutenção, informações) também contam para o português.
    private static readonly string[] EnglishEvidence = ["the", "and", "with", "for", "you", "experience", "responsibilities", "requirements", "benefits", "work"];
    private const int EnoughWords = 60;
    private const double MinEvidence = 0.03;

    [GeneratedRegex(@"\S*(://|@|\.com\b)\S*")] private static partial Regex Addresses();
    [GeneratedRegex(@"\p{L}+")] private static partial Regex Words();
    [GeneratedRegex(@"\p{L}*[ãõ]\p{L}*")] private static partial Regex Nasal();

    /// <summary>A vaga está num idioma que não é português nem inglês: o currículo que vai é o em inglês.</summary>
    public static bool IsOther(string? text)
    {
        var sample = Text.Take(Spaces().Replace(Tags().Replace(text ?? "", " "), " ").Trim(), 12000);
        sample = Addresses().Replace(sample.ToLowerInvariant(), " ");
        var normalized = " " + Regex.Replace(sample, @"[^\p{L}]+", "  ") + " ";
        int Total(string[] words) => words.Sum(word => Count(normalized, $" {word} "));
        var other = Total(OtherWords);
        if (other >= 5 && other > Total(OnlyPortuguese) && other > Total(English)) return true;
        var words = Words().Count(sample);
        return words >= EnoughWords && Total(OnlyPortuguese) + Total(EnglishEvidence) + Nasal().Count(sample) < words * MinEvidence;
    }

    public static (string Language, double Confidence) Detect(string? text)
    {
        var sample = Text.Take(Spaces().Replace(Tags().Replace(text ?? "", " "), " ").Trim(), 12000);
        if (sample.Length < 30) return ("unknown", 0.0);
        var normalized = " " + Other().Replace(sample.ToLowerInvariant(), " ") + " ";
        var pt = Portuguese.Sum(word => Count(normalized, $" {word} "));
        var en = English.Sum(word => Count(normalized, $" {word} "));
        var total = pt + en;
        if (total < 2 || pt == en) return ("unknown", 0.0);
        var best = Math.Max(pt, en);
        return (pt > en ? "pt" : "en", Math.Min(0.9, 0.55 + best / (double)(total + 2) * 0.4));
    }
}
