using System.Text.Json.Nodes;
using Dapper;
using Odradek.Core.Data;

namespace Odradek.Core.Candidate;

/// <summary>Documento de apoio ativo e já analisado.</summary>
public sealed record SupportDoc(long Id, string Title, JsonObject Profile, string Text);

/// <summary>
/// Leitura dos documentos de apoio e montagem do bloco de contexto do assistente e da carta. O documento inteiro nunca entra num
/// prompt de uso: só os fatos extraídos (com citação verificada), escolhidos pela relação com a pergunta ou a vaga e dentro de um teto.
/// </summary>
public static class SupportDocs
{
    /// <summary>Tetos, em caracteres, de cada parte do bloco extra.</summary>
    public sealed record Budget(int Total, int Caveats, int Stories, int MaxStories, int Items);

    public static readonly Budget AssistantBudget = new(Total: 4000, Caveats: 500, Stories: 1000, MaxStories: 3, Items: 2300);
    public static readonly Budget LetterBudget = new(Total: 3000, Caveats: 450, Stories: 700, MaxStories: 2, Items: 1600);

    private sealed class Row
    {
        public long Id { get; set; }
        public string Title { get; set; } = "";
        public string ProfileJson { get; set; } = "";
        public string ExtractedText { get; set; } = "";
    }

    /// <summary>Documentos marcados para uso pela IA que têm análise pronta, do mais antigo ao mais novo.</summary>
    public static List<SupportDoc> Load(Database db)
    {
        List<Row> rows;
        using (var connection = db.Open())
            rows = connection.Query<Row>("SELECT id, title, profile_json, extracted_text FROM support_docs WHERE enabled=1 AND profile_json != '' ORDER BY id").ToList();
        return rows.Select(r => (r, profile: ResumeProfile.ParseProfile(r.ProfileJson)))
            .Where(x => x.profile is not null)
            .Select(x => new SupportDoc(x.r.Id, x.r.Title, x.profile!, x.r.ExtractedText)).ToList();
    }

    private static string S(JsonNode? node) => Core.Text.PyStr(node);
    private static IEnumerable<JsonObject> Objects(JsonNode? node) => node is JsonArray array ? array.OfType<JsonObject>() : [];

    private static string StoryText(JsonObject story) =>
        $"- {S(story["title"])}: " + string.Join(" ", new[] { S(story["situation"]), S(story["action"]), S(story["result"]) }.Where(p => p.Length > 0));

    /// <summary>Linhas ordenadas pela relação com o texto, cabendo em <paramref name="maxChars"/>. Uma linha que não cabe é pulada.</summary>
    private static List<string> Fit(IEnumerable<string> lines, int maxChars, int maxLines)
    {
        var output = new List<string>();
        var used = 0;
        foreach (var line in lines)
        {
            if (output.Count >= maxLines) break;
            if (used + line.Length + 1 > maxChars) continue;
            output.Add(line);
            used += line.Length + 1;
        }
        return output;
    }

    /// <summary>
    /// Bloco com o que não está no currículo, filtrado por <paramref name="relevance"/> (pergunta ou vaga). Vazio quando não há extras.
    /// As ressalvas vêm primeiro, para o corte final nunca perdê-las.
    /// </summary>
    public static string ContextBlock(Database db, string relevance, Budget budget, string language = "pt")
    {
        var docs = Load(db);
        var merged = ResumeData.MergedProfile(db, language)?.Profile;
        var wanted = JobAssessment.RelevantTokens(relevance);
        int Score(string text) => JobAssessment.RelevantTokens(text).Count(wanted.Contains);
        var parts = new List<string>();

        var caveats = Fit(docs.SelectMany(d => Objects(d.Profile["do_not_claim"])).Select(c => $"- {S(c["text"])}").Distinct().OrderByDescending(Score),
            budget.Caveats, int.MaxValue);
        if (caveats.Count > 0) parts.Add("Never claim (hard rules from the candidate's own documents; never state these as done, true or delivered):\n" + string.Join("\n", caveats));

        // Histórias: se alguma tem relação com a pergunta, só as que têm; senão as primeiras, para perguntas comportamentais genéricas.
        var stories = docs.SelectMany(d => Objects(d.Profile["stories"])).Select(StoryText).Select(t => (Text: t, Score: Score(t))).OrderByDescending(t => t.Score).ToList();
        if (stories.Any(t => t.Score > 0)) stories = stories.Where(t => t.Score > 0).ToList();
        var chosen = Fit(stories.Select(t => t.Text), budget.Stories, budget.MaxStories);
        if (chosen.Count > 0) parts.Add("Real situations the candidate lived (use them for behavioural or experience questions; do not embellish):\n" + string.Join("\n", chosen));

        if (merged is not null && ResumeProfile.ExtraItemsText(merged, relevance, budget.Items) is { Length: > 0 } items)
            parts.Add("Additional verified experience (portfolio and supporting documents, not in the resume):\n" + items);

        return Core.Text.Take(string.Join("\n\n", parts), budget.Total);
    }
}
