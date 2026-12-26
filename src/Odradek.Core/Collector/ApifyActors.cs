using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Odradek.Core.Actions;

namespace Odradek.Core.Collector;

/// <summary>Actors do Apify configurados no painel e a entrada de cada execução (porte de <c>app.py:815-1040, 1745-1788</c>).</summary>
public static class ApifyActors
{
    public const string Api = "https://api.apify.com/v2";

    private static string S(JsonNode? node) => Text.PyStr(node);

    public static List<JsonObject> Defaults() =>
    [
        LinkedInActor(),
        IndeedActor(), // sem "count": a quantidade acompanha "Vagas por busca" do painel (apify_job_count)
        .. BrazilBoards.Select(board => BrazilJobsActor(board.Source, board.Label)),
        .. AtsBoards.Select(board => AtsJobsActor(board.Id, board.Label)),
    ];

    public static JsonObject LinkedInActor() => new()
    {
        ["id"] = "curious_coder~linkedin-jobs-scraper", ["label"] = "LinkedIn Jobs", ["enabled"] = true, ["input_mode"] = "linkedin_search",
    };

    /// <summary>Um actor em branco para o modelo próprio: o usuário troca o id e os nomes dos campos pelos do actor que escolheu na Apify Store.</summary>
    public static JsonObject BlankActor() => new()
    {
        ["id"] = "", ["label"] = "Novo actor", ["enabled"] = true, ["input_mode"] = "custom",
        ["input_template"] = new JsonObject { ["position"] = "{{keyword}}", ["location"] = "{{location}}", ["maxItems"] = "{{count_number}}" },
    };

    /// <summary>Os actors que a tela oferece em "Adicionar actor": cada um nasce já com o modelo certo e pode ser ajustado depois.</summary>
    public static (string Label, Func<JsonObject> Create)[] Presets() =>
    [
        ("LinkedIn Jobs", LinkedInActor), ("Indeed", IndeedActor),
        .. BrazilBoards.Select(board => (board.Label + " (Brasil)", (Func<JsonObject>)(() => BrazilJobsActor(board.Source, board.Label)))),
        .. AtsBoards.Select(board => (board.Label + " (ATS)", (Func<JsonObject>)(() => AtsJobsActor(board.Id, board.Label)))),
        ("Personalizado (em branco)", BlankActor),
    ];

    /// <summary>
    /// Greenhouse, Lever e Ashby só têm API pública por empresa (<c>boards-api.greenhouse.io/v1/boards/{empresa}/jobs</c>, <c>api.lever.co/v0/postings/{empresa}</c>,
    /// <c>api.ashbyhq.com/posting-api/job-board/{empresa}</c>): nenhuma busca entre empresas, e a lista de empresas não existe. Os actors da Fantastic.jobs
    /// leem o índice deles (milhares de empresas por ATS) e filtram por cargo, então servem de busca.
    /// </summary>
    public static readonly (string Id, string Label)[] AtsBoards =
    [
        ("fantastic-jobs~greenhouse-jobs-api", "Greenhouse"), ("fantastic-jobs~lever-co-jobs-api", "Lever"), ("fantastic-jobs~ashby-jobs-api", "Ashby"),
    ];

    /// <summary>
    /// Preço máximo por vaga (USD) da tabela dos actors (0,0008 a 0,0025), base do teto de cobrança da execução. Testado ao vivo: o actor ignora o
    /// <c>maxItems</c> (devolveu 35 vagas pedindo 3) e só o <c>maxTotalChargeUsd</c> limita o que se paga.
    /// </summary>
    public const double AtsItemPriceCeilingUsd = 0.0025;

    /// <summary>
    /// Um ATS pelo actor da Fantastic.jobs (pago por vaga). <c>limit</c> tem mínimo 200 no schema do actor, então fica fixo: quem limita o
    /// que se paga é o <c>maxItems</c> da execução (a quantidade do painel) e o teto <c>maxTotalChargeUsd</c> (<c>item_price_usd</c>). A busca vai por
    /// cargo e só traz vaga remota (<c>search_remote</c>): o local solto do quadro não vale como presencial. Sem placeholder de local, o planejador
    /// faz uma execução por cargo em vez de repetir a mesma busca por local.
    /// </summary>
    public static JsonObject AtsJobsActor(string id, string label) => new()
    {
        ["id"] = id, ["label"] = label, ["enabled"] = true, ["input_mode"] = "custom", ["search_remote"] = true, ["item_price_usd"] = AtsItemPriceCeilingUsd,
        ["input_template"] = new JsonObject
        {
            ["limit"] = 200, ["titleSearch"] = new JsonArray("{{keyword}}"), ["aiWorkArrangementFilter"] = new JsonArray("Remote OK", "Remote Solely"),
            ["descriptionType"] = "text", ["includeCompanyDetails"] = false,
        },
    };

    /// <summary>Os ids da lista padrão anterior (LinkedIn, Indeed e os sites do Brasil): só uma lista feita deles ganha os ATS na migração.</summary>
    private static readonly HashSet<string> BeforeAtsIds = ["curious_coder~linkedin-jobs-scraper", "misceres~indeed-scraper", "viralanalyzer~brazil-jobs-scraper"];

    /// <summary>
    /// A lista gravada com os três ATS no fim, ou <c>null</c> quando não cabe mexer: já tem algum, não é uma lista só de actors padrão ou não é JSON.
    /// Acrescenta sem reescrever o que já está (quantidades e actors desligados à mão ficam como estão).
    /// </summary>
    public static string? WithAtsBoards(string? raw)
    {
        try
        {
            if (JsonNode.Parse(raw ?? "") is not JsonArray list || list.Count == 0) return null;
            var ids = new List<string>();
            foreach (var item in list)
            {
                if (item is not JsonObject actor) return null;
                ids.Add(NormalizeId(S(actor["id"])));
            }
            if (ids.Any(id => !BeforeAtsIds.Contains(id)) || ids.Any(id => AtsBoards.Any(board => board.Id == id))) return null;
            foreach (var board in AtsBoards) list.Add(AtsJobsActor(board.Id, board.Label));
            return list.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Os sites do <c>viralanalyzer/brazil-jobs-scraper</c> que nenhum outro actor cobre (o LinkedIn fica com o actor próprio).</summary>
    public static readonly (string Source, string Label)[] BrazilBoards = [("infojobs", "InfoJobs"), ("vagascom", "Vagas.com"), ("gupy", "Gupy"), ("apinfo", "APInfo")];

    /// <summary>
    /// Um site do Brasil pelo <c>viralanalyzer/brazil-jobs-scraper</c>. Cada site é um actor da lista, com a sua própria quantidade (como LinkedIn
    /// e Indeed): "sources" aceita um site só, e "all" traria também o LinkedIn, já coletado (e pago) pelo actor dele. O actor não tem campo de
    /// local livre: <c>{{city}}</c> e <c>{{work_modality}}</c> saem do local da busca. <c>maxListings</c> é inteiro e 0 seria ilimitado, por isso
    /// <c>{{count_number}}</c>; <c>includeDescription</c> traz o texto que a triagem lê (a cobrança é por vaga, não por página aberta).
    /// </summary>
    public static JsonObject BrazilJobsActor(string source, string label) => new()
    {
        ["id"] = "viralanalyzer~brazil-jobs-scraper", ["label"] = label, ["enabled"] = true, ["input_mode"] = "custom",
        ["input_template"] = new JsonObject
        {
            ["keyword"] = "{{keyword}}", ["city"] = "{{city}}", ["workModality"] = "{{work_modality}}", ["sources"] = source,
            ["includeDescription"] = true, ["maxListings"] = "{{count_number}}", ["maxPages"] = 1,
        },
    };

    /// <summary>A lista padrão anterior (LinkedIn + Indeed, sem count), congelada: só ela ganha o actor de vagas do Brasil na migração.</summary>
    internal const string PreviousDefaultJson = """[{"id":"curious_coder~linkedin-jobs-scraper","label":"LinkedIn Jobs","enabled":true,"input_mode":"linkedin_search"},{"id":"misceres~indeed-scraper","label":"Indeed","enabled":true,"input_mode":"custom","input_template":{"position":"{{keyword}}","location":"{{location}}","country":"{{country_code}}","maxItemsPerSearch":"{{count_number}}","saveOnlyUniqueItems":true,"parseCompanyDetails":false}}]""";

    /// <summary>True se a lista gravada é exatamente o padrão anterior (LinkedIn + Indeed); qualquer edição deixa a lista como está.</summary>
    public static bool IsPreviousDefault(string? raw)
    {
        try { return JsonNode.DeepEquals(JsonNode.Parse(raw ?? ""), JsonNode.Parse(PreviousDefaultJson)); }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// Indeed (<c>misceres/indeed-scraper</c>): uma execução por cargo dos filtros × local. <c>maxItemsPerSearch</c> é inteiro no schema do actor
    /// (por isso <c>{{count_number}}</c>) e <c>country</c> é o código de 2 letras do local da busca.
    /// </summary>
    public static JsonObject IndeedActor() => new()
    {
        ["id"] = "misceres~indeed-scraper", ["label"] = "Indeed", ["enabled"] = true, ["input_mode"] = "custom",
        ["input_template"] = new JsonObject
        {
            ["position"] = "{{keyword}}", ["location"] = "{{location}}", ["country"] = "{{country_code}}", ["maxItemsPerSearch"] = "{{count_number}}",
            ["saveOnlyUniqueItems"] = true, ["parseCompanyDetails"] = false,
        },
    };

    /// <summary>O texto padrão de <c>apify_actors_json</c> (o que o painel mostra e o banco recebe na primeira vez).</summary>
    public static string DefaultsJson() => new JsonArray(Defaults().Select(a => (JsonNode?)a).ToArray()).ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    /// <summary>
    /// As listas que o app gravou nas versões anteriores (só o LinkedIn com count 25; depois LinkedIn + Indeed com count 25 fixo). Só elas são
    /// trocadas pela atual; qualquer lista editada, ou com outro count, fica como está.
    /// </summary>
    public static bool IsLegacyDefault(string? raw)
    {
        try
        {
            if (JsonNode.Parse(raw ?? "") is not JsonArray list || list.Count is < 1 or > 2) return false;
            var expected = new[] { ("curious_coder~linkedin-jobs-scraper", "linkedin_search"), ("misceres~indeed-scraper", "custom") };
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i] is not JsonObject item) return false;
                var count = item["count"];
                if (S(item["id"]) != expected[i].Item1 || S(item["input_mode"]) != expected[i].Item2 || PyInt(count) != 25) return false;
                if (i == 0 && item.Count > 5) return false;
            }
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Os actors da lista gravada como estão (sem normalizar), para a tela editar cada um separado e não perder campos que ela não mostra.
    /// Vazio dá a lista padrão; texto que não é uma lista de objetos dá <c>null</c>.
    /// </summary>
    public static List<JsonObject>? ParseStored(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Defaults();
        try
        {
            if (JsonNode.Parse(raw) is not JsonArray list || list.Any(item => item is not JsonObject)) return null;
            return list.Select(item => (JsonObject)item!.DeepClone()).ToList();
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Junta os actors de cada cartão da tela em uma única lista JSON: é esse texto que a coleta lê (<c>apify_actors_json</c>).</summary>
    public static string Merge(IEnumerable<JsonObject> actors) => new JsonArray(actors.Select(actor => (JsonNode?)actor.DeepClone()).ToArray()).ToJsonString(Compact);

    /// <summary>
    /// O actor com o que a tela edita por cima do original (os outros campos, como <c>search_remote</c> e <c>item_price_usd</c>, ficam). Quantidade vazia
    /// tira o <c>count</c> (vale "Vagas por busca"); no modo custom o modelo é o JSON digitado e, se não for JSON, vai como texto para a validação recusar ao salvar.
    /// </summary>
    public static JsonObject WithEdits(JsonObject original, bool enabled, string label, string id, string count, bool custom, string template)
    {
        var actor = (JsonObject)original.DeepClone();
        actor["enabled"] = enabled;
        actor["label"] = label.Trim();
        actor["id"] = id.Trim();
        if (count.Trim().Length == 0) actor.Remove("count");
        else actor["count"] = int.TryParse(count.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : count.Trim();
        actor["input_mode"] = custom ? "custom" : "linkedin_search";
        actor.Remove("input"); // o nome antigo do modelo: o da tela é o único
        if (!custom) actor.Remove("input_template");
        else
        {
            JsonNode? parsed = null;
            try { parsed = JsonNode.Parse(template); } catch (JsonException) { /* fica o texto */ }
            actor["input_template"] = parsed is JsonObject or JsonArray ? parsed : JsonValue.Create(template);
        }
        return actor;
    }

    /// <summary><c>owner/name</c> vira <c>owner~name</c>, o formato da API.</summary>
    public static string NormalizeId(string? actorId)
    {
        var raw = (actorId ?? "").Trim();
        if (raw.Contains('/') && !raw.Contains('~'))
        {
            var parts = raw.Split('/', 2);
            return $"{parts[0].Trim()}~{parts[1].Trim()}";
        }
        return raw;
    }

    /// <summary><c>int(x)</c> do Python para texto ou número JSON; <c>null</c> onde o Python levantaria erro.</summary>
    internal static long? PyInt(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b ? 1 : 0;
            if (v.TryGetValue<string>(out var s)) return long.TryParse(s.Trim().Replace("_", ""), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;
            if (double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && !double.IsNaN(d) && !double.IsInfinity(d)) return (long)Math.Truncate(d);
        }
        return null;
    }

    /// <summary>Número JSON maior que zero, ou <c>null</c> (preço por vaga que o usuário não definiu ou escreveu errado).</summary>
    private static JsonNode? PositiveNumber(JsonNode? node) => PositiveUsd(node) is { } number ? JsonValue.Create(number) : null;

    internal static double? PositiveUsd(JsonNode? node) =>
        node is JsonValue && double.TryParse(Text.PyStrRaw(node).Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && !double.IsNaN(number) && !double.IsInfinity(number) && number > 0 ? number : null;

    public static List<JsonObject> Load(IReadOnlyDictionary<string, string> cfg)
    {
        var raw = (cfg.GetValueOrDefault("apify_actors_json") ?? "").Trim();
        if (raw.Length == 0) raw = DefaultsJson(); // passa pela mesma leitura: o count que falta vira "Vagas por busca" do painel
        JsonNode? data;
        try { data = JsonNode.Parse(raw); }
        catch (JsonException ex) { throw new ActionException($"JSON de actors Apify inválido: {ex.Message}"); }
        if (data is not JsonArray list || list.Count == 0) throw new ActionException("apify_actors_json deve ser uma lista JSON com pelo menos um actor.");
        var actors = new List<JsonObject>();
        for (var index = 0; index < list.Count; index++)
        {
            if (list[index] is not JsonObject item) throw new ActionException($"Actor Apify #{index + 1} deve ser um objeto JSON.");
            var actorId = NormalizeId(S(item["id"]));
            if (actorId.Length == 0) throw new ActionException($"Actor Apify #{index + 1} sem id.");
            var label = S(item["label"]).Trim();
            if (label.Length == 0) label = actorId;
            var enabled = item["enabled"] is null || Text.Truthy(item["enabled"]);
            var mode = S(item["input_mode"]).Trim().ToLowerInvariant();
            if (mode.Length == 0) mode = "linkedin_search";
            if (mode is not ("linkedin_search" or "custom"))
                mode = Text.Truthy(item["input_template"]) || Text.Truthy(item["input"]) ? "custom" : "linkedin_search";
            var countSource = Text.Truthy(item["count"]) ? item["count"] : JsonValue.Create(cfg.GetValueOrDefault("apify_job_count") is { Length: > 0 } c ? c : "25");
            var count = PyInt(countSource) is { } parsed ? (int)Math.Max(1, Math.Min(100, parsed)) : 25;
            var template = item.ContainsKey("input_template") ? item["input_template"] : item["input"];
            actors.Add(new JsonObject
            {
                ["id"] = actorId, ["label"] = label, ["enabled"] = enabled, ["input_mode"] = mode, ["count"] = count,
                ["input_template"] = template is JsonObject or JsonArray ? template.DeepClone() : null,
                ["search_remote"] = Text.Truthy(item["search_remote"]), ["item_price_usd"] = PositiveNumber(item["item_price_usd"]),
            });
        }
        return actors;
    }

    public static JsonNode? Substitute(JsonNode? value, IReadOnlyDictionary<string, string> context)
    {
        switch (value)
        {
            // Actors com campo inteiro no schema recusam "25" como texto: {{count_number}} sozinho no valor vira número.
            case JsonValue v when v.TryGetValue<string>(out var whole) && whole == "{{count_number}}" && int.TryParse(context.GetValueOrDefault("count_number"), NumberStyles.None, CultureInfo.InvariantCulture, out var number):
                return JsonValue.Create(number);
            case JsonValue v when v.TryGetValue<string>(out var text):
                foreach (var (key, replacement) in context) text = text.Replace("{{" + key + "}}", replacement, StringComparison.Ordinal);
                return text;
            case JsonArray a: return new JsonArray(a.Select(item => Substitute(item, context)).ToArray());
            case JsonObject o:
                var copy = new JsonObject();
                foreach (var (key, item) in o) copy[key] = Substitute(item, context);
                return copy;
            default: return value?.DeepClone();
        }
    }

    /// <summary>Para actors com cidade e modelo de trabalho em campos separados: remote → modelo remoto; país → sem cidade; o resto é a cidade.</summary>
    public static (string Modality, string City) CityAndModality(string? location)
    {
        var place = (location ?? "").Trim();
        if (LinkedInSearch.IsRemoteLocation(place)) return ("remote", "");
        return ("all", Geo.CountryCode(place).Length > 0 ? "" : place);
    }

    /// <summary>Entrada da execução do actor: URLs do LinkedIn (modo <c>linkedin_search</c>) ou o modelo do actor com os placeholders preenchidos.</summary>
    public static JsonObject BuildRunInput(JsonObject actor, IReadOnlyDictionary<string, string> cfg, JsonObject? linkedinFilter = null,
        List<string>? linkedinUrls = null, Func<JsonObject?>? mainFilter = null)
    {
        var keywords = LinkedInSearch.Terms(cfg.GetValueOrDefault("keywords")).Take(3).ToList();
        if (keywords.Count == 0) keywords = ["software engineer"];
        var locations = LinkedInSearch.Terms(cfg.GetValueOrDefault("locations")).Take(3).ToList();
        if (locations.Count == 0) locations = ["remote"];
        var count = Text.Truthy(actor["count"]) ? (int)(PyInt(actor["count"]) ?? 25) : 25;
        var mode = Text.Truthy(actor["input_mode"]) ? S(actor["input_mode"]) : "linkedin_search";
        if (mode == "linkedin_search")
        {
            var filter = linkedinFilter ?? mainFilter?.Invoke() ?? throw new ActionException("Gere o filtro Principal no painel antes de coletar no LinkedIn.");
            var urls = linkedinUrls ?? LinkedInSearch.BuildSearchUrls(filter, LinkedInSearch.SearchScope(cfg), LinkedInSearch.MaxAgeDays(cfg));
            var input = new JsonObject { ["urls"] = new JsonArray(urls.Select(u => (JsonNode?)JsonValue.Create(u)).ToArray()), ["count"] = count, ["scrapeCompany"] = false };
            if (PyInt(actor["limit_per_source"]) is { } perSource and > 0) input["limitPerSource"] = perSource;
            return input;
        }
        var template = actor["input_template"];
        if (template is not (JsonObject or JsonArray))
            throw new ActionException($"Actor {S(actor["label"])} em modo custom precisa de input_template (objeto JSON).");
        var context = new Dictionary<string, string>
        {
            ["count"] = count.ToString(CultureInfo.InvariantCulture), ["count_number"] = count.ToString(CultureInfo.InvariantCulture), ["keywords"] = string.Join(", ", keywords), ["locations"] = string.Join(", ", locations),
            ["keyword"] = keywords[0], ["location"] = locations[0], ["keyword0"] = keywords[0], ["keyword1"] = keywords.Count > 1 ? keywords[1] : keywords[0],
            ["location0"] = locations[0], ["location1"] = locations.Count > 1 ? locations[1] : locations[0],
            ["max_age_days"] = LinkedInSearch.MaxAgeDays(cfg).ToString(CultureInfo.InvariantCulture),
        };
        if (actor["_ctx"] is JsonObject extra) foreach (var (key, value) in extra) context[key] = S(value); // consulta específica planejada para esta execução
        // Código ISO do país da busca: o do local ("Brazil"), senão o do país do candidato, senão EUA (padrão dos actors de emprego).
        context["country_code"] = Geo.CountryCode(context["location"]) is { Length: > 0 } byLocation ? byLocation
            : Geo.CountryCode(Candidate.JobAssessment.InferCandidateCountry(cfg)) is { Length: > 0 } byProfile ? byProfile : "US";
        (context["work_modality"], context["city"]) = CityAndModality(context["location"]);
        var built = Substitute(template, context);
        if (built is JsonArray array) return new JsonObject { ["items"] = array };
        if (built is JsonObject obj) return obj;
        throw new ActionException($"input_template do actor {S(actor["label"])} deve resultar em objeto JSON.");
    }
}
