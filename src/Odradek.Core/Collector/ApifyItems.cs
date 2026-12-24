using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Odradek.Core.Collector;

/// <summary>Vaga no formato comum das fontes (as chaves <c>_linkedin_filter_id</c> e <c>_search_remote</c> do Python viram campos).</summary>
public sealed record CollectedJob(string Source, string SourceId, string Title, string Company, string Location, string Description, string Url,
    string? PostedAt, string FilterId = "", string SearchRemote = "");

/// <summary>Detecção de vaga encerrada nos itens públicos do Apify (<c>jobs/worth_reverify.py</c>) e normalização para o formato comum (<c>app.py:1791-1977</c>).</summary>
public static partial class ApifyItems
{
    public const int LinkedInMaxAgeDays = 7;

    [GeneratedRegex(
        @"no\s+longer\s+accept\w*\s+(?:applications?|applicants?|candidates?)|" +
        @"no\s+longer\s+open|this\s+job\s+is\s+no\s+longer\s+available|" +
        @"job\s+has\s+been\s+filled|position\s+has\s+been\s+filled|" +
        @"(?:is\s+)?not\s+(?:currently\s+)?accepting\s+(?:applications?|applicants?|candidates?)|" +
        @"n[aã]o\s+aceita(?:mos)?\s+(?:mais\s+)?candidaturas|closed-job(?:__flavor)?|" +
        @"esta\s+vaga\s+n[aã]o\s+est[aá]\s+mais\s+aceitando|" +
        @"esta\s+vaga\s+n[aã]o\s+est[aá]\s+mais\s+dispon[ií]vel|" +
        @"vaga\s+(?:encerrada|expirada|indispon[ií]vel)|" +
        @"n[aã]o\s+est(?:[aá]|amos)\s+mais\s+aceitando\s+candidaturas|" +
        @"n[aã]o\s+estamos\s+mais\s+recebendo\s+candidaturas|" +
        @"\bcandidaturas?\s+encerradas?\b|inscri[cç][oõ]es?\s+encerradas?|" +
        @"application\s+deadline\s+has\s+passed|this\s+position\s+is\s+closed", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Inactive();

    [GeneratedRegex(@"^\d{4}/\d{2}/\d{2}(?:[ T]\d{2}:\d{2}(?::\d{2})?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex SlashDate();

    public static bool TextIndicatesClosed(string? text) => Inactive().IsMatch(text ?? "");

    private static readonly string[] ClosedFlags = ["closed", "isClosed", "jobClosed", "applicationsClosed", "isJobClosed", "expired", "isExpired"];
    private static readonly string[] ClosedBlobKeys =
    [
        "title", "position", "jobTitle", "displayTitle", "descriptionText", "descriptionHtml", "description", "jobDescription",
        "jobDescriptionHTML", "closedJobText", "jobStateMessage",
    ];

    private static string S(JsonNode? node) => node is null ? "" : Text.PyStr(node);

    /// <summary>Primeiro valor "verdadeiro" (no sentido do Python) entre as chaves.</summary>
    private static JsonNode? First(JsonObject item, params string[] keys)
    {
        foreach (var key in keys)
            if (Text.Truthy(item[key])) return item[key];
        return null;
    }

    public static bool IndicatesClosed(JsonObject item)
    {
        foreach (var key in ClosedFlags)
        {
            var value = item[key];
            if (value is JsonValue v && v.TryGetValue<bool>(out var flag) && flag) return true;
            if (value is not null && S(value).Trim().ToLowerInvariant() is "1" or "true" or "yes") return true;
        }
        var state = S(First(item, "jobState", "jobStatus", "listingStatus")).Trim().ToLowerInvariant();
        if (state is "closed" or "expired" or "inactive" or "filled" or "archived") return true;
        // Prazo de candidatura (validThrough; date_valid_through nos ATS da Fantastic.jobs) já passado; um dia de folga para o fuso que o actor não informa.
        foreach (var key in new[] { "validThrough", "date_valid_through" })
            if (item[key] is JsonValue deadline && deadline.TryGetValue<string>(out var until) && Clock.TryParse(until, out var limit) && limit < DateTime.UtcNow.AddDays(-1))
                return true;
        return TextIndicatesClosed(string.Join(' ', ClosedBlobKeys.Select(key => Text.Truthy(item[key]) ? S(item[key]) : "")));
    }

    /// <summary>URL aplicável de payloads LinkedIn/Indeed (inclui <c>viewJobLink</c> relativo).</summary>
    public static string ItemUrl(JsonObject item)
    {
        foreach (var key in new[] { "originalApplyUrl", "link", "url", "applyUrl", "jobUrl", "externalApplyLink", "viewJobLink", "jobLink" })
        {
            var url = Text.Truthy(item[key]) ? S(item[key]).Trim() : "";
            if (url.Length == 0) continue;
            if (url.StartsWith("http://", StringComparison.Ordinal) || url.StartsWith("https://", StringComparison.Ordinal)) return url;
            if (!url.StartsWith('/')) continue;
            var baseUrl = "";
            foreach (var hintKey in new[] { "companyOverviewLink", "companyUrl", "url", "link" })
            {
                var hint = Text.Truthy(item[hintKey]) ? S(item[hintKey]).Trim() : "";
                if ((hint.StartsWith("http://", StringComparison.Ordinal) || hint.StartsWith("https://", StringComparison.Ordinal))
                    && Uri.TryCreate(hint, UriKind.Absolute, out var parsed) && parsed.Host.Length > 0)
                {
                    baseUrl = $"{parsed.Scheme}://{parsed.Authority}";
                    break;
                }
            }
            if (baseUrl.Length == 0) baseUrl = "https://www.indeed.com"; // Indeed é o padrão quando só vem o caminho relativo
            return baseUrl.TrimEnd('/') + url;
        }
        return "";
    }

    private static bool IsNumber(JsonNode? node) => node is JsonValue v && !v.TryGetValue<string>(out _) && !v.TryGetValue<bool>(out _)
        && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    private static double NumberOf(JsonNode node) => double.Parse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>Idade em dias da postagem; aceita número (segundos ou milissegundos), ISO e textos relativos.</summary>
    public static double? PostedAgeDays(JsonNode? postedAt)
    {
        if (postedAt is null) return null;
        if (IsNumber(postedAt))
        {
            var ts = NumberOf(postedAt);
            if (ts > 10_000_000_000) ts /= 1000.0;
            try { return Math.Max(0.0, (DateTime.UtcNow - DateTime.UnixEpoch.AddSeconds(ts)).TotalSeconds / 86400.0); }
            catch (ArgumentOutOfRangeException) { return null; }
        }
        var raw = S(postedAt);
        return raw.Length == 0 ? null : Geo.PostedAgeDays(raw);
    }

    /// <summary>True se a vaga cabe na janela (ou se a data é desconhecida: não descartamos).</summary>
    public static bool WithinMaxAge(JsonNode? postedAt, int maxDays = LinkedInMaxAgeDays) => PostedAgeDays(postedAt) is not { } age || age <= maxDays;

    /// <summary>Converte os itens do actor; descarta vagas fechadas e, no LinkedIn, as mais antigas que a janela. LinkedIn sai ordenado (países com viés, mais recentes).</summary>
    public static List<CollectedJob> Normalize(IEnumerable<JsonNode?> items, string label, int maxAgeDays = LinkedInMaxAgeDays,
        IReadOnlyList<string>? preferredCountries = null, Action<string, string>? log = null)
    {
        var results = new List<(CollectedJob Job, double Age)>();
        var sourceName = label.Length > 0 ? $"Apify:{label}" : "Apify";
        var isLinkedIn = label.Contains("linkedin", StringComparison.OrdinalIgnoreCase);
        var skippedClosed = 0;
        foreach (var node in items)
        {
            if (node is not JsonObject item) continue;
            if (IndicatesClosed(item)) { skippedClosed++; continue; }
            var url = ItemUrl(item);
            var title = S(First(item, "title", "position", "positionName", "jobTitle", "displayTitle")).Trim();
            if (url.Length == 0 || title.Length == 0) continue;
            var description = S(First(item, "descriptionText", "descriptionHtml", "description", "jobDescription", "jobDescriptionHTML", "descriptionSnippet", "description_text", "description_html"));
            var companyNode = First(item, "companyName", "company", "companyDetails", "jobSourceName", "organization");
            var company = companyNode is JsonObject co ? S(First(co, "name", "display_name")) : S(companyNode);
            var locationNode = First(item, "formattedLocation", "location", "jobLocation");
            string location;
            if (locationNode is JsonObject lo)
            {
                location = lo["formatted"] is JsonObject formatted && Text.Truthy(lo["formatted"])
                    ? S(First(formatted, "long", "short") ?? First(lo, "fullAddress", "display_name", "name"))
                    : S(First(lo, "fullAddress", "display_name", "name"));
            }
            else location = S(locationNode);
            if (location.Length == 0) location = AtsLocation(item);
            if (location.Length == 0)
            {
                var city = S(First(item, "jobLocationCity", "city")).Trim();
                var state = S(First(item, "jobLocationState", "state")).Trim();
                location = string.Join(", ", new[] { city, state }.Where(p => p.Length > 0));
            }
            var postedNode = First(item, "postedAt", "publishedAt", "datePosted", "date", "pubDate", "date_posted");
            string? postedText;
            var ageNode = postedNode;
            if (IsNumber(postedNode) && NumberOf(postedNode!) > 10_000_000_000)
            {
                postedText = Clock.ToIso(DateTime.UnixEpoch.AddSeconds(Math.Floor(NumberOf(postedNode!) / 1000.0))); // Indeed manda pubDate em milissegundos
                ageNode = JsonValue.Create(postedText);
            }
            else if (postedNode is JsonValue slashed && slashed.TryGetValue<string>(out var slashText) && SlashDate().IsMatch(slashText) && Clock.TryParse(slashText.Replace('/', '-'), out var slashWhen))
            {
                postedText = Clock.ToIso(slashWhen); // "2026/02/19 03:00:00" (vagas do Brasil) vira ISO como as demais
                ageNode = JsonValue.Create(postedText);
            }
            else postedText = postedNode is null or JsonObject or JsonArray ? null : S(postedNode);
            var age = postedText is null ? null : PostedAgeDays(ageNode);
            if (isLinkedIn && age is { } a && a > maxAgeDays) continue; // teto duro de dias
            var sourceId = Text.Truthy(item["id"]) ? S(item["id"]) : Text.Truthy(item["jobId"]) ? S(item["jobId"]) : url;
            results.Add((new CollectedJob(sourceName, sourceId, title, company, location, description, url, postedText), age ?? 9999.0));
        }
        if (skippedClosed > 0)
            log?.Invoke("info", $"{(label.Length > 0 ? label : "Apify")}: {skippedClosed} vaga(s) descartada(s) no filtro (fechadas / sem candidaturas).");
        if (isLinkedIn && results.Count > 0)
        {
            var preferred = preferredCountries ?? [];
            // Prioriza países com viés e, dentro deles, o mais recente (o mesmo dia primeiro).
            return results.OrderBy(r => Geo.RecencyKey(r.Job.Location, null, preferred).Group).ThenBy(r => r.Age).ThenBy(r => r.Job.Title, StringComparer.Ordinal)
                .Select(r => r.Job).ToList();
        }
        return results.Select(r => r.Job).ToList();
    }

    private static string PlaceList(JsonNode? node)
    {
        var parts = node switch
        {
            JsonArray array => array.Select(S),
            JsonValue => S(node).Split(','),
            _ => [],
        };
        return string.Join(", ", parts.Select(part => part.Trim()).Where(part => part.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Local das vagas dos ATS da Fantastic.jobs (<c>locations_normalized</c>, lista "Cidade, Região, País"). Vaga remota sai como "Remote (restrição)":
    /// a região a que o trabalho remoto se limita (<c>ai_remote_location_normalized</c>) ou, sem ela, onde a empresa lista a vaga, para a elegibilidade
    /// geográfica barrar "só EUA". Remota sem lugar nenhum fica "Remote".
    /// </summary>
    internal static string AtsLocation(JsonObject item)
    {
        var places = PlaceList(item["locations_normalized"]);
        if (places.Length == 0) places = S(item["locations_alt"]).Trim();
        if (!Text.NormalizeText(S(item["ai_work_arrangement"])).StartsWith("remote", StringComparison.Ordinal)) return Text.Take(places, 200);
        var restriction = PlaceList(item["ai_remote_location_normalized"]);
        if (restriction.Length == 0) restriction = PlaceList(item["ai_remote_location"]);
        if (restriction.Length == 0) restriction = places;
        return restriction.Length == 0 ? "Remote" : Text.Take($"Remote ({restriction})", 200);
    }

    // Remoto dito no local, no título, nas etiquetas ou no campo de modelo ("100% Home Office", "Remoto", "% Remoto").
    [GeneratedRegex(@"home ?office|\bremot[oa]s?\b|\bremote\b|teletrabalho|trabalho a distancia|\banywhere\b", RegexOptions.CultureInvariant)]
    private static partial Regex RemoteWord();

    // Na descrição só frases que afirmam o modelo: "remoto" solto ali pode ser "não é remoto" ou "híbrido, com dias remotos".
    // O texto chega por NormalizeText (minúsculo, sem acento, pontuação vira espaço): "100% Home Office" é "100 home office".
    [GeneratedRegex(@"\b100 (?:remot[oa]|home ?office|online)\b|\b(?:trabalho|vaga|atuacao|modelo|modalidade|regime|formato)(?: de trabalho)? (?:100 )?(?:remot[oa]|home ?office)\b|\bhome ?office integral\b|\bfully remote\b|\bremote first\b", RegexOptions.CultureInvariant)]
    private static partial Regex RemoteStatement();

    /// <summary>A vaga diz que é remota? O campo de modelo explícito ("onsite", "hybrid") decide; sem ele, vale o texto.</summary>
    public static bool LooksRemote(JsonObject item)
    {
        var modality = Text.NormalizeText(S(item["workModality"] ?? item["workModel"] ?? item["jobType"]));
        if (modality is "remote" or "remoto") return true;
        if (modality is "onsite" or "hybrid" or "presencial" or "hibrido") return false;
        var tags = item["tags"] is JsonArray list ? string.Join(' ', list.Select(S)) : "";
        if (RemoteWord().IsMatch(Text.NormalizeText($"{modality} {S(item["location"])} {S(item["title"])} {tags}"))) return true;
        return RemoteStatement().IsMatch(Text.NormalizeText(S(First(item, "description", "descriptionSnippet"))));
    }

    /// <summary>
    /// Actors que ignoram o filtro de modelo/cidade (o brazil-jobs-scraper devolve presenciais de outros estados na busca "remote"): fica só o
    /// que bate com a busca. Busca remota → só vagas que dizem ser remotas; busca na cidade → vagas da cidade ou remotas. Itens sem título
    /// (o registro de diagnóstico) passam: a normalização já os ignora.
    /// </summary>
    public static (List<JsonNode?> Kept, int Dropped) KeepRequestedPlace(IReadOnlyList<JsonNode?> items, string modality, string city)
    {
        var wantedCity = Text.NormalizeText(city);
        if (modality != "remote" && wantedCity.Length == 0) return (items.ToList(), 0);
        bool Keep(JsonNode? node)
        {
            if (node is not JsonObject item || !Text.Truthy(First(item, "title", "position", "positionName", "jobTitle"))) return true;
            if (LooksRemote(item)) return true;
            if (modality == "remote") return false;
            var place = Text.NormalizeText($"{S(item["location"])} {S(item["city"])}");
            return $" {place} ".Contains($" {wantedCity} ", StringComparison.Ordinal);
        }
        var kept = items.Where(Keep).ToList();
        return (kept, items.Count - kept.Count);
    }

    /// <summary>Vagas da Índia e de título na lista negra saem antes de entrar na coleta (mesmas regras da triagem).</summary>
    public static (List<CollectedJob> Kept, int Dropped) DropExcludedRegion(List<CollectedJob> batch, string? titleBlocklist = null)
    {
        var terms = TitleFilter.Terms(titleBlocklist);
        var kept = batch.Where(job => RegionFilter.ExcludedReason(job.Location, job.Title, job.Description).Length == 0
            && TitleFilter.BlockedTerm(job.Title, terms).Length == 0).ToList();
        return (kept, batch.Count - kept.Count);
    }
}
