using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Odradek.Core.Actions;

namespace Odradek.Core.Collector;

/// <summary>
/// Quadros de vagas só remotas, de acesso público e sem chave. Todos listam apenas trabalho remoto, então as vagas saem com
/// <c>SearchRemote = "1"</c>: sem isso a triagem leria um local solto ("Berlin", "Brazil") como vaga presencial. A região
/// que o quadro declara (só EUA, só Europa…) vai em <c>Location</c> para a elegibilidade geográfica poder barrá-la.
/// </summary>
public sealed partial class JobSources
{
    private const string Worldwide = "Worldwide";
    private const string DateFormat = "yyyy-MM-dd'T'HH:mm:sszzz";

    private static readonly string[] WeWorkRemotelyFeeds =
        ["remote-programming-jobs", "remote-full-stack-programming-jobs", "remote-back-end-programming-jobs", "remote-front-end-programming-jobs", "remote-devops-sysadmin-jobs"];

    [GeneratedRegex(@"\b(no|not|non)[\s-]+remote\b|\bon-?site\b|\bin[\s-]person\b|\bhybrid\b", RegexOptions.IgnoreCase)] private static partial Regex NotFullyRemote();
    [GeneratedRegex(@"\bremote\b", RegexOptions.IgnoreCase)] private static partial Regex RemoteWord();
    [GeneratedRegex(@"who is hiring", RegexOptions.IgnoreCase)] private static partial Regex HiringThread();

    private static CollectedJob RemoteJob(string source, string id, string title, string company, string location, string description, string url, string? posted) =>
        new(source, id, title, company, location, description, url, posted, SearchRemote: "1");

    /// <summary>Lugares de uma lista JSON ou de um texto separado por vírgulas, sem vazios nem espaços repetidos; vazio vira o <paramref name="fallback"/>.</summary>
    private static string Places(JsonNode? node, string fallback = Worldwide)
    {
        var parts = node switch
        {
            JsonArray array => array.Select(item => item is null ? "" : Text.PyStrRaw(item)),
            JsonValue => Text.PyStrRaw(node).Split(','),
            _ => [],
        };
        var joined = string.Join(", ", parts.Select(part => part.Trim()).Where(part => part.Length > 0));
        return joined.Length > 0 ? joined : fallback;
    }

    private static string? UnixDate(JsonNode? node) =>
        ApifyActors.PyInt(node) is { } seconds and > 0 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(seconds).ToString(DateFormat, CultureInfo.InvariantCulture) : null;

    private static string? RssDate(string? raw) =>
        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date.ToString(DateFormat, CultureInfo.InvariantCulture) : null;

    /// <summary>Himalayas: a API entrega 20 vagas por página; lê as 5 mais recentes (as páginas saem uma a uma, e uma falha tardia não perde as anteriores).</summary>
    public async IAsyncEnumerable<CollectedJob> Himalayas([EnumeratorCancellation] CancellationToken stop)
    {
        const int pageSize = 20, pages = 5;
        for (var page = 0; page < pages; page++)
        {
            var data = await client.FetchJsonAsync($"https://himalayas.app/jobs/api?limit={pageSize}&offset={page * pageSize}", ct: stop).ConfigureAwait(false) as JsonObject;
            var items = (data?["jobs"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            foreach (var item in items)
            {
                var (guid, link) = (Str(item, "guid"), Str(item, "applicationLink"));
                yield return RemoteJob("Himalayas", guid.Length > 0 ? guid : link, Str(item, "title"), Str(item, "companyName"), Places(item["locationRestrictions"]),
                    Str(item, "description"), link.Length > 0 ? link : guid, UnixDate(item["pubDate"]));
            }
            if (items.Count < pageSize) yield break;
        }
    }

    /// <summary>Jobicy, só a área de desenvolvimento (as palavras-chave do usuário filtram depois, como nas outras fontes).</summary>
    public async IAsyncEnumerable<CollectedJob> Jobicy([EnumeratorCancellation] CancellationToken stop)
    {
        var data = await client.FetchJsonAsync("https://jobicy.com/api/v2/remote-jobs?count=50&industry=dev", ct: stop).ConfigureAwait(false) as JsonObject;
        var jobs = new List<CollectedJob>();
        foreach (var item in (data?["jobs"] as JsonArray ?? []).OfType<JsonObject>())
            jobs.Add(RemoteJob("Jobicy", Str(item, "id"), Str(item, "jobTitle"), Str(item, "companyName"), Places(item["jobGeo"]),
                Str(item, "jobDescription"), Str(item, "url"), Posted(item, "pubDate")));
        foreach (var job in jobs) yield return job;
    }

    /// <summary>
    /// We Work Remotely (RSS por categoria; o título vem como "Empresa: Cargo"). Uma categoria fora do ar não derruba as outras:
    /// só falha se nenhuma responder.
    /// </summary>
    public async IAsyncEnumerable<CollectedJob> WeWorkRemotely([EnumeratorCancellation] CancellationToken stop)
    {
        var jobs = new List<CollectedJob>();
        var seen = new HashSet<string>();
        Exception? failure = null;
        var answered = 0;
        foreach (var feed in WeWorkRemotelyFeeds)
        {
            try
            {
                var raw = await client.FetchTextAsync($"https://weworkremotely.com/categories/{feed}.rss", timeoutSeconds: 40, ct: stop).ConfigureAwait(false);
                foreach (var job in ParseWeWorkRemotely(raw)) if (seen.Add(job.SourceId)) jobs.Add(job);
                answered++;
            }
            catch (Exception ex) when (ex is CollectorException && !stop.IsCancellationRequested) { failure = ex; }
        }
        if (answered == 0 && failure is not null) throw failure;
        foreach (var job in jobs) yield return job;
    }

    internal static List<CollectedJob> ParseWeWorkRemotely(string raw)
    {
        XDocument document;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(raw), settings);
            document = XDocument.Load(reader);
        }
        catch (XmlException ex) { throw CollectorException.Runtime($"Resposta inválida ({ex.Message})"); }
        var jobs = new List<CollectedJob>();
        foreach (var item in document.Descendants("item"))
        {
            string Field(string name) => item.Element(name)?.Value.Trim() ?? "";
            var (title, link) = (Field("title"), Field("link"));
            var split = title.IndexOf(": ", StringComparison.Ordinal);
            var (company, role) = split > 0 ? (title[..split].Trim(), title[(split + 2)..].Trim()) : ("", title);
            var region = Field("region");
            var guid = Field("guid");
            jobs.Add(RemoteJob("We Work Remotely", guid.Length > 0 ? guid : link, role, company, region.Length > 0 ? region : Worldwide, Field("description"), link, RssDate(Field("pubDate"))));
        }
        return jobs;
    }

    /// <summary>Working Nomads: o feed traz todas as áreas; fica só "Development". A API não dá id, então o endereço da vaga faz esse papel.</summary>
    public async IAsyncEnumerable<CollectedJob> WorkingNomads([EnumeratorCancellation] CancellationToken stop)
    {
        var data = await client.FetchJsonAsync("https://www.workingnomads.com/api/exposed_jobs/", ct: stop).ConfigureAwait(false);
        var jobs = new List<CollectedJob>();
        foreach (var item in (data as JsonArray ?? []).OfType<JsonObject>())
        {
            if (!string.Equals(Str(item, "category_name"), "Development", StringComparison.OrdinalIgnoreCase)) continue;
            var url = Str(item, "url");
            jobs.Add(RemoteJob("Working Nomads", url, Str(item, "title"), Str(item, "company_name"), Places(item["location"]), Str(item, "description"), url, Posted(item, "pub_date")));
        }
        foreach (var job in jobs) yield return job;
    }

    /// <summary>Arbeitnow (Europa): o feed mistura presencial e remoto; só as vagas marcadas <c>remote</c> entram, com a cidade entre parênteses.</summary>
    public async IAsyncEnumerable<CollectedJob> Arbeitnow([EnumeratorCancellation] CancellationToken stop)
    {
        var data = await client.FetchJsonAsync("https://www.arbeitnow.com/api/job-board-api", timeoutSeconds: 40, ct: stop).ConfigureAwait(false) as JsonObject;
        var jobs = new List<CollectedJob>();
        foreach (var item in (data?["data"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (!Text.Truthy(item["remote"])) continue;
            var place = Str(item, "location").Trim();
            jobs.Add(RemoteJob("Arbeitnow", Str(item, "slug"), Str(item, "title"), Str(item, "company_name"), place.Length > 0 ? $"Remote ({place})" : "Remote",
                Str(item, "description"), Str(item, "url"), UnixDate(item["created_at"])));
        }
        foreach (var job in jobs) yield return job;
    }

    /// <summary>
    /// "Ask HN: Who is hiring?" do mês: cada comentário de primeiro nível é uma vaga, com o cabeçalho "Empresa | Cargo | Local | …".
    /// Só entram os que declaram remoto nesse cabeçalho, sem "no remote", onsite, hybrid ou in person; o texto completo vai como descrição.
    /// </summary>
    public async IAsyncEnumerable<CollectedJob> HackerNewsHiring([EnumeratorCancellation] CancellationToken stop)
    {
        var search = await client.FetchJsonAsync("https://hn.algolia.com/api/v1/search_by_date?tags=story,author_whoishiring&query=who%20is%20hiring&hitsPerPage=10", ct: stop).ConfigureAwait(false) as JsonObject;
        var thread = (search?["hits"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(hit => HiringThread().IsMatch(Str(hit, "title")) && Str(hit, "objectID").Length > 0);
        if (thread is null) throw CollectorException.Runtime("Não achei a conversa \"Who is hiring?\" do mês.");
        var story = await client.FetchJsonAsync($"https://hn.algolia.com/api/v1/items/{Str(thread, "objectID")}", timeoutSeconds: 60, ct: stop).ConfigureAwait(false) as JsonObject;
        var jobs = new List<CollectedJob>();
        foreach (var comment in (story?["children"] as JsonArray ?? []).OfType<JsonObject>())
            if (ParseHiringComment(comment) is { } job) jobs.Add(job);
        foreach (var job in jobs) yield return job;
    }

    internal static CollectedJob? ParseHiringComment(JsonObject comment)
    {
        var html = Str(comment, "text");
        var id = Str(comment, "id");
        if (html.Length == 0 || id.Length == 0) return null;
        var firstBlock = Regex.Split(html, @"<p>|<br\s*/?>", RegexOptions.IgnoreCase)[0];
        var header = Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(firstBlock, "<[^>]+>", " ")), @"\s+", " ").Trim();
        // Vale só o que o cabeçalho garante: a vaga sai marcada como remota (o que dispensa a checagem de local), então "onsite", "hybrid" e "in person" ficam de fora.
        if (!RemoteWord().IsMatch(header) || NotFullyRemote().IsMatch(header)) return null;
        var parts = header.Split('|').Select(part => part.Trim()).Where(part => part.Length > 0).ToList();
        var company = parts.Count > 0 ? parts[0] : "";
        var location = parts.Skip(1).FirstOrDefault(part => RemoteWord().IsMatch(part)) ?? "Remote";
        var title = parts.Skip(1).FirstOrDefault(part => !RemoteWord().IsMatch(part)) ?? header;
        return RemoteJob("HN Who is hiring", id, Text.Take(title, 150), Text.Take(company, 100), Text.Take(location, 100), html, $"https://news.ycombinator.com/item?id={id}", Posted(comment, "created_at"));
    }
}
