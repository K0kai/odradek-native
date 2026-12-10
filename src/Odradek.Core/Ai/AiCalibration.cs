using System.Text.Json.Nodes;

namespace Odradek.Core.Ai;

/// <summary>
/// Regras extras que acompanham o pedido de triagem de um provedor que o próprio Odradek mediu como "fora de calibre" em relação ao Gemini (o provedor liga isso
/// com <see cref="AiProviderEntry.Calibrate"/>). Cada regra corrige um erro medido: o modelo lê "na dúvida, nice" ao pé da letra (marca como nice o que o Gemini marca
/// como obrigatório e a cobertura despenca), repete a lista de requisitos, divide traços comportamentais em vários itens, hesita em "partial" com a evidência na
/// frente dele e, na revisão cética, levanta objeções graves em excesso.
/// </summary>
internal static class AiCalibration
{
    public const string Assess =
        "Calibration for this audit:\n" +
        "- Every item under a requirements / qualifications / what we expect / what you bring / must-have heading is kind=must, unless the posting itself calls it " +
        "desirable, a plus, a differential, preferred or nice-to-have. Soft wording (\"experience with\", \"knowledge of\") does not make it nice.\n" +
        "- List each requirement exactly once, even if the posting repeats it (summary, duties and requirements sections). Merge generic behavioural traits into ONE soft_skill requirement.\n" +
        "- When the profile lists the technology, tool or skill a requirement names, answer met (never partial). A higher education level or longer experience satisfies a lower one asked.\n" +
        "- Do not hedge towards partial or unknown when evidence exists; use unmet only when the profile truly has nothing related. Every requirement and every responsibility needs its own entry in matches.\n\n";

    public const string Skeptic =
        "Calibration for this review:\n" +
        "- Object only when the cited evidence contradicts the requirement or is about a different thing altogether. Evidence that is short, indirect or a single bullet is NOT an objection.\n" +
        "- Use severity major only for a core requirement the evidence clearly does not cover; everything else is minor. Raise at most 3 objections, the strongest ones.\n\n";

    private const int MaxRequirements = 24, MaxObjections = 3, MinForPartialCheck = 5;
    private const double MaxPartialShare = 0.6;

    private static string Norm(JsonNode? text) => System.Text.RegularExpressions.Regex.Replace((text?.ToString() ?? "").ToLowerInvariant(), @"\W+", " ").Trim();

    /// <summary>
    /// Conserta o que dá para consertar sem outra chamada: na revisão cética sobram só as 3 objeções mais fortes (bloqueante, grave, leve), porque o modelo
    /// calibrado ainda levanta mais que o Gemini e cada grave tira 10% da cobertura.
    /// </summary>
    public static void Repair(JsonObject? schema, JsonObject reply)
    {
        if (For(schema) != Skeptic || reply["objections"] is not JsonArray objections || objections.Count <= MaxObjections) return;
        static int Rank(JsonNode? o) => o?["severity"]?.ToString() switch { "blocker" => 0, "major" => 1, _ => 2 };
        var keep = objections.Where(o => o is not null).Select((o, i) => (o, i)).OrderBy(x => Rank(x.o)).ThenBy(x => x.i).Take(MaxObjections).Select(x => x.o!.DeepClone()).ToList();
        objections.Clear();
        foreach (var item in keep) objections.Add(item);
    }

    /// <summary>
    /// Defeitos de formato que o Gemini quase não tem (medidos em 1.808 avaliações) e que o modelo calibrado ainda tem: lista com requisito repetido ou enorme e
    /// "partial" em mais de 60% dos itens. Devolve o motivo para a cadeia recusar a resposta e tentar de novo, ou nulo.
    /// </summary>
    public static string? OutputProblem(JsonObject? schema, JsonObject reply)
    {
        if (For(schema) != Assess || reply["requirements"] is not JsonArray requirements) return null;
        var texts = requirements.OfType<JsonObject>().Select(r => Norm(r["text"])).Where(t => t.Length > 0).ToList();
        if (texts.Count > MaxRequirements) return $"lista de {texts.Count} requisitos (um anúncio não tem tanto)";
        var repeated = texts.GroupBy(t => t).FirstOrDefault(g => g.Count() > 1);
        if (repeated is not null) return "requisito repetido na lista: " + Text.Take(repeated.Key, 60);
        var ids = requirements.OfType<JsonObject>().Select(r => r["id"]?.ToString() ?? "").ToHashSet();
        var matches = (reply["matches"] as JsonArray)?.OfType<JsonObject>().Where(m => ids.Contains(m["requirement_id"]?.ToString() ?? "")).ToList() ?? [];
        if (matches.Count >= MinForPartialCheck && matches.Count(m => m["status"]?.ToString() == "partial") > matches.Count * MaxPartialShare)
            return "mais de 60% dos requisitos marcados como parcial (o modelo está se protegendo em vez de julgar)";
        return null;
    }

    /// <summary>O texto da etapa que o schema pede (auditoria ou revisão cética); vazio para qualquer outra chamada.</summary>
    public static string For(JsonObject? schema)
    {
        var text = schema?.ToJsonString() ?? "";
        if (text.Contains("\"objections\"", StringComparison.Ordinal)) return Skeptic;
        return text.Contains("\"requirements\"", StringComparison.Ordinal) ? Assess : "";
    }
}
