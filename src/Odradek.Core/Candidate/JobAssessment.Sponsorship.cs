using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Odradek.Core.Candidate;

/// <summary>
/// Opção "aceitar vagas no exterior com patrocínio de visto" (só no app, não existe no Python). Desligada, o prompt, o schema e a decisão
/// são os de sempre. Ligada, a IA diz se a vaga OFERECE patrocínio, com citação; quando vale, o modelo de trabalho no exterior e a falta de
/// autorização de trabalho deixam de reprovar. Restrição explícita de candidatos, idioma e os demais bloqueios continuam.
/// </summary>
public static partial class JobAssessment
{
    public const string VisaSponsorshipKey = "geo_accept_visa_sponsorship";

    /// <summary>A opção faz parte da elegibilidade geográfica: com ela desligada, não vale.</summary>
    public static bool AcceptsVisaSponsorship(IReadOnlyDictionary<string, string> cfg) => GeoEnabled(cfg) && Cfg(cfg, VisaSponsorshipKey).Trim() == "1";

    // A citação tem de falar de visto: um "relocation package" sozinho não é patrocínio.
    [GeneratedRegex(@"sponsor|\bvisa|\bvisum|\bvisto|work permit|patroc", RegexOptions.IgnoreCase)]
    private static partial Regex SponsorshipTerm();

    // Negativa na mesma frase do termo. Na dúvida vale a negativa: a vaga segue pelas regras de sempre.
    [GeneratedRegex(@"(\b(no|not|unable|cannot|without|never|não|nao|sem)\b|n['’]t\b)[^.!?;\n]{0,60}?(sponsor|\bvisas?\b|\bvistos?\b|work permit|patroc)"
        + @"|(sponsor\w*|\bvisas?\b|\bvistos?\b|work permits?|patroc\w*)[^.!?;\n]{0,40}?(\b(not|unavailable|não|nao)\b|n['’]t\b)", RegexOptions.IgnoreCase)]
    private static partial Regex SponsorshipRefusal();

    private const string SponsorshipPrompt =
        "visa_sponsorship = offered ONLY if the posting explicitly says the employer offers or supports visa / work permit sponsorship for this role; "
        + "refused if it says it does not; otherwise unstated. A relocation package alone is not visa sponsorship. `visa_sponsorship_quote` = the whole "
        + "sentence, verbatim. The candidate accepts relocating for a job that offers sponsorship: having to move to or work on-site at the job's location "
        + "is then not by itself a `restricted` eligibility, and needing the offered visa is not `candidate_lacks`.";

    private const string SponsorshipSkepticRule =
        "\n- This posting offers visa sponsorship and the candidate accepts relocating: do not object about work authorization, visa, or having to move to or work on-site at the job's location.";

    /// <summary>A vaga está no exterior? Sem país citado, vaga em outro idioma é tratada como exterior.</summary>
    private static bool IsForeign(JsonObject stated, IReadOnlyDictionary<string, string> cfg, string language)
    {
        var homeCountry = CountryKey(InferCandidateCountry(cfg));
        var jobCountry = CountryKey(S(stated["job_country"]));
        if (jobCountry.Length > 0) return homeCountry.Length > 0 && jobCountry != homeCountry;
        return language is not ("" or "pt");
    }

    /// <summary>Vale para esta vaga: opção ligada, vaga no exterior, oferta citada e nenhuma negativa no anúncio.</summary>
    public static bool SponsorshipAccepted(JsonObject stated, AssessJob job, IReadOnlyDictionary<string, string> cfg, string language = "") =>
        AcceptsVisaSponsorship(cfg) && S(stated["visa_sponsorship"]) == "offered" && IsForeign(stated, cfg, language)
        && !SponsorshipRefusal().IsMatch(Core.Text.CleanJobHtml(job.Description));

    /// <summary>Exigência que a mudança com visto resolve (autorização ou local ainda não atendidos): não conta contra a nota.</summary>
    private static bool SolvedBySponsorship(JsonObject item) =>
        S(item["category"]) is "authorization" or "location" && S(item["status"]) is not ("met" or "transferable");
}
