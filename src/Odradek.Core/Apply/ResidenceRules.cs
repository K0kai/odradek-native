using System.Text.RegularExpressions;

namespace Odradek.Core.Apply;

/// <summary>
/// Formulário que pergunta onde o candidato mora com uma lista em que o lugar dele não existe e sem opção de "outro": a vaga não é
/// para ele, e não há resposta verdadeira a dar. Só conclui o que dá para conferir sozinho: estados dos EUA e províncias do Canadá,
/// ou uma lista de países conhecidos. Na dúvida devolve false, e a pergunta segue o caminho normal.
/// </summary>
public static partial class ResidenceRules
{
    [GeneratedRegex(@"\b(reside|residing|residence|residency|do you( currently)? live|where do you( currently)? live|you( currently)? (live|are located|are based) in|em (que|qual) (estado|pa[íi]s|prov[íi]ncia) voc[êe] (mora|reside))\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex ResidenceQuestion();

    // "Moro em outro lugar", "nenhum destes", "fora dos EUA": há uma resposta verdadeira, a vaga não é descartada.
    [GeneratedRegex(@"\b(other|outside|none|not (listed|applicable|in|a)|elsewhere|international|n ?/ ?a|do not|don.t|outr[oa]s?|nenhum[a]?|fora|não|nao)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Elsewhere();

    private static readonly HashSet<string> UsAndCanada = new(
        ("alabama,alaska,arizona,arkansas,california,colorado,connecticut,delaware,district of columbia,florida,georgia,hawaii,idaho,illinois,indiana,"
        + "iowa,kansas,kentucky,louisiana,maine,maryland,massachusetts,michigan,minnesota,mississippi,missouri,montana,nebraska,nevada,new hampshire,"
        + "new jersey,new mexico,new york,north carolina,north dakota,ohio,oklahoma,oregon,pennsylvania,puerto rico,rhode island,south carolina,"
        + "south dakota,tennessee,texas,utah,vermont,virginia,washington,washington dc,west virginia,wisconsin,wyoming,alberta,british columbia,manitoba,"
        + "new brunswick,newfoundland,newfoundland and labrador,northwest territories,nova scotia,nunavut,ontario,prince edward island,quebec,"
        + "saskatchewan,yukon").Split(','), StringComparer.Ordinal);

    public static bool AsksResidence(string label) => ResidenceQuestion().IsMatch(label);

    /// <summary>A lista não tem onde o candidato mora, nem como dizer isso.</summary>
    public static bool ExcludesCandidate(IReadOnlyList<string> options, string candidateCountry)
    {
        var home = Geo.CountryCode(candidateCountry);
        if (home.Length == 0 || options.Count < 2 || options.Any(o => Elsewhere().IsMatch(o))) return false;
        var folded = options.Select(o => Text.NormalizeText(o).Trim()).Where(o => o.Length > 0).ToList();
        if (folded.Any(o => Geo.CountryCode(o) == home)) return false;
        var regions = folded.Count(UsAndCanada.Contains);
        if (regions >= 5 && regions >= folded.Count * 0.9) return home is not ("US" or "CA");
        return folded.All(o => Geo.CountryCode(o).Length > 0);
    }
}
