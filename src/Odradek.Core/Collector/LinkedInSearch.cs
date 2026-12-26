using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Odradek.Core.Candidate;

namespace Odradek.Core.Collector;

/// <summary>Um par (local, modelo de trabalho) das buscas do LinkedIn.</summary>
public sealed record ScopeItem(string Location, string FWt, string Label);

/// <summary>Uma execução planejada do Apify: o actor (já com a contagem do lote), o filtro de origem e as URLs de busca (LinkedIn).</summary>
public sealed record PlannedRun(JsonObject Actor, JsonObject? Filter, List<string>? Urls);

/// <summary>Buscas do LinkedIn e planejamento das execuções do Apify (porte de <c>app.py:1043-1788</c>).</summary>
public static partial class LinkedInSearch
{
    public static readonly HashSet<int> ExperienceCodes = [1, 2, 3, 4, 5, 6];
    public const int MaxAgeDefault = 7;
    public const int MinAgeSetting = 1;
    public const int MaxAgeSetting = 30;
    public const int FilterMaxKeywords = 2;
    public const int SearchMaxUrls = 8;
    public const int CustomActorMaxRuns = 6;
    public const int CustomActorMaxLocations = 3;
    private static readonly HashSet<string> RemoteLocationWords = ["remote", "remoto", "worldwide", "anywhere", "global", "home office"];

    private static string S(JsonNode? node) => Text.PyStr(node);
    private static string Cfg(IReadOnlyDictionary<string, string>? cfg, string key) => cfg is not null && cfg.TryGetValue(key, out var v) ? v : "";

    /// <summary>Equivale a <c>urllib.parse.quote_plus</c>: só letras, dígitos e <c>_.-~</c> ficam; espaço vira "+".</summary>
    public static string QuotePlus(string value)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value ?? ""))
        {
            var c = (char)b;
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '.' or '-' or '~') sb.Append(c);
            else if (c == ' ') sb.Append('+');
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary><c>terms()</c>: valores separados por vírgula, aparados e em minúsculas.</summary>
    public static List<string> Terms(string? value) =>
        (value ?? "").Split(',').Select(p => p.Trim().ToLowerInvariant()).Where(p => p.Length > 0).ToList();

    // ------------------------------------------------------------ janelas de publicação

    /// <summary>Janela máxima de publicação (dias), do slider do painel: 1 (24 h) a 30. Inválido volta ao padrão.</summary>
    public static int MaxAgeDays(IReadOnlyDictionary<string, string>? cfg)
    {
        var raw = Cfg(cfg, "linkedin_max_age_days");
        var days = raw.Length == 0 ? MaxAgeDefault : int.TryParse(raw.Trim(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : MaxAgeDefault;
        return Math.Max(MinAgeSetting, Math.Min(MaxAgeSetting, days));
    }

    /// <summary>Janelas em dias, sempre da mais recente para a mais antiga: 24 h, depois 7 dias, depois o teto.</summary>
    public static List<int> RecencyPhases(int maxDays)
    {
        maxDays = Math.Max(MinAgeSetting, Math.Min(MaxAgeSetting, maxDays));
        return new[] { 1, Math.Min(7, maxDays), maxDays }.Distinct().OrderBy(d => d).ToList();
    }

    public static string Tpr(int days) => $"r{days * 86400}";

    // ------------------------------------------------------------ países com viés

    public static List<(string Name, string City)> PreferredPlaces(IReadOnlyDictionary<string, string>? cfg) =>
        Geo.ParsePreferred(Cfg(cfg, "linkedin_preferred_countries")).Take(Geo.PreferredCountriesMax).ToList();

    public static List<string> PreferredCountries(IReadOnlyDictionary<string, string>? cfg) => PreferredPlaces(cfg).Select(p => p.Name).ToList();

    private static string MinKey(IEnumerable<string> names, string fallback)
    {
        var list = names.ToList();
        return list.Count == 0 ? fallback : list.Min(StringComparer.Ordinal)!;
    }

    public static bool WorldwideEnabled(IReadOnlyDictionary<string, string>? cfg) => Cfg(cfg, "linkedin_search_worldwide").Trim() == "1";

    /// <summary>Pares (local, modelo) das buscas, derivados do Perfil; a IA não escolhe local nem modelo. Países com viés primeiro.</summary>
    public static List<ScopeItem> SearchScope(IReadOnlyDictionary<string, string> cfg)
    {
        var enabled = JobAssessment.GeoEnabled(cfg);
        var remote = enabled ? "2" : "";
        var country = JobAssessment.InferCandidateCountry(cfg).Trim();
        var city = Cfg(cfg, "candidate_city").Trim();
        var places = PreferredPlaces(cfg);
        var pairs = new List<(string Location, string FWt)>();
        foreach (var (name, placeCity) in places) // países com viés antes de qualquer outro
        {
            pairs.Add((name, remote));
            // Quem aceita mudar com visto precisa também das presenciais de fora: país estrangeiro em qualquer modelo.
            if (JobAssessment.AcceptsVisaSponsorship(cfg) && !Geo.CountryNames(country).Overlaps(Geo.CountryNames(name))) pairs.Add((name, ""));
            if (enabled && placeCity.Length > 0) pairs.Add((placeCity, "")); // a cidade escolhida para este país, logo depois dele
        }
        if (enabled && city.Length > 0 && country.Length > 0
            && places.Any(p => p.City.Length == 0 && Geo.CountryNames(country).Overlaps(Geo.CountryNames(p.Name))))
            pairs.Add((city, "")); // o país de casa tem viés sem cidade própria: a sua cidade vem logo depois
        // "Worldwide" + remoto traz vagas abertas só a quem mora nos EUA e afins; só entra se o usuário ligar, ou se não houver mais nenhum local.
        if (WorldwideEnabled(cfg)) pairs.Add(("Worldwide", remote));
        if (country.Length > 0 && country.ToLowerInvariant() != "worldwide") pairs.Add((country, remote));
        if (enabled && city.Length > 0) pairs.Add((city, ""));
        if (pairs.Count == 0) pairs.Add(("Worldwide", remote));
        var scope = new List<ScopeItem>();
        var seen = new HashSet<(string, string)>();
        foreach (var (location, fWt) in pairs)
        {
            var key = (MinKey(Geo.CountryNames(location), location.ToLowerInvariant()), fWt); // "Brasil" e "Brazil" são a mesma busca
            if (!seen.Add(key)) continue;
            scope.Add(new ScopeItem(location, fWt, (fWt == "2" ? "Remoto — " : "Qualquer modelo — ") + location));
        }
        return scope;
    }

    // ------------------------------------------------------------ URLs de busca

    [GeneratedRegex(@"\b(de|desenvolvedor|desenvolvedora|analista|engenheiro|engenheira|programador|programadora|suporte|processos|dados|sistemas)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PortugueseKeyword();

    /// <summary>Fora do Brasil e de Portugal, o cargo em português não acha nada e gasta a cota: saem, se sobrar algum em outra língua.</summary>
    public static List<string> KeywordsFor(string location, IReadOnlyList<string> keywords)
    {
        if (!Geo.IsNonPortuguesePlace(location)) return [.. keywords];
        var foreign = keywords.Where(k => !PortugueseKeyword().IsMatch(k)).ToList();
        return foreign.Count > 0 ? foreign : [.. keywords];
    }

    /// <summary>
    /// Países, em inglês, dos locais preferidos fora do país do candidato, para os actors que buscam um país por vez (Indeed). Uma região
    /// vira alguns países dela. Vazio sem país preferido no exterior.
    /// </summary>
    public static List<string> AbroadCountries(IReadOnlyDictionary<string, string> cfg)
    {
        var home = Geo.CountryCode(JobAssessment.InferCandidateCountry(cfg));
        return PreferredPlaces(cfg).SelectMany(p => Geo.SearchCountries(p.Name)).Where(name => Geo.CountryCode(name) != home).Distinct().ToList();
    }

    /// <summary>Actor que recebe o país da busca em <c>{{country_code}}</c>: é o que dá para apontar para outro país.</summary>
    public static bool UsesCountryCode(JsonObject actor) =>
        actor["input_template"] is JsonObject or JsonArray && actor["input_template"]!.ToJsonString().Contains("{{country_code}}", StringComparison.Ordinal);

    /// <summary>
    /// Com locais no exterior, cada execução pede o total do actor (LinkedIn) ou um arredondamento para cima dele (custom), e as primeiras
    /// comeriam a cota inteira: o resto dos países, o seu e o filtro Secundário ficariam sem busca. Aqui o total do actor é repartido entre
    /// os filtros e, dentro de cada filtro e janela de publicação, entre as execuções na proporção das buscas de cada uma (no mínimo 1 vaga). No
    /// LinkedIn o limite da execução é do total dela: sem <c>limitPerSource</c> (<c>limit_per_source</c> aqui) a primeira URL do lote levaria tudo.
    /// </summary>
    public static List<PlannedRun> SpreadRunsOverPlaces(IReadOnlyList<PlannedRun> planned, IReadOnlyList<JsonObject> actors, IReadOnlyList<JsonObject> activeFilters, int mainShare)
    {
        string Window(PlannedRun run) => run.Urls is { Count: > 0 } urls && urls[0].Split("f_TPR=") is { Length: > 1 } parts ? parts[1].Split('&')[0] : "";
        (string, JsonObject?, string) Group(PlannedRun run) => (ActorKey(run.Actor), run.Filter, Window(run));
        int Weight(PlannedRun run) => run.Urls?.Count ?? 1;
        var sizes = planned.GroupBy(Group).ToDictionary(g => g.Key, g => g.Sum(Weight));
        return planned.Select(run =>
        {
            var key = ActorKey(run.Actor);
            if (run.Filter is null || actors.FirstOrDefault(a => ActorKey(a) == key) is not { } baseActor) return run;
            var index = activeFilters.ToList().FindIndex(f => ReferenceEquals(f, run.Filter));
            if (index < 0) return run;
            var budget = SplitApifyCount(ApifyClient.RunLimit(baseActor), activeFilters.Count, mainShare)[index];
            var count = Math.Max(1, budget * Weight(run) / sizes[Group(run)]);
            return run with { Actor = run.Urls is null ? Spread(run.Actor, ("count", count))
                : Spread(run.Actor, ("count", count), ("limit_per_source", Math.Max(1, count / Weight(run)))) };
        }).ToList();
    }

    /// <summary>Todas as combinações palavra-chave × escopo, da janela mais recente (24 h) até <paramref name="maxAgeDays"/>, sem repetir.</summary>
    public static List<string> BuildSearchUrls(JsonObject filter, IReadOnlyList<ScopeItem> scope, int maxAgeDays = MaxAgeDefault, bool englishAbroad = false)
    {
        var keywords = (filter["keywords"] as JsonArray ?? []).Select(S).Where(k => k.Trim().Length > 0).Take(FilterMaxKeywords).ToList();
        if (keywords.Count == 0 || scope.Count == 0) return [];
        var experience = (filter["experience_levels"] as JsonArray ?? []).Select(x => (int)JobAssessment.Number(x)).Where(ExperienceCodes.Contains).ToList();
        var fE = experience.Count > 0 ? string.Join("%2C", experience) : "";
        var ordered = new List<string>();
        foreach (var days in RecencyPhases(maxAgeDays)) // mais recente primeiro
            foreach (var item in scope) // dentro da janela, o escopo na ordem dada
                foreach (var keyword in englishAbroad ? KeywordsFor(item.Location, keywords) : keywords)
                {
                    var geoId = Geo.LinkedInGeoId(item.Location);
                    var geo = geoId.Length > 0 ? $"&geoId={geoId}" : "";
                    // sortBy=R (relevância): dentro de cada janela f_TPR o LinkedIn põe antes o que mais combina com a busca, não só o mais novo.
                    var url = $"https://www.linkedin.com/jobs/search/?keywords={QuotePlus(keyword)}&location={QuotePlus(item.Location)}{geo}&position=1&pageNum=0&f_TPR={Tpr(days)}&sortBy=R";
                    if (fE.Length > 0) url += $"&f_E={fE}";
                    if (item.FWt.Length > 0) url += $"&f_WT={item.FWt}";
                    ordered.Add(url);
                }
        return ordered.Distinct().ToList();
    }

    /// <summary>Principal sozinho: tudo. Principal + Secundário: fatia configurável (mínimo de 1 vaga cada).</summary>
    public static List<int> SplitApifyCount(int baseCount, int filterCount, int mainShare)
    {
        baseCount = Math.Max(1, baseCount);
        if (filterCount < 2) return Enumerable.Repeat(baseCount, filterCount).ToList();
        var share = Math.Max(50, Math.Min(95, mainShare));
        var main = Math.Max(1, (int)(baseCount * share / 100.0 + 0.5));
        return [main, Math.Max(1, baseCount - main)];
    }

    // ------------------------------------------------------------ actors custom

    /// <summary>
    /// Chave da quantidade de um actor: a posição dele na lista (<c>_slot</c>, posta pela coleta), senão o id. Assim o mesmo actor listado
    /// várias vezes (um por site, como os do Brasil) tem a sua própria fatia, como LinkedIn e Indeed.
    /// </summary>
    public static string ActorKey(JsonObject actor) => actor["_slot"] is { } slot ? "#" + S(slot) : S(actor["id"]);

    /// <summary>Actor com cidade e modelo de trabalho em campos separados ({{city}}/{{work_modality}}) em vez de um local livre.</summary>
    public static bool UsesCityAndModality(JsonObject actor)
    {
        var blob = actor["input_template"] is JsonObject or JsonArray ? actor["input_template"]!.ToJsonString() : "";
        return blob.Contains("{{city}}", StringComparison.Ordinal) || blob.Contains("{{work_modality}}", StringComparison.Ordinal);
    }

    /// <summary>
    /// Para esses actors (de um país só), a busca no país inteiro contém a remota e a da cidade: pagaria as mesmas vagas duas vezes e traria
    /// presenciais de outras cidades. O país só fica quando não há local remoto nem cidade.
    /// </summary>
    public static List<string> CityAndModalityLocations(IReadOnlyList<string> locations)
    {
        var specific = locations.Where(l => Geo.CountryCode(l).Length == 0).ToList();
        return specific.Count > 0 ? specific : locations.Take(1).ToList();
    }

    /// <summary>"remote", "remoto", "worldwide"… (o local da busca que não é lugar nenhum).</summary>
    public static bool IsRemoteLocation(string? location) => RemoteLocationWords.Contains(Text.NormalizeText(location));

    public static bool CustomActorUsesSearchPlaceholders(JsonObject actor)
    {
        var blob = actor["input_template"] is JsonObject or JsonArray ? actor["input_template"]!.ToJsonString() : "";
        return blob.Contains("{{keyword", StringComparison.Ordinal) || blob.Contains("{{location", StringComparison.Ordinal);
    }

    /// <summary>
    /// O modelo do actor usa o local da busca? Sem isso (os ATS da Fantastic.jobs, só vagas remotas), repetir a busca por local seria pagar a mesma
    /// consulta várias vezes: o planejador faz uma só por cargo.
    /// </summary>
    public static bool CustomActorUsesLocation(JsonObject actor)
    {
        var blob = actor["input_template"] is JsonObject or JsonArray ? actor["input_template"]!.ToJsonString() : "";
        return new[] { "{{location", "{{city}}", "{{work_modality}}", "{{country_code}}", "{{locations}}" }.Any(placeholder => blob.Contains(placeholder, StringComparison.Ordinal));
    }

    /// <summary>Locais das buscas custom: os do painel sem repetir sinônimos, sempre com "remote", o país e a cidade (no máximo 3).</summary>
    public static List<string> CustomSearchLocations(IReadOnlyDictionary<string, string> cfg)
    {
        var output = new List<string>();
        var seen = new HashSet<string>();
        void Add(string name)
        {
            name = name.Trim();
            var norm = Text.NormalizeText(name);
            if (norm.Length == 0) return;
            var key = RemoteLocationWords.Contains(norm) ? "remote" : MinKey(Geo.CountryNames(name), norm);
            if (seen.Add(key)) output.Add(name);
        }
        foreach (var name in Terms(Cfg(cfg, "locations"))) Add(name);
        Add("remote");
        Add(JobAssessment.InferCandidateCountry(cfg));
        Add(Cfg(cfg, "candidate_city"));
        return output.Take(CustomActorMaxLocations).ToList();
    }

    private static JsonObject Spread(JsonObject actor, params (string Key, JsonNode? Value)[] changes)
    {
        var copy = (JsonObject)actor.DeepClone();
        foreach (var (key, value) in changes) copy[key] = value;
        return copy;
    }

    /// <summary>Uma execução por (cargo do filtro × local). Primeiro o 1º cargo de cada filtro em todos os locais, depois as variantes, até o teto.</summary>
    public static List<PlannedRun> PlanCustomActorRuns(JsonObject actor, IReadOnlyList<JsonObject> active, IReadOnlyList<string> fallbackKeywords, IReadOnlyList<string> locations,
        int maxRuns = CustomActorMaxRuns, bool englishAbroad = false)
    {
        var pairs = new List<(JsonObject? Item, string Keyword, string Location)>();
        if (active.Count > 0)
        {
            var deepest = active.Max(item => (item["keywords"] as JsonArray)?.Count ?? 0);
            for (var index = 0; index < deepest; index++)
                foreach (var location in locations)
                    foreach (var item in active)
                    {
                        var keywords = (item["keywords"] as JsonArray ?? []).Select(S).ToList();
                        if (englishAbroad) keywords = KeywordsFor(location, keywords);
                        if (index < keywords.Count) pairs.Add((item, keywords[index], location));
                    }
        }
        else pairs = fallbackKeywords.Take(3).SelectMany(keyword => locations.Select(location => ((JsonObject?)null, keyword, location))).ToList();
        var runs = new List<(JsonObject? Item, string Keyword, string Location)>();
        var seen = new HashSet<(string, string)>();
        foreach (var (item, keyword, location) in pairs)
        {
            if (!seen.Add((keyword.ToLowerInvariant(), location.ToLowerInvariant()))) continue;
            runs.Add((item, keyword, location));
            if (runs.Count >= maxRuns) break;
        }
        var count = Text.Truthy(actor["count"]) ? (int)JobAssessment.Number(actor["count"]) : 25;
        var perRun = runs.Count <= 1 ? count : Math.Max(5, (count * 2 + runs.Count - 1) / runs.Count); // ~2x o count do actor no total
        var label = Text.Truthy(actor["label"]) ? S(actor["label"]) : S(actor["id"]);
        var planned = new List<PlannedRun>();
        foreach (var (item, keyword, location) in runs)
        {
            var context = new JsonObject { ["keyword"] = keyword, ["keyword0"] = keyword, ["location"] = location, ["location0"] = location };
            var name = item is not null ? $"{label}: {S(item["name"])} ({location})" : $"{label}: {keyword} ({location})";
            planned.Add(new PlannedRun(Spread(actor, ("count", perRun), ("label", name), ("_ctx", context)), item, null));
        }
        return planned;
    }

    /// <summary>
    /// Ajusta a quantidade das buscas dos actors custom ao painel: o total do actor é o seu count ("Vagas por busca"), repartido entre Principal e
    /// Secundário pela mesma fatia do LinkedIn e depois entre as execuções de cada filtro (no mínimo 1 vaga). O planejador acima mantém a regra
    /// antiga (~2x, mínimo 5 por execução); esta etapa é a que vale na coleta.
    /// </summary>
    public static List<PlannedRun> FitCustomRunsToLimit(IReadOnlyList<PlannedRun> planned, IReadOnlyList<JsonObject> actors, IReadOnlyList<JsonObject> activeFilters, int mainShare)
    {
        var fitted = new List<PlannedRun>();
        foreach (var run in planned)
        {
            var key = ActorKey(run.Actor);
            if (S(run.Actor["input_mode"]) == "linkedin_search" || run.Actor["_ctx"] is null || actors.FirstOrDefault(a => ActorKey(a) == key) is not { } baseActor)
            {
                fitted.Add(run);
                continue;
            }
            var total = Math.Max(1, ApifyClient.RunLimit(baseActor));
            var index = run.Filter is null ? -1 : activeFilters.ToList().FindIndex(f => ReferenceEquals(f, run.Filter));
            var budget = index >= 0 && activeFilters.Count > 0 ? SplitApifyCount(total, activeFilters.Count, mainShare)[index] : total;
            var peers = Math.Max(1, planned.Count(p => ActorKey(p.Actor) == key && ReferenceEquals(p.Filter, run.Filter)));
            fitted.Add(run with { Actor = Spread(run.Actor, ("count", Math.Max(1, (budget + peers - 1) / peers))) });
        }
        return fitted;
    }

    /// <summary>Intercala as execuções de cada actor (uma de cada por vez), mantendo a ordem interna de cada um.</summary>
    public static List<T> Interleave<T>(IReadOnlyList<List<T>> groups)
    {
        var merged = new List<T>();
        for (var position = 0; position < (groups.Count == 0 ? 0 : groups.Max(g => g.Count)); position++)
            foreach (var group in groups)
                if (position < group.Count) merged.Add(group[position]);
        return merged;
    }

    public sealed record UrlPart(List<string> Urls, int Count, bool Remote);

    /// <summary>Separa as URLs do lote em buscas com o filtro remoto do LinkedIn (f_WT=2) e as demais; o <paramref name="count"/> é repartido na proporção.</summary>
    public static List<UrlPart> SplitUrlsByWorkModel(List<string> batch, int count)
    {
        var remote = batch.Where(u => u.Contains("&f_WT=2", StringComparison.Ordinal)).ToList();
        var other = batch.Where(u => !u.Contains("&f_WT=2", StringComparison.Ordinal)).ToList();
        if (remote.Count == 0 || other.Count == 0) return [new UrlPart(batch, count, remote.Count > 0)];
        var first = count > 1 ? Math.Max(1, Math.Min(count - 1, (int)Text.PyRound((double)count * remote.Count / batch.Count, 0))) : 1;
        return [new UrlPart(remote, first, true), new UrlPart(other, Math.Max(1, count - first), false)];
    }

    // ------------------------------------------------------------ planejamento

    /// <summary>Divide a quantidade entre Principal e Secundário e prioriza os lotes do dia; os actors são intercalados.</summary>
    public static List<PlannedRun> PlanApifyRuns(IReadOnlyList<JsonObject> actors, JsonObject? main, JsonObject? secondary, IReadOnlyList<ScopeItem> scope,
        int mainShare = 70, int maxAgeDays = MaxAgeDefault, IReadOnlyList<string>? customLocations = null, IReadOnlyList<string>? fallbackKeywords = null,
        IReadOnlyList<string>? abroad = null, bool englishAbroad = false)
    {
        var groups = new List<List<PlannedRun>>();
        var active = new[] { main, secondary }.Where(item => item is not null && (item["enabled"] is null || Text.Truthy(item["enabled"]))).Select(item => item!).ToList();
        foreach (var actor in actors)
        {
            if (actor["enabled"] is not null && !Text.Truthy(actor["enabled"])) continue;
            if (S(actor["input_mode"]) != "linkedin_search")
            {
                if (customLocations is { Count: > 0 } && CustomActorUsesSearchPlaceholders(actor))
                {
                    var places = UsesCityAndModality(actor) ? CityAndModalityLocations(customLocations) : CustomActorUsesLocation(actor) ? customLocations : ["remote"];
                    var maxRuns = CustomActorMaxRuns;
                    if (abroad is { Count: > 0 } && UsesCountryCode(actor))
                    {
                        places = places.Concat(abroad).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                        maxRuns = Math.Max(maxRuns, places.Count * Math.Max(1, active.Count));
                    }
                    groups.Add(PlanCustomActorRuns(actor, active, fallbackKeywords ?? [], places, maxRuns, englishAbroad));
                }
                else groups.Add([new PlannedRun(actor, null, null)]);
                continue;
            }
            if (active.Count == 0) continue;
            var planned = new List<PlannedRun>();
            var actorCount = Text.Truthy(actor["count"]) ? (int)JobAssessment.Number(actor["count"]) : 25;
            var counts = SplitApifyCount(actorCount, active.Count, mainShare);
            var searches = active.Select((item, i) => (Item: item, Urls: BuildSearchUrls(item, scope, maxAgeDays, englishAbroad), Count: counts[i])).ToList();
            foreach (var days in RecencyPhases(maxAgeDays)) // janelas mais recentes sempre primeiro
            {
                var tpr = Tpr(days);
                foreach (var (item, urls, count) in searches)
                {
                    var phaseUrls = urls.Where(url => url.Contains($"f_TPR={tpr}", StringComparison.Ordinal)).ToList();
                    for (var offset = 0; offset < phaseUrls.Count; offset += SearchMaxUrls)
                    {
                        var batch = phaseUrls.Skip(offset).Take(SearchMaxUrls).ToList();
                        var label = Text.Truthy(actor["label"]) ? S(actor["label"]) : S(actor["id"]);
                        var phase = days == 1 ? "24h" : $"{days}d";
                        var parts = SplitUrlsByWorkModel(batch, count);
                        foreach (var part in parts)
                        {
                            var suffix = parts.Count > 1 ? (part.Remote ? ", remoto" : ", qualquer modelo") : "";
                            var runActor = Spread(actor, ("count", part.Count), ("_search_remote", part.Remote),
                                ("label", $"{label}: {S(item["name"])} ({phase}, lote {offset / SearchMaxUrls + 1}{suffix})"));
                            planned.Add(new PlannedRun(runActor, item, part.Urls));
                        }
                    }
                }
            }
            groups.Add(planned);
        }
        return Interleave(groups);
    }
}
