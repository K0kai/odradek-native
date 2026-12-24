using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Odradek.Core.Ai;

/// <summary>
/// Limites gratuitos de um provedor. Zero = sem limite conhecido. São valores de referência (dez/2026) que o usuário pode editar:
/// o app pula o provedor antes de chamar quando o pedido não cabe, em vez de gastar uma chamada que voltaria 429.
/// </summary>
/// <param name="Rpm">Chamadas por minuto.</param>
/// <param name="Rpd">Chamadas por dia (UTC).</param>
/// <param name="Tpm">Tokens por minuto.</param>
/// <param name="Tpd">Tokens por dia (UTC).</param>
/// <param name="ContextTokens">Maior pedido (entrada + saída) que o provedor aceita.</param>
/// <param name="DailyShared">O limite diário vale para o provedor inteiro e não por modelo (OpenRouter).</param>
public sealed record AiProviderLimits(int Rpm = 0, int Rpd = 0, int Tpm = 0, long Tpd = 0, int ContextTokens = 0, bool DailyShared = false);

/// <summary>Um provedor de IA compatível com o Chat Completions da OpenAI, que entra na cadeia depois do provedor principal.</summary>
public sealed record AiProviderEntry
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public string BaseUrl { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public IReadOnlyList<string> Models { get; init; } = [];
    /// <summary>Aceita imagem (captcha e resgate). Um modelo sem visão devolve erro e a cadeia segue.</summary>
    public bool Vision { get; init; }
    /// <summary><c>schema</c> (json_schema estrito), <c>object</c> (json_object + schema no prompt) ou <c>prompt</c> (só o prompt). Um 400 desce um nível.</summary>
    public string JsonMode { get; init; } = AiProviders.ModePrompt;
    public AiProviderLimits Limits { get; init; } = new();
    /// <summary>Roda na máquina do usuário (Ollama): sem chave, prazo maior e uma chamada por vez.</summary>
    public bool Local { get; init; }
    /// <summary>Não é uma API: o app chama um programa instalado no computador (o Codex do ChatGPT), com o login que ele já tem. Sem chave.</summary>
    public bool Cli { get; init; }
    /// <summary>Provedor que só existe no JSON do usuário (sem predefinição).</summary>
    public bool Custom { get; init; }
    /// <summary>Entra na cadeia da triagem e do resgate (as decisões). Desligado nos modelos de reserva por padrão: só o Gemini e o TokenHarbor decidem.</summary>
    public bool UseForDecisions { get; init; } = true;
    /// <summary>Acrescenta as regras de <see cref="AiCalibration"/> ao pedido de triagem deste provedor (para o que o Odradek mediu como fora de calibre em relação ao Gemini).</summary>
    public bool Calibrate { get; init; }
    /// <summary>Entra na cadeia das demais funções (Assistente, cartas, filtros, análise de currículo e o preenchimento da candidatura).</summary>
    public bool UseForGeneral { get; init; } = true;

    public bool Allows(AiPurpose purpose) => purpose == AiPurpose.Decision ? UseForDecisions : UseForGeneral;
}

/// <summary>Entrada pronta para uso: o provedor e a chave lida do Cofre.</summary>
public sealed record AiProviderRuntime(AiProviderEntry Entry, string Key)
{
    public bool Usable => Entry.Enabled && Entry.Models.Count > 0 && (Entry.Local || Entry.Cli || Key.Length > 0);
}

/// <summary>Predefinições, leitura e escrita do registro de provedores (<c>ai_providers_json</c>).</summary>
public static partial class AiProviders
{
    public const string SettingKey = "ai_providers_json";
    public const string ModeSchema = "schema", ModeObject = "object", ModePrompt = "prompt";
    public const string TokenHarbor = "tokenharbor";
    public const int MaxModels = 8;

    private static readonly string[] Modes = [ModeSchema, ModeObject, ModePrompt];
    private static readonly string[] Reserved = ["gemini", "openai", "api_key", "apify_token", "adzuna_app_id", "adzuna_app_key", "smtp_password", "backup_database_url", "unknown"];

    [GeneratedRegex(@"^[a-z][a-z0-9_-]{1,23}\z")] private static partial Regex IdPattern();
    [GeneratedRegex(@"^[\w.:/\-]+\z")] private static partial Regex ModelPattern();

    /// <summary>Predefinições na ordem padrão da cadeia. Modelos e limites conferidos em dez/2026; o botão Testar confirma o que vale na conta de cada um.</summary>
    public static IReadOnlyList<AiProviderEntry> Presets { get; } =
    [
        new() { Id = "mistral", Name = "Mistral (plano Experiment)", BaseUrl = "https://api.mistral.ai/v1", Models = ["mistral-small-latest"], UseForDecisions = false,
            Vision = true, JsonMode = ModeSchema, Limits = new(Rpm: 60, Tpm: 500_000, ContextTokens: 120_000) },
        // Desligado por padrão: em 09/12/2026 nenhum modelo gratuito daqui respondeu uma triagem completa (~15 mil tokens) em 240 s
        // (glm-5.3-flash, minimax-m3.1-flash, mistral-large-4 sem resposta; nemotron-3.5-lightning ~8 min; kimi-k3.1-pro HTTP 503; gemma-3-12b HTTP 404),
        // embora passassem no teste curto do botão Testar. Serve para chamadas curtas; ligue só se o botão Testar mostrar poucos segundos.
        new() { Id = "nvidia", Name = "NVIDIA build", BaseUrl = "https://integrate.api.nvidia.com/v1", Models = ["z-ai/glm-5.3-flash", "minimaxai/minimax-m3.1-flash", "mistralai/mistral-large-4-1t-a52b"],
            Enabled = false, UseForDecisions = false, Vision = false, JsonMode = ModePrompt, Limits = new(Rpm: 40, ContextTokens: 100_000) },
        new() { Id = "groq", Name = "Groq", BaseUrl = "https://api.groq.com/openai/v1", Models = ["openai/gpt-oss-120b", "openai/gpt-oss-20b"], UseForDecisions = false,
            Vision = false, JsonMode = ModeSchema, Limits = new(Rpm: 30, Rpd: 1000, Tpm: 8000, Tpd: 200_000, ContextTokens: 8000) },
        // Desligado por padrão: em 09/12/2026 o openrouter/free (que escolhe um modelo gratuito diferente a cada chamada) concordou com o Gemini em
        // 75% de 8 vagas respondidas (2 sem resposta útil), descartando 2 das 4 vagas que o Gemini aprovou, a ~90 s por vaga. O mínimo é 85%.
        // Rpd 1000: o OpenRouter dá 50 chamadas por dia a contas sem crédito e 1000 às demais (o 429 de dia esgotado cita "Limit 1000"). Com 50 aqui o app pulava o modelo
        // em 15/12/2026 com 167 chamadas já respondidas no dia, porque o contador de chamadas só guarda o que passou desde que o app abriu. Se a conta for a sem crédito,
        // o próprio 429 de cota diária pausa o modelo até a virada do dia (AiClient.CooldownFor).
        new() { Id = "openrouter", Name = "OpenRouter (modelos :free)", BaseUrl = "https://openrouter.ai/api/v1", Models = ["openrouter/free"],
            Enabled = false, UseForDecisions = false, Vision = false, JsonMode = ModePrompt, Limits = new(Rpm: 20, Rpd: 1000, ContextTokens: 100_000, DailyShared: true) },
        new() { Id = TokenHarbor, Name = "TokenHarbor", BaseUrl = "https://tokenharbor.ai/v1", Models = [], Vision = true, JsonMode = ModePrompt },
        // Desligado por padrão: usa o limite da conta do ChatGPT (gratuita ou não) e cada chamada abre o agente do Codex (alguns segundos e ~3,5 mil tokens de instruções).
        // Para a triagem só depois de um teste mostrar que concorda com o Gemini (ver LocalModelEvaluationTests).
        new() { Id = "codex", Name = "ChatGPT (Codex neste computador)", BaseUrl = "", Models = ["gpt-6-luna"], Enabled = false, UseForDecisions = false,
            Vision = true, JsonMode = ModeSchema, Cli = true, Calibrate = true },
        new() { Id = "ollama", Name = "Ollama (neste computador)", BaseUrl = "http://localhost:11434/v1", Models = ["odradek-local"], Enabled = false, UseForDecisions = false,
            Vision = false, JsonMode = ModeSchema, Local = true, Limits = new(ContextTokens: 14_000) },
    ];

    public static AiProviderEntry? Preset(string id) => Presets.FirstOrDefault(p => p.Id == id);

    private static readonly HashSet<string> CustomIds = [];

    /// <summary>O id é de um provedor da cadeia (predefinido ou personalizado já lido)? Distingue "mistral/modelo" de um modelo com barra no nome.</summary>
    public static bool IsKnownId(string id)
    {
        if (Presets.Any(p => p.Id == id)) return true;
        lock (CustomIds) return CustomIds.Contains(id);
    }

    /// <summary>Segredo (Cofre e variável de ambiente) de um provedor da cadeia: o próprio id.</summary>
    public static string SecretName(string id) => id;

    public static string ChatCompletionsUrl(AiProviderEntry entry) => entry.BaseUrl.TrimEnd('/') + "/chat/completions";

    // ---------------------------------------------------------------- leitura

    /// <summary>
    /// Une as predefinições ao que o usuário guardou: a ordem e as escolhas dele valem; predefinições que ele nunca tocou entram no fim.
    /// Os modelos do TokenHarbor continuam vindo de <c>tokenharbor_fallback_models</c> (campo que já existia).
    /// </summary>
    public static List<AiProviderEntry> Load(string? storedJson, string? tokenHarborModels)
    {
        var stored = ParseStored(storedJson);
        var list = new List<AiProviderEntry>();
        foreach (var node in stored)
        {
            var id = node["id"]?.ToString() ?? "";
            var preset = Preset(id);
            var entry = Merge(preset, node);
            if (entry is not null && list.All(e => e.Id != entry.Id)) list.Add(entry);
        }
        foreach (var preset in Presets)
            if (list.All(e => e.Id != preset.Id)) list.Add(preset);
        lock (CustomIds)
            foreach (var custom in list.Where(e => e.Custom)) CustomIds.Add(custom.Id);
        var legacy = ParseModels(tokenHarborModels);
        return list.Select(e => e.Id == TokenHarbor ? e with { Models = legacy } : e).ToList();
    }

    public static List<AiProviderRuntime> Resolve(string? storedJson, string? tokenHarborModels, Func<string, string> secret) =>
        Load(storedJson, tokenHarborModels).Select(e => new AiProviderRuntime(e, e.Local ? "ollama" : e.Cli ? "cli" : Safe(secret, SecretName(e.Id)))).Where(r => r.Usable).ToList();

    private static string Safe(Func<string, string> secret, string name)
    {
        try { return (secret(name) ?? "").Trim(); } catch (Exception) { return ""; }
    }

    private static List<JsonObject> ParseStored(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return (JsonNode.Parse(json) as JsonArray)?.OfType<JsonObject>().ToList() ?? []; }
        catch (JsonException) { return []; }
    }

    private static AiProviderEntry? Merge(AiProviderEntry? preset, JsonObject node)
    {
        var id = node["id"]?.ToString() ?? "";
        if (!IdPattern().IsMatch(id) || Reserved.Contains(id)) return null;
        var baseEntry = preset ?? new AiProviderEntry { Id = id, Name = node["name"]?.ToString() is { Length: > 0 } n ? n : id, Custom = true };
        var limits = baseEntry.Limits;
        if (node["limits"] is JsonObject l)
            limits = new AiProviderLimits(Int(l["rpm"], limits.Rpm), Int(l["rpd"], limits.Rpd), Int(l["tpm"], limits.Tpm), Long(l["tpd"], limits.Tpd), Int(l["context"], limits.ContextTokens), limits.DailyShared);
        var mode = node["json_mode"]?.ToString() ?? "";
        return baseEntry with
        {
            Enabled = node["enabled"] is JsonValue e && e.TryGetValue<bool>(out var on) ? on : baseEntry.Enabled,
            Models = node["models"] is JsonArray m ? ParseModels(string.Join(",", m.Select(x => x?.ToString() ?? ""))) : baseEntry.Models,
            Vision = node["vision"] is JsonValue v && v.TryGetValue<bool>(out var vision) ? vision : baseEntry.Vision,
            JsonMode = Modes.Contains(mode) ? mode : baseEntry.JsonMode,
            BaseUrl = preset is null && node["base_url"]?.ToString() is { Length: > 0 } url ? url : baseEntry.BaseUrl,
            Local = preset?.Local ?? (node["local"] is JsonValue lv && lv.TryGetValue<bool>(out var local) && local),
            Cli = preset?.Cli ?? false,
            UseForDecisions = node["decisions"] is JsonValue d && d.TryGetValue<bool>(out var decisions) ? decisions : baseEntry.UseForDecisions,
            UseForGeneral = node["general"] is JsonValue g && g.TryGetValue<bool>(out var general) ? general : baseEntry.UseForGeneral,
            Calibrate = node["calibrate"] is JsonValue cal && cal.TryGetValue<bool>(out var calibrate) ? calibrate : baseEntry.Calibrate,
            Limits = limits,
        };
    }

    private static long Long(JsonNode? node, long fallback) =>
        node is JsonValue v && v.TryGetValue<long>(out var n) && n >= 0 ? n : fallback;

    private static int Int(JsonNode? node, int fallback)
    {
        if (node is JsonValue v && v.TryGetValue<int>(out var n) && n >= 0) return n;
        return fallback;
    }

    public static List<string> ParseModels(string? raw) =>
        (raw ?? "").Replace("\n", ",").Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).Distinct().ToList();

    // ---------------------------------------------------------------- escrita

    /// <summary>Valida o que a tela mandou e devolve o JSON a guardar (só o que o usuário pode mudar). Erro vira texto para o aviso da tela.</summary>
    public static string Normalize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        JsonArray items;
        try { items = JsonNode.Parse(json) as JsonArray ?? throw new FormatException(); }
        catch (Exception exc) when (exc is JsonException or FormatException) { throw new FormatException("Provedores de IA: o JSON precisa ser uma lista."); }
        if (items.Count > 12) throw new FormatException("Provedores de IA: use no máximo 12.");
        var output = new JsonArray();
        var seen = new HashSet<string>();
        foreach (var item in items.OfType<JsonObject>())
        {
            var id = item["id"]?.ToString() ?? "";
            if (!IdPattern().IsMatch(id) || Reserved.Contains(id)) throw new FormatException($"Provedores de IA: id inválido ({id}). Use letras minúsculas, números, _ ou -.");
            if (!seen.Add(id)) throw new FormatException($"Provedores de IA: id repetido ({id}).");
            var preset = Preset(id);
            var clean = new JsonObject { ["id"] = id };
            if (item["enabled"] is JsonValue e && e.TryGetValue<bool>(out var on)) clean["enabled"] = on;
            if (item["models"] is JsonArray models && id != TokenHarbor)
            {
                var names = ParseModels(string.Join(",", models.Select(x => x?.ToString() ?? "")));
                if (names.Count > MaxModels || names.Any(n => n.Length > 100 || !ModelPattern().IsMatch(n)))
                    throw new FormatException($"Provedores de IA ({id}): use até {MaxModels} modelos, só com letras, números e . : / _ -");
                clean["models"] = new JsonArray(names.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
            }
            if (item["vision"] is JsonValue v && v.TryGetValue<bool>(out var vision)) clean["vision"] = vision;
            if (item["decisions"] is JsonValue dv && dv.TryGetValue<bool>(out var decisions)) clean["decisions"] = decisions;
            if (item["general"] is JsonValue gv && gv.TryGetValue<bool>(out var general)) clean["general"] = general;
            if (item["calibrate"] is JsonValue cv && cv.TryGetValue<bool>(out var calibrate)) clean["calibrate"] = calibrate;
            var mode = item["json_mode"]?.ToString() ?? "";
            if (mode.Length > 0)
            {
                if (!Modes.Contains(mode)) throw new FormatException($"Provedores de IA ({id}): modo de JSON inválido ({mode}).");
                clean["json_mode"] = mode;
            }
            if (preset is null)
            {
                var url = item["base_url"]?.ToString() ?? "";
                if (!ValidBaseUrl(url)) throw new FormatException($"Provedores de IA ({id}): informe a URL base (https://…; http só para localhost).");
                clean["base_url"] = url.TrimEnd('/');
                clean["name"] = item["name"]?.ToString() is { Length: > 0 } nm ? nm[..Math.Min(nm.Length, 40)] : id;
                if (item["local"] is JsonValue lv && lv.TryGetValue<bool>(out var local)) clean["local"] = local;
            }
            if (item["limits"] is JsonObject limits)
            {
                var cleanLimits = new JsonObject();
                foreach (var key in new[] { "rpm", "rpd", "tpm", "tpd", "context" })
                    if (limits[key] is JsonValue lim && lim.TryGetValue<int>(out var number))
                    {
                        if (number < 0 || number > 2_000_000_000) throw new FormatException($"Provedores de IA ({id}): limite inválido ({key}).");
                        cleanLimits[key] = number;
                    }
                if (cleanLimits.Count > 0) clean["limits"] = cleanLimits;
            }
            output.Add(clean);
        }
        return output.ToJsonString();
    }

    /// <summary>Prefixo dos campos de chave na tela e na API de configurações (<c>provider_key_mistral</c>...).</summary>
    public const string KeyFieldPrefix = "provider_key_";

    /// <summary>Os limites em uma linha, para a tela ("30/min · 1.000/dia · 8.000 tokens/min").</summary>
    public static string Describe(AiProviderLimits limits, bool local = false)
    {
        var pt = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");
        var parts = new List<string>();
        if (limits.Rpm > 0) parts.Add($"{limits.Rpm.ToString("N0", pt)}/min");
        if (limits.Rpd > 0) parts.Add($"{limits.Rpd.ToString("N0", pt)}/dia{(limits.DailyShared ? " (todos os modelos)" : "")}");
        if (limits.Tpm > 0) parts.Add($"{limits.Tpm.ToString("N0", pt)} tokens/min");
        if (limits.Tpd > 0) parts.Add($"{limits.Tpd.ToString("N0", pt)} tokens/dia");
        if (limits.ContextTokens > 0) parts.Add($"pedido até {limits.ContextTokens.ToString("N0", pt)} tokens");
        if (parts.Count == 0) return local ? "sem limite (roda neste computador)" : "sem limite conhecido";
        return string.Join(" · ", parts);
    }

    public static bool IsValidId(string id) => IdPattern().IsMatch(id) && !Reserved.Contains(id);

    public static bool ValidBaseUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme == Uri.UriSchemeHttps) return true;
        return uri.Scheme == Uri.UriSchemeHttp && (uri.IsLoopback || uri.Host == "localhost");
    }

    /// <summary>
    /// JSON a guardar a partir do que a tela mostra, na ordem dela. De uma predefinição guarda só o que o usuário mudou (assim o app
    /// acompanha os valores novos quando eles melhoram); de um provedor personalizado, tudo.
    /// </summary>
    public static string Serialize(IEnumerable<AiProviderEntry> entries)
    {
        var array = new JsonArray();
        foreach (var e in entries)
        {
            var preset = Preset(e.Id);
            var item = new JsonObject { ["id"] = e.Id, ["enabled"] = e.Enabled };
            if (e.Id != TokenHarbor && (preset is null || !e.Models.SequenceEqual(preset.Models)))
                item["models"] = new JsonArray(e.Models.Select(m => (JsonNode?)JsonValue.Create(m)).ToArray());
            if (preset is null || e.Vision != preset.Vision) item["vision"] = e.Vision;
            if (e.UseForDecisions != (preset?.UseForDecisions ?? true)) item["decisions"] = e.UseForDecisions;
            if (e.UseForGeneral != (preset?.UseForGeneral ?? true)) item["general"] = e.UseForGeneral;
            if (e.Calibrate != (preset?.Calibrate ?? false)) item["calibrate"] = e.Calibrate;
            if (preset is null || e.JsonMode != preset.JsonMode) item["json_mode"] = e.JsonMode;
            var baseLimits = preset?.Limits ?? new AiProviderLimits();
            var limits = new JsonObject();
            if (e.Limits.Rpm != baseLimits.Rpm) limits["rpm"] = e.Limits.Rpm;
            if (e.Limits.Rpd != baseLimits.Rpd) limits["rpd"] = e.Limits.Rpd;
            if (e.Limits.Tpm != baseLimits.Tpm) limits["tpm"] = e.Limits.Tpm;
            if (e.Limits.Tpd != baseLimits.Tpd) limits["tpd"] = e.Limits.Tpd;
            if (e.Limits.ContextTokens != baseLimits.ContextTokens) limits["context"] = e.Limits.ContextTokens;
            if (limits.Count > 0) item["limits"] = limits;
            if (preset is null)
            {
                item["base_url"] = e.BaseUrl;
                item["name"] = e.Name;
                item["local"] = e.Local;
            }
            array.Add(item);
        }
        return array.ToJsonString();
    }
}
