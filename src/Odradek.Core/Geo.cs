using System.Text.RegularExpressions;

namespace Odradek.Core;

/// <summary>Países com viés e idade das vagas (<c>app.py:1076-1117, 1825-1875</c> e <c>jobs/job_assessment.py:397</c>).</summary>
public static partial class Geo
{
    public const int PreferredCountriesMax = 5;

    private static readonly string[][] CountrySynonyms =
    [
        ["brazil", "brasil"], ["united states", "usa", "eua", "estados unidos"], ["united kingdom", "uk", "reino unido"],
        ["spain", "espanha", "espana"], ["germany", "alemanha"], ["canada"], ["portugal"],
    ];

    [GeneratedRegex(@"[,;\n]+")] private static partial Regex Separators();
    [GeneratedRegex(@"^(.*?)\s*\(([^()]*)\)\s*$", RegexOptions.Singleline)] private static partial Regex Place();
    [GeneratedRegex(@"(\d+)\s*(minute|minutos?|hour|horas?|day|dias?|week|semanas?|month|meses?)")] private static partial Regex RelativeLong();
    [GeneratedRegex(@"(\d+)\s*([mhdw])\b")] private static partial Regex RelativeShort();

    /// <summary>"Brazil (Belo Horizonte), Portugal" vira [("Brazil","Belo Horizonte"), ("Portugal","")]; sem repetir países.</summary>
    public static List<(string Name, string City)> ParsePreferred(string? raw)
    {
        var result = new List<(string, string)>();
        var seen = new HashSet<string>();
        foreach (var piece in Separators().Split(raw ?? ""))
        {
            var part = piece.Trim();
            if (part.Length == 0) continue;
            var m = Place().Match(part);
            var (name, city) = m.Success ? (m.Groups[1].Value.Trim(), m.Groups[2].Value.Trim()) : (part, "");
            if (name.Length == 0 || !seen.Add(name.ToLowerInvariant())) continue;
            result.Add((Text.Take(name, 40), Text.Take(city, 60)));
        }
        return result;
    }

    /// <summary>Só os nomes, no máximo 5, na ordem dada.</summary>
    public static List<string> PreferredCountries(string? raw) => ParsePreferred(raw).Take(PreferredCountriesMax).Select(p => p.Name).ToList();

    // Municípios das regiões metropolitanas, já normalizados (sem acento e sem pontuação), como o resto do código compara locais.
    // Quem mora numa capital aceita trabalhar na região dela: sem esta lista, uma vaga em Contagem ou Betim era lida como
    // "fora de Belo Horizonte" e descartada pelo local (48 vagas foram descartadas assim, uma delas com nota 100).
    private static readonly Dictionary<string, string[]> MetroAreas = new(StringComparer.Ordinal)
    {
        ["belo horizonte"] =
        [
            "belo horizonte", "betim", "brumadinho", "caete", "capim branco", "confins", "contagem", "esmeraldas", "florestal", "ibirite",
            "igarape", "itaguara", "itatiaiucu", "jaboticatubas", "juatuba", "lagoa santa", "mario campos", "mateus leme", "matozinhos",
            "nova lima", "nova uniao", "pedro leopoldo", "raposos", "ribeirao das neves", "rio acima", "rio manso", "sabara", "santa luzia",
            "sao joaquim de bicas", "sao jose da lapa", "sarzedo", "taquaracu de minas", "vespasiano", "greater belo horizonte",
        ],
        ["sao paulo"] =
        [
            "sao paulo", "greater sao paulo area", "aruja", "barueri", "biritiba mirim", "caieiras", "cajamar", "carapicuiba", "cotia", "diadema",
            "embu das artes", "embu guacu", "ferraz de vasconcelos", "francisco morato", "franco da rocha", "guararema", "guarulhos",
            "itapevi", "itapecerica da serra", "itaquaquecetuba", "jandira", "juquitiba", "mairipora", "maua", "mogi das cruzes", "osasco",
            "pirapora do bom jesus", "poa", "ribeirao pires", "rio grande da serra", "salesopolis", "santa isabel", "santana de parnaiba",
            "santo andre", "sao bernardo do campo", "sao caetano do sul", "sao lourenco da serra", "suzano", "taboao da serra",
            "vargem grande paulista",
        ],
        ["rio de janeiro"] =
        [
            "rio de janeiro", "greater rio de janeiro", "belford roxo", "cachoeiras de macacu", "duque de caxias", "guapimirim", "itaborai",
            "itaguai", "japeri", "mage", "marica", "mesquita", "nilopolis", "niteroi", "nova iguacu", "paracambi", "petropolis", "queimados",
            "rio bonito", "sao goncalo", "sao joao de meriti", "seropedica", "tangua",
        ],
    };

    /// <summary>As cidades que contam como "onde eu moro": a cidade em si e a região metropolitana dela (<c>[]</c> sem cidade).</summary>
    public static IReadOnlyList<string> AreaCities(string? city)
    {
        var key = Text.NormalizeText(city);
        if (key.Length == 0) return [];
        return MetroAreas.TryGetValue(key, out var area) ? area : [key];
    }

    /// <summary>A cidade já é o nome de uma região que o programa conhece (para a mensagem dizer "e região").</summary>
    public static bool HasMetroArea(string? city) => MetroAreas.ContainsKey(Text.NormalizeText(city));

    /// <summary>O texto de um local cita alguma cidade da área (comparação sobre texto normalizado).</summary>
    public static bool InArea(string? location, IReadOnlyList<string> area)
    {
        var haystack = Text.NormalizeText(location);
        return haystack.Length > 0 && area.Any(city => haystack.Contains(city, StringComparison.Ordinal));
    }

    internal static HashSet<string> CountryNames(string name)
    {
        var key = Text.NormalizeText(name);
        foreach (var group in CountrySynonyms)
            if (group.Contains(key)) return [.. group];
        return key.Length > 0 ? [key] : [];
    }

    private static readonly (string Code, string[] Names)[] CountryCodes =
    [
        ("BR", ["brazil", "brasil"]), ("US", ["united states", "usa", "eua", "estados unidos", "united states of america"]),
        ("GB", ["united kingdom", "uk", "reino unido", "great britain"]), ("PT", ["portugal"]), ("ES", ["spain", "espanha", "espana"]),
        ("DE", ["germany", "alemanha"]), ("CA", ["canada"]), ("AR", ["argentina"]), ("MX", ["mexico", "méxico"]), ("FR", ["france", "franca", "frança"]),
        ("NL", ["netherlands", "holanda", "paises baixos"]), ("IE", ["ireland", "irlanda"]), ("IT", ["italy", "italia", "itália"]),
        ("CL", ["chile"]), ("CO", ["colombia", "colômbia"]), ("AU", ["australia", "austrália"]), ("IN", ["india", "índia"]),
    ];

    /// <summary>Código ISO de 2 letras do país (nome em português ou inglês); <c>""</c> se não for um país conhecido ("remote", uma cidade).</summary>
    public static string CountryCode(string? name)
    {
        var key = Text.NormalizeText(name);
        if (key.Length == 0) return "";
        foreach (var (code, names) in CountryCodes)
            if (names.Any(n => Text.NormalizeText(n) == key)) return code;
        return "";
    }

    /// <summary>geoId do LinkedIn para "Worldwide".</summary>
    public const string LinkedInWorldwideGeoId = "92000000";

    // Conferidos na busca pública do LinkedIn (jobs-guest): cada id devolve vagas do próprio país.
    private static readonly Dictionary<string, string> LinkedInGeoIds = new(StringComparer.Ordinal)
    {
        ["BR"] = "106057199", ["PT"] = "100364837", ["US"] = "103644278", ["GB"] = "101165590", ["CA"] = "101174742",
        ["DE"] = "101282230", ["ES"] = "105646813", ["NL"] = "102890719", ["IE"] = "104738515",
    };

    /// <summary>
    /// geoId do LinkedIn para um local de busca: o país (nome em português ou inglês) ou "Worldwide". Vazio para cidades e países sem id
    /// conhecido: nesses casos a busca continua só com o texto do local. Com o geoId o LinkedIn filtra pelo local de verdade, em vez de
    /// adivinhar o que o texto livre quer dizer.
    /// </summary>
    public static string LinkedInGeoId(string? location)
    {
        if (Text.NormalizeText(location) == "worldwide") return LinkedInWorldwideGeoId;
        return LinkedInGeoIds.GetValueOrDefault(CountryCode(location), "");
    }

    public static bool LocationInCountries(string? location, IReadOnlyList<string> countries)
    {
        var haystack = $" {Text.NormalizeText(location)} ";
        return countries.Any(country => CountryNames(country).Any(alias => haystack.Contains($" {alias} ", StringComparison.Ordinal)));
    }

    /// <summary>Idade em dias da postagem (ISO ou texto relativo do LinkedIn); <c>null</c> se não der para inferir.</summary>
    public static double? PostedAgeDays(string? postedAt)
    {
        if (string.IsNullOrEmpty(postedAt)) return null;
        var raw = postedAt.Trim();
        if (Clock.TryParse(raw, out var when)) return Math.Max(0, (DateTime.UtcNow - when).TotalSeconds / 86400.0);
        var low = raw.ToLowerInvariant();
        if (new[] { "just now", "agora", "moments ago", "seconds ago", "second ago", "today", "hoje" }.Any(low.Contains)) return 0.0;
        var m = RelativeLong().Match(low);
        if (!m.Success)
        {
            var short_ = RelativeShort().Match(low);
            if (!short_.Success) return null;
            var count = double.Parse(short_.Groups[1].Value);
            return short_.Groups[2].Value switch { "m" => count / 1440, "h" => count / 24, "d" => count, "w" => count * 7, _ => null };
        }
        var n = double.Parse(m.Groups[1].Value);
        var unit = m.Groups[2].Value;
        if (unit.StartsWith("min", StringComparison.Ordinal)) return n / 1440;
        if (unit.StartsWith("hour", StringComparison.Ordinal) || unit.StartsWith("hora", StringComparison.Ordinal)) return n / 24;
        if (unit.StartsWith("day", StringComparison.Ordinal) || unit.StartsWith("dia", StringComparison.Ordinal)) return n;
        if (unit.StartsWith("week", StringComparison.Ordinal) || unit.StartsWith("semana", StringComparison.Ordinal)) return n * 7;
        if (unit.StartsWith("month", StringComparison.Ordinal) || unit.StartsWith("mes", StringComparison.Ordinal)) return n * 30;
        return null;
    }

    /// <summary>Ordem de triagem: país com viés primeiro, depois o mais recente (data desconhecida por último).</summary>
    public static (int Group, double Age) RecencyKey(string? location, string? postedAt, IReadOnlyList<string> preferred)
    {
        var age = PostedAgeDays(postedAt);
        var inPreferred = preferred.Count > 0 && LocationInCountries(location, preferred);
        return (inPreferred || preferred.Count == 0 ? 0 : 1, age ?? 9999.0);
    }
}
