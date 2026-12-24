using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Odradek.Core.Ai;

/// <summary>
/// Regras extras que acompanham o pedido de triagem de um provedor que o próprio Odradek mediu como "fora de calibre" em relação ao Gemini (o provedor liga isso
/// com <see cref="AiProviderEntry.Calibrate"/>). Cada regra corrige um erro medido: o modelo lê "na dúvida, nice" ao pé da letra (marca como nice o que o Gemini marca
/// como obrigatório e a cobertura despenca), repete a lista de requisitos, divide traços comportamentais em vários itens, hesita em "partial" com a evidência na
/// frente dele e, na revisão cética, levanta objeções graves em excesso.
/// <para>
/// Medido em 10/12/2026 nas vagas julgadas pelos dois (banco real, v2.2): o Gemini marca "transferable" em 39% dos itens e "partial" em 14%; o OpenRouter, 20% e 28%;
/// o Codex, 17% e 37%. Como "partial" vale 0,5 e "transferable" 0,75, só essa troca explica a maior parte da cobertura menor e das vagas boas descartadas.
/// </para>
/// </summary>
internal static partial class AiCalibration
{
    /// <summary>Rótulo que abre o texto da vaga no pedido de triagem; a correção da lista acha o texto por ele.</summary>
    public const string JobTextLabel = "JOB TEXT:";

    public const string Assess =
        "Calibration for this audit:\n" +
        "- Every item under a requirements / qualifications / what we expect / what you bring / must-have heading is kind=must, unless the posting itself calls it " +
        "desirable, a plus, a differential, preferred or nice-to-have. Soft wording (\"experience with\", \"knowledge of\") does not make it nice. Items under a " +
        "differentials / nice to have / bonus / \"para ir além\" heading are kind=nice.\n" +
        "- List each requirement exactly once, even if the posting repeats it (summary, duties and requirements sections). Merge generic behavioural traits " +
        "(communication, collaboration, analytical thinking, attention to detail, problem solving, proactivity) into ONE requirement with category soft_skill, never other.\n" +
        "- When the profile lists the technology, tool or skill a requirement names, answer met (never partial). A higher education level or longer experience satisfies a lower one asked.\n" +
        "- partial is for a requirement the profile covers in part (it asks SQL and NoSQL, the profile shows SQL). transferable is for the same kind of work done with a " +
        "neighbouring tool or in another context, explained in a one-sentence bridge. When the requirement names a specific framework or tool and the profile shows a " +
        "different one (Angular asked, React shown; Django asked, Laravel shown; Flutter asked, React Native shown), answer partial, not transferable.\n" +
        "- Responsibilities (J*): answer met when any role or project shows the candidate doing that kind of task, transferable when it shows a similar task.\n" +
        "- Do not hedge towards partial or unknown when evidence exists; use unmet only when the profile truly has nothing related. Every requirement and every responsibility needs its own entry in matches.\n\n";

    public const string Skeptic =
        "Calibration for this review:\n" +
        "- Object only when the cited evidence contradicts the requirement or is about a different thing altogether. Evidence that is short, indirect or a single bullet is NOT an objection.\n" +
        "- Use severity major only for a core requirement the evidence clearly does not cover; everything else is minor. Raise at most 3 objections, the strongest ones.\n\n";

    private const int MaxRequirements = 24, MaxObjections = 3, MinForPartialCheck = 5, MaxHeadingLength = 80;
    private const double MaxPartialShare = 0.6, SameRequirement = 0.8;

    private static string Norm(JsonNode? text) => Regex.Replace((text?.ToString() ?? "").ToLowerInvariant(), @"\W+", " ").Trim();

    // Cabeçalhos de seção do anúncio. "Nice" é conferido antes: "Nice to have skills" também tem "skills".
    [GeneratedRegex(@"diferencia(l|is)|desej[aá]ve(l|is)|nice[\s-]to[\s-]have|good[\s-]to[\s-]have|bonus|b[oô]nus|\bplus\b|preferred|preferenci|para ir al[eé]m|pontos? extras?|extra points|ganha pontos|seria (um )?(ótimo|otimo|legal)|would be (great|nice)|it'?s a plus|se voc[eê] tamb[eé]m|we'?d love", RegexOptions.IgnoreCase)]
    private static partial Regex NiceHeading();

    [GeneratedRegex(@"requisit|requirement|qualifica|o que (esperamos|buscamos|procuramos|voc[eê] precisa)|esperamos que|espera de voc[eê]|what (we expect|we'?re looking for|you(')?ll need|you need|you bring|we need)|you (have|bring|will need)|must[\s-]have|obrigat[oó]ri|imprescind[ií]ve|necess[aá]ri|who you are|about you|sobre voc[eê]|seu perfil|perfil (desejado|procurado|t[eé]cnico)|o que voc[eê] (traz|tem)|essential|required", RegexOptions.IgnoreCase)]
    private static partial Regex MustHeading();

    // Marca do próprio item: "Python (desejável)", "Kafka is a plus".
    // "preferencialmente" fica de fora: em "Graduação, preferencialmente em TI" ele qualifica a área, e o requisito continua obrigatório.
    [GeneratedRegex(@"desej[aá]ve(l|is)|diferencial|nice[\s-]to[\s-]have|is a plus|ser[aá] um plus|é um plus|a plus\b|\bpreferred\b|bonus", RegexOptions.IgnoreCase)]
    private static partial Regex NiceMark();

    [GeneratedRegex(@"communicat|comunica|collaborat|colabora|teamwork|team player|trabalho em equipe|trabalhar em equipe|attention to detail|aten[cç][aã]o (a|aos) detalhes|detail[\s-]oriented|analytical thinking|pensamento anal[ií]tico|racioc[ií]nio l[oó]gico|problem[\s-]solving|resolu[cç][aã]o de problemas|proactiv|proativ|curios|growth mindset|vontade de aprender|eager to learn|autonom|self[\s-]motivated|organiza[cç][aã]o|organized|adaptab|flexib|resili[eê]n|empat|ownership|senso de dono|protagonismo|creativ|criativ|interpersonal|interpessoa|relacionamento interpessoal|comprometimento|commitment|soft skills?|habilidades comportamentais|perfil colaborativo", RegexOptions.IgnoreCase)]
    private static partial Regex BehaviouralTrait();

    /// <summary>
    /// Conserta o que dá para consertar sem outra chamada (cada recusa gasta uma chamada de um plano gratuito que já vive no 429):
    /// <list type="bullet">
    /// <item>na revisão cética sobram só as 3 objeções mais fortes (bloqueante, grave, leve), porque o modelo calibrado ainda levanta mais que o Gemini e cada grave tira 10% da cobertura;</item>
    /// <item>na auditoria, a lista de requisitos sai como o Gemini a faria: sem repetidos, com os traços comportamentais num só item soft_skill e com obrigatório/desejável
    /// tirado da seção do anúncio onde o requisito está (o modelo calibrado marca como nice tudo o que fica em "O que esperamos de você", e o Gemini, como must).</item>
    /// </list>
    /// </summary>
    public static void Repair(JsonObject? schema, JsonObject reply, string prompt = "")
    {
        var stage = For(schema);
        if (stage == Skeptic)
        {
            if (reply["objections"] is not JsonArray objections || objections.Count <= MaxObjections) return;
            static int Rank(JsonNode? o) => o?["severity"]?.ToString() switch { "blocker" => 0, "major" => 1, _ => 2 };
            var keep = objections.Where(o => o is not null).Select((o, i) => (o, i)).OrderBy(x => Rank(x.o)).ThenBy(x => x.i).Take(MaxObjections).Select(x => x.o!.DeepClone()).ToList();
            objections.Clear();
            foreach (var item in keep) objections.Add(item);
            return;
        }
        if (stage != Assess || reply["requirements"] is not JsonArray requirements) return;
        var matches = reply["matches"] as JsonArray;
        MergeRepeated(requirements, matches);
        MergeTraits(requirements, matches);
        KindFromSection(requirements, JobText(prompt));
    }

    /// <summary>O texto da vaga dentro do pedido de triagem (depois de <see cref="JobTextLabel"/>), ou vazio.</summary>
    internal static string JobText(string prompt)
    {
        var at = prompt.LastIndexOf("\n" + JobTextLabel + "\n", StringComparison.Ordinal);
        return at < 0 ? "" : prompt[(at + JobTextLabel.Length + 2)..];
    }

    private static string Id(JsonNode? item) => item?["id"]?.ToString().Trim() ?? "";

    private static readonly string[] StatusRank = ["met", "transferable", "partial", "unknown", "unmet"];

    private static int Rank(JsonObject? match) => match?["status"]?.ToString() is { } s && Array.IndexOf(StatusRank, s) is >= 0 and var i ? i : StatusRank.Length;

    private static Dictionary<string, JsonObject> MatchesById(JsonArray? matches)
    {
        var byId = new Dictionary<string, JsonObject>();
        foreach (var match in matches?.OfType<JsonObject>() ?? []) byId.TryAdd(match["requirement_id"]?.ToString().Trim() ?? "", match);
        return byId;
    }

    /// <summary>Tira da lista os requisitos de <paramref name="gone"/> e as entradas deles em matches; o que fica herda a melhor avaliação do grupo.</summary>
    private static void Absorb(JsonArray requirements, JsonArray? matches, JsonObject keeper, IReadOnlyCollection<JsonObject> gone)
    {
        if (gone.Count == 0) return;
        var byId = MatchesById(matches);
        var keeperId = Id(keeper);
        var best = byId.GetValueOrDefault(keeperId);
        foreach (var item in gone)
            if (byId.GetValueOrDefault(Id(item)) is { } match && Rank(match) < Rank(best)) best = match;
        if (best is not null && matches is not null)
        {
            var replacement = (JsonObject)best.DeepClone();
            replacement["requirement_id"] = keeperId;
            if (byId.GetValueOrDefault(keeperId) is { } old) matches[matches.IndexOf(old)] = replacement;
            else matches.Add(replacement);
        }
        var goneIds = gone.Select(Id).ToHashSet();
        foreach (var item in gone) requirements.Remove(item);
        if (matches is not null)
            foreach (var match in matches.OfType<JsonObject>().Where(m => goneIds.Contains(m["requirement_id"]?.ToString().Trim() ?? "")).ToList()) matches.Remove(match);
    }

    private static HashSet<string> Words(JsonNode? text) => Norm(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 3 || w.Any(char.IsDigit) || w is "c" or "go" or "r").ToHashSet();

    /// <summary>O mesmo requisito duas vezes (texto igual ou quase: 80% das palavras em comum) vira um só.</summary>
    internal static void MergeRepeated(JsonArray requirements, JsonArray? matches)
    {
        var items = requirements.OfType<JsonObject>().ToList();
        var removed = new HashSet<JsonObject>();
        for (var i = 0; i < items.Count; i++)
        {
            if (removed.Contains(items[i])) continue;
            var a = Words(items[i]["text"]);
            var same = new List<JsonObject>();
            for (var j = i + 1; j < items.Count; j++)
            {
                if (removed.Contains(items[j])) continue;
                var b = Words(items[j]["text"]);
                var union = a.Union(b).Count();
                var equal = Norm(items[i]["text"]) == Norm(items[j]["text"]) && Norm(items[i]["text"]).Length > 0;
                if (equal || (union > 0 && a.Intersect(b).Count() >= SameRequirement * union)) same.Add(items[j]);
            }
            if (same.Count == 0) continue;
            if (same.Any(s => s["kind"]?.ToString() == "must")) items[i]["kind"] = "must";
            removed.UnionWith(same);
            Absorb(requirements, matches, items[i], same);
        }
    }

    /// <summary>Traços comportamentais (comunicação, atenção a detalhes, pensamento analítico...) em vários itens, ou como "other", viram um único soft_skill.</summary>
    internal static void MergeTraits(JsonArray requirements, JsonArray? matches)
    {
        var traits = requirements.OfType<JsonObject>().Where(r => r["category"]?.ToString() switch
        {
            "soft_skill" => true,
            "other" => BehaviouralTrait().IsMatch(r["text"]?.ToString() ?? "") && !(r["text"]?.ToString() ?? "").Any(char.IsDigit),
            _ => false,
        }).ToList();
        if (traits.Count == 0) return;
        var keeper = traits[0];
        keeper["category"] = "soft_skill";
        if (traits.Count == 1) return;
        if (traits.Any(t => t["kind"]?.ToString() == "must")) keeper["kind"] = "must";
        keeper["text"] = Text.Take(string.Join("; ", traits.Select(t => t["text"]?.ToString() ?? "").Where(t => t.Length > 0)), 300);
        Absorb(requirements, matches, keeper, traits.Skip(1).ToList());
    }

    /// <summary>
    /// Obrigatório ou desejável pela seção do anúncio: a linha onde está a citação do requisito, e o cabeçalho logo acima da lista dela. A marca do próprio item
    /// ("Python (desejável)") vale mais que o cabeçalho; sem cabeçalho reconhecido, fica o que o modelo disse.
    /// </summary>
    internal static void KindFromSection(JsonArray requirements, string jobText)
    {
        if (jobText.Length == 0) return;
        var lines = jobText.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var normalized = lines.Select(Text.NormalizeText).ToList();
        foreach (var item in requirements.OfType<JsonObject>())
        {
            if (item["category"]?.ToString() is "location" or "authorization" or "clearance") continue; // decididos por regra própria, não pela seção
            var quote = Text.NormalizeText(item["job_quote"]?.ToString());
            if (quote.Length < 4) continue;
            var at = normalized.FindIndex(l => l.Contains(quote, StringComparison.Ordinal));
            if (at < 0) continue;
            var heading = Heading(lines, at);
            if (heading is not null && NiceMark().IsMatch(lines[at])) { item["kind"] = "nice"; continue; } // item de lista: "Kafka será um plus"
            if (heading is null) continue;
            if (NiceHeading().IsMatch(heading)) item["kind"] = "nice";
            else if (MustHeading().IsMatch(heading)) item["kind"] = "must";
        }
    }

    private static bool IsListItem(string line) => line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("• ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal)
        || Regex.IsMatch(line, @"^\d{1,2}[.)]\s");

    /// <summary>O cabeçalho da lista que contém a linha <paramref name="at"/>: a primeira linha acima que não é item de lista, se for curta como um título.</summary>
    private static string? Heading(List<string> lines, int at)
    {
        if (!IsListItem(lines[at])) return null; // parágrafo corrido: não há seção para ler
        for (var i = at - 1; i >= 0; i--)
        {
            if (IsListItem(lines[i])) continue;
            return lines[i].Length <= MaxHeadingLength ? lines[i] : null;
        }
        return null;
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
