using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Odradek.Core.Candidate;

/// <summary>
/// Trava contra "restrita" marcada pela IA em restrição que inclui o candidato (só no app, não existe no Python). Vaga remota também pode ser
/// restrita ("só quem mora nos EUA", "profissionais de São Paulo"): essas continuam barradas. Só caem os três casos que o programa consegue
/// conferir sozinho.
/// </summary>
public static partial class JobAssessment
{
    [GeneratedRegex(@"\b(not|no longer|cannot|except|excluding|outside|nao|exceto|fora)\b")]
    private static partial Regex RestrictionNegation();

    [GeneratedRegex(@"\b(only|apenas|somente|exclusivamente)\b")]
    private static partial Regex RestrictionOnly();

    public const string RestrictionWarningKey = "geo_restriction_warning_only";

    // "Dá para trabalhar de quase qualquer lugar dentro do país da contratação": quem está noutro país fica de fora. A IA costuma ler
    // essa frase como se não dissesse nada sobre estrangeiros (vaga 1223, "Remote US").
    [GeneratedRegex(@"\b(anywhere|remotely|remote|from home)\b[^.!?\n]{0,60}\bwithin (the|your|their) country of (employment|hire)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WithinCountryOfEmployment();

    private const string RestrictionSkepticRule =
        "\n- The candidate chose to treat the posting's limits on where applicants may live as a warning only: do not object about the candidate's location or residency.";

    /// <summary>Opção "restrição por local só avisa". Faz parte da elegibilidade geográfica: com ela desligada, não vale.</summary>
    private static bool WarnsRestrictions(IReadOnlyDictionary<string, string> cfg) => GeoEnabled(cfg) && Cfg(cfg, RestrictionWarningKey).Trim() == "1";

    /// <summary>A vaga tem uma restrição que exclui o candidato e que, pela opção, só vira aviso.</summary>
    private static bool RestrictionIsWarning(JsonObject stated, AssessJob job, IReadOnlyDictionary<string, string> cfg) =>
        WarnsRestrictions(cfg) && S(stated["foreign_eligibility"]) == "restricted" && !RestrictionIncludesCandidate(stated, job, cfg);

    /// <summary>Exigência de local não atendida é a própria restrição: com o aviso, não conta contra a nota.</summary>
    private static bool SolvedByRestrictionWarning(JsonObject item) => S(item["category"]) == "location" && S(item["status"]) is not ("met" or "transferable");

    /// <summary>A revisão cética não pode reprovar pela restrição que virou aviso: sai a objeção sobre exigência de local ou sobre o mesmo trecho.</summary>
    private static void RemoveRestrictionObjections(List<JsonObject> objections, Verified verified)
    {
        var location = verified.Requirements.Where(SolvedByRestrictionWarning).Select(r => S(r["id"])).ToHashSet();
        var restriction = Core.Text.NormalizeText(S(verified.Stated["eligibility_quote"]));
        objections.RemoveAll(o =>
        {
            var quote = Core.Text.NormalizeText(S(o["job_quote"]));
            return location.Contains(S(o["requirement_id"]))
                || (quote.Length > 0 && restriction.Length > 0 && (quote.Contains(restriction, StringComparison.Ordinal) || restriction.Contains(quote, StringComparison.Ordinal)));
        });
    }

    private static bool RestrictionIncludesCandidate(JsonObject stated, AssessJob job, IReadOnlyDictionary<string, string> cfg)
    {
        var quote = Core.Text.NormalizeText(S(stated["eligibility_quote"]));
        var country = InferCandidateCountry(cfg).Trim();
        if (quote.Length == 0 || country.Length == 0 || RestrictionNegation().IsMatch(quote)) return false;

        // 1) o país inteiro do candidato: "applicants must be based in Brazil", "de qualquer lugar do Brasil"
        var names = string.Join("|", Geo.CountryNames(country).Append(CountryKey(country)).Distinct().Select(Regex.Escape));
        if (Regex.IsMatch(quote, $@"\b(based|located|reside|residing|residents?|living|live|anywhere|remotely|residir|resida|residentes|morar|moram|qualquer lugar)( (in|within|em|no|do|de))?( the)? ({names})$"))
            return true;

        // As outras duas valem só para vaga no país do candidato.
        var jobCountry = CountryKey(S(stated["job_country"]));
        if (jobCountry != CountryKey(country)) return false;

        // 2) o "trecho de restrição" é só o local da vaga ("Brasília, Federal District, Brazil"): não restringe nada; valem as regras de cidade
        if ($" {Core.Text.NormalizeText(job.Location)} ".Contains($" {quote} ", StringComparison.Ordinal) && !RestrictionOnly().IsMatch(quote)) return true;

        // 3) presencial ou híbrida na cidade do candidato ou na região metropolitana dela ("moradores das cidades vizinhas também são considerados")
        var area = AcceptedCities(cfg);
        var where = Core.Text.NormalizeText($"{job.Location} {S(stated["job_city"])}");
        return area.Count > 0 && S(stated["workplace"]) is "onsite" or "hybrid"
            && area.Any(place => where.Contains(place, StringComparison.Ordinal));
    }
}
