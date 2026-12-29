using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Odradek.Core.Ai;

/// <summary>Resultado de descarregar o modelo local da memória.</summary>
public sealed record LocalUnloadResult(int Unloaded, string Message);

/// <summary>Resultado do botão Testar de um provedor.</summary>
public sealed record ProviderTestResult(bool Ok, string Message, TimeSpan Elapsed);

/// <summary>Provedor, modelo e chave de uma chamada (a chave vem do Cofre; nunca vai para log).</summary>
/// <param name="Pinned">Só este provedor e este modelo, sem cadeia, sem modelos de reserva e sem a trava de finalidade (a medição em sombra).</param>
/// <param name="Interactive">Tem uma pessoa esperando (o Assistente): os de reserva entram do mais rápido para o mais lento, sem repetir com mais tokens um modelo que devolveu texto vazio.</param>
public sealed record AiCall(string Provider, string Model, string ApiKey, AiPurpose Purpose = AiPurpose.General, bool Pinned = false, bool Interactive = false);

/// <summary>
/// Para que serve a chamada. As <b>decisões</b> (triagem e resgate da candidatura) e as <b>demais funções</b> (Assistente, cartas, filtros, currículo,
/// preenchimento de formulário) têm listas de provedores próprias, ligadas e desligadas em Configurações › Contas e chaves.
/// </summary>
public enum AiPurpose { General, Decision }

/// <summary>Ajustes do transporte de IA. Os padrões são os do Python; os testes trocam pausa e relógio.</summary>
public sealed class AiClientOptions
{
    /// <summary>Modelos gratuitos tentados depois do configurado (só Gemini). <c>AI_FALLBACK_MODELS</c> substitui; vazio desliga.</summary>
    public IReadOnlyList<string> FallbackModels { get; init; } = EnvList("AI_FALLBACK_MODELS") ?? ["gemini-3.8-flash"];

    /// <summary>Pausa antes de cada nova rodada da cadeia quando só houve falha passageira. <c>AI_TRANSIENT_RETRIES</c> limita.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = EnvRetryDelays();

    /// <summary>Com gente esperando (<see cref="AiCall.Interactive"/>): se o modelo da vez não respondeu neste prazo, o próximo é chamado em paralelo e vale quem responder primeiro (o outro é cancelado). Zero desliga.</summary>
    public TimeSpan HedgeAfter { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan Cooldown { get; init; } = TimeSpan.FromSeconds(90);
    public TimeSpan GoneCooldown { get; init; } = TimeSpan.FromHours(6);
    public TimeSpan TokenHarborCache { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Quanto tempo o modelo local (Ollama) fica na memória sem ser usado antes de o app mandar descarregá-lo. Zero desliga.</summary>
    public TimeSpan LocalIdle { get; init; } = TimeSpan.FromMinutes(5);
    public Func<TimeSpan, CancellationToken, Task> Pause { get; init; } = (span, ct) => Task.Delay(span, ct);
    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    private static List<string>? EnvList(string name)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return raw is null ? null : raw.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
    }

    private static TimeSpan[] EnvRetryDelays()
    {
        TimeSpan[] all = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(15)];
        var raw = Environment.GetEnvironmentVariable("AI_TRANSIENT_RETRIES");
        if (string.IsNullOrWhiteSpace(raw)) return all;
        return int.TryParse(raw.Trim(), out var rounds) ? all.Take(Math.Max(0, rounds)).ToArray() : all;
    }
}

/// <summary>
/// Único ponto de chamada HTTP para os provedores de IA (porte de <c>ai_client.py</c>): Gemini e OpenAI como principal e, depois dele,
/// os provedores gratuitos compatíveis com o Chat Completions (Mistral, NVIDIA, Groq, OpenRouter, TokenHarbor, Ollama local), em ordem.
/// Troca de modelo em sobrecarga, cooldown por modelo, limites por provedor, rodadas com espera e reparo de JSON.
/// </summary>
public sealed partial class AiClient
{
    public const string TokenHarbor = AiProviders.TokenHarbor;
    public const string TokenHarborEndpoint = "https://tokenharbor.ai/v1/chat/completions";
    private static readonly HashSet<int> QuotaStatuses = [401, 403, 429, 502, 503, 504];
    private static readonly HashSet<int> FallbackStatuses = [429, 500, 502, 503, 504, 404, 402];
    private static readonly HashSet<int> TransientStatuses = [500, 502, 503, 504];
    private const int RateLimit = 429;
    private const int Gone = 404;
    private const int PaymentRequired = 402;
    private const int LocalTimeoutFactor = 4;
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly HttpClient _http;
    private readonly UsageTracker? _usage;
    private readonly Func<(string Key, IReadOnlyList<string> Models)>? _tokenHarborSource;
    private readonly Func<IReadOnlyList<AiProviderRuntime>>? _providersSource;
    private readonly Func<AiPurpose, bool>? _primaryScope;
    private readonly AiClientOptions _options;
    private readonly Dictionary<(string, string), DateTime> _cooldown = [];
    private readonly object _gate = new();
    private readonly SemaphoreSlim _localGate = new(1, 1);
    private (DateTime Until, IReadOnlyList<AiProviderRuntime> Value)? _extrasCache;
    private readonly HashSet<(string Root, string Model)> _localLoaded = [];
    private DateTime _localLastUse;
    private Timer? _idleTimer;

    /// <summary>Contadores de chamadas e tokens de cada provedor da cadeia (limites gratuitos respeitados antes de chamar).</summary>
    public ProviderBudget Budget { get; }

    /// <param name="tokenHarborSource">Forma antiga: só a chave e os modelos do TokenHarbor. Ignorada quando <paramref name="providers"/> existe.</param>
    /// <param name="providers">Provedores extras (depois do principal), em ordem, com a chave já lida do Cofre.</param>
    public AiClient(HttpClient http, UsageTracker? usage = null, Func<(string Key, IReadOnlyList<string> Models)>? tokenHarborSource = null, AiClientOptions? options = null,
        Func<IReadOnlyList<AiProviderRuntime>>? providers = null, Func<AiPurpose, bool>? primaryScope = null)
    {
        _primaryScope = primaryScope;
        _http = http;
        _usage = usage;
        _tokenHarborSource = tokenHarborSource;
        _providersSource = providers;
        _options = options ?? new AiClientOptions();
        Budget = new ProviderBudget(_options.UtcNow);
    }

    /// <summary>HttpClient sem o limite global de 100 s: cada chamada impõe o próprio prazo.</summary>
    public static HttpClient CreateHttp() => new() { Timeout = Timeout.InfiniteTimeSpan };

    // ---------------------------------------------------------------- API pública

    public Task<string> TextAsync(string prompt, AiCall call, int maxOutputTokens = 450, double temperature = 0.2, int timeoutSeconds = 60,
        Action<string>? onModel = null, CancellationToken ct = default) =>
        WithFallbackAsync(call, async (provider, model, token) =>
        {
            // Resposta vazia não é resposta: modelo de raciocínio gasta o limite de saída pensando e devolve texto vazio. Uma segunda tentativa
            // com limite maior cobre esse caso; se ainda vier vazio, a cadeia segue para o próximo modelo em vez de entregar "nada" ao chamador.
            var tokens = maxOutputTokens;
            for (var attempt = 0; ; attempt++)
            {
                var reply = await RequestAsync(prompt, provider, model, CredentialsFor(provider, call), tokens,
                    provider is "openai" ? null : temperature, timeoutSeconds, null, null, true, token);
                if (reply.Text.Length > 0) return reply.Text;
                if (attempt == 0 && reply.Truncated && !call.Interactive) // com gente esperando, o próximo modelo é melhor que mais um minuto de raciocínio no mesmo
                {
                    tokens = Math.Min(tokens * 4, 8192);
                    continue;
                }
                throw new AiResponseException(reply.Truncated ? $"IA indisponível: resposta vazia (saída esgotada em {tokens} tokens)." : "IA indisponível: resposta vazia.");
            }
        }, onModel, ct, new CallShape(ProviderBudget.Estimate(prompt, maxOutputTokens, false), false));

    /// <summary>
    /// Como <see cref="JsonAsync"/>, com uma imagem junto (PNG/JPEG). Os provedores da cadeia que aceitam imagem entram depois do principal, com a
    /// imagem no formato do Chat Completions; os que não aceitam são pulados, e um modelo que recusa a imagem falha e a cadeia segue.
    /// </summary>
    public Task<JsonObject> VisionJsonAsync(string prompt, byte[] image, string mimeType, JsonObject schema, AiCall call, int maxOutputTokens = 2048,
        double temperature = 0.0, int timeoutSeconds = 90, Action<string>? onModel = null, CancellationToken ct = default) =>
        WithFallbackAsync(call, (provider, model, token) => JsonOnceAsync(prompt, schema, provider, model, CredentialsFor(provider, call), maxOutputTokens,
            temperature, null, timeoutSeconds, token, (image, mimeType)), onModel, ct, new CallShape(ProviderBudget.Estimate(prompt, maxOutputTokens, true), true));

    /// <summary>
    /// JSON estruturado pela cadeia. Com <paramref name="accept"/>, cada resposta passa por ele: se devolver um motivo, a resposta é recusada e a
    /// cadeia segue para o próximo modelo (um modelo pequeno que "responde" sem fazer o trabalho não decide por quem tem cota). Com
    /// <paramref name="reserve"/> falso, só o provedor principal e os modelos dele são usados (nada de provedores de reserva).
    /// </summary>
    public Task<JsonObject> JsonAsync(string prompt, JsonObject schema, AiCall call, int maxOutputTokens = 4096, double temperature = 0.0,
        int? thinkingBudget = null, int timeoutSeconds = 90, Action<string>? onModel = null, CancellationToken ct = default, Func<JsonObject, string?>? accept = null,
        bool reserve = true) =>
        WithFallbackAsync(call, async (provider, model, token) =>
        {
            var reply = await JsonOnceAsync(prompt, schema, provider, model, CredentialsFor(provider, call), maxOutputTokens,
                temperature, thinkingBudget, timeoutSeconds, token);
            if (FindExtra(provider.ToLowerInvariant().Trim())?.Entry.Calibrate == true)
            {
                AiCalibration.Repair(schema, reply, prompt);
                if (AiCalibration.OutputProblem(schema, reply) is { Length: > 0 } defect) throw new AiResponseException(RejectedPrefix + defect);
            }
            if (accept?.Invoke(reply) is { Length: > 0 } reason) throw new AiResponseException(RejectedPrefix + reason);
            return reply;
        }, onModel, ct, new CallShape(ProviderBudget.Estimate(prompt, maxOutputTokens, false) + schema.ToJsonString().Length / 4, false), reserve);

    private const string RejectedPrefix = "resposta rejeitada: ";

    /// <summary>"mistral/modelo" (rótulo devolvido por <c>onModel</c> quando um provedor da cadeia respondeu) vira (mistral, modelo).</summary>
    public static (string Provider, string Model) SplitModelLabel(string provider, string label)
    {
        var parts = (label ?? "").Split('/', 2);
        return parts.Length == 2 && parts[1].Length > 0 && AiProviders.IsKnownId(parts[0]) ? (parts[0], parts[1]) : (provider, label ?? "");
    }

    /// <summary>Tamanho estimado do pedido e se leva imagem: o que a cadeia precisa para pular provedores que não comportam o pedido.</summary>
    private readonly record struct CallShape(long Tokens, bool Vision);

    public static List<string> ParseModelList(string? raw) =>
        (raw ?? "").Replace("\n", ",").Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).Distinct().ToList();

    /// <summary>Estrutura em modo estrito: todo objeto fecha as propriedades e as exige todas (exigência da OpenAI, inofensivo no Gemini).</summary>
    public static JsonObject Strictify(JsonObject schema) => (JsonObject)Walk(schema)!;

    private static JsonNode? Walk(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var copy = new JsonObject();
                foreach (var (key, value) in obj) copy[key] = Walk(value);
                if (copy["type"] is JsonValue type && type.GetValueKind() == JsonValueKind.String && type.GetValue<string>() == "object" && copy["properties"] is JsonObject props)
                {
                    copy["additionalProperties"] = false;
                    copy["required"] = new JsonArray(props.Select(kv => (JsonNode?)JsonValue.Create(kv.Key)).ToArray());
                }
                return copy;
            }
            case JsonArray array:
                return new JsonArray(array.Select(Walk).ToArray());
            default:
                return node?.DeepClone();
        }
    }

    // ---------------------------------------------------------------- provedores da cadeia, cooldown e cadeia de modelos

    /// <summary>Provedores usáveis depois do principal (ligados, com modelo e chave), na ordem do usuário. Relidos a cada 30 s.</summary>
    private IReadOnlyList<AiProviderRuntime> ExtraProviders()
    {
        lock (_gate)
            if (_extrasCache is { } cached && cached.Until > _options.UtcNow()) return cached.Value;
        IReadOnlyList<AiProviderRuntime> value;
        try
        {
            if (_providersSource is not null) value = _providersSource().Where(r => r.Usable).ToList();
            else if (_tokenHarborSource is not null)
            {
                var (key, models) = _tokenHarborSource();
                var entry = AiProviders.Preset(TokenHarbor)! with { Models = models ?? [] };
                value = new AiProviderRuntime(entry, (key ?? "").Trim()) is { Usable: true } legacy ? [legacy] : [];
            }
            else value = [];
        }
        catch (Exception) { value = []; }
        lock (_gate) _extrasCache = (_options.UtcNow() + _options.TokenHarborCache, value);
        return value;
    }

    /// <summary>O provedor de reserva (ou local) liberado com esse id, com a chave guardada; nulo se estiver desligado ou sem chave.</summary>
    public AiProviderRuntime? ProviderRuntime(string id) => FindExtra(id.ToLowerInvariant().Trim());

    private AiProviderRuntime? FindExtra(string provider) => ExtraProviders().FirstOrDefault(r => r.Entry.Id == provider);

    /// <summary>Descarta a leitura guardada (chave ou ordem nova no painel: a próxima leitura é de verdade).</summary>
    public void ResetProviderCache() { lock (_gate) _extrasCache = null; }

    public void ResetTokenHarborCache() => ResetProviderCache();

    /// <summary>Os provedores extras que respondem agora, para a tela de uso mostrar.</summary>
    public IReadOnlyList<AiProviderRuntime> ActiveExtras() => ExtraProviders();

    private bool CoolingDown(string provider, string model)
    {
        lock (_gate) return _cooldown.TryGetValue((provider, model), out var until) && until > _options.UtcNow();
    }

    private void StartCooldown(string provider, string model, TimeSpan span)
    {
        lock (_gate) _cooldown[(provider, model)] = _options.UtcNow() + span;
    }

    private TimeSpan CooldownLeft(string provider, string model)
    {
        lock (_gate) return _cooldown.TryGetValue((provider, model), out var until) && until > _options.UtcNow() ? until - _options.UtcNow() : TimeSpan.Zero;
    }

    /// <summary>
    /// Pausa a partir da qual o modelo nem é chamado: cota do dia (o Gemini diz quanto falta), 402/410, resposta vazia. Pausas curtas (limite do minuto, queda)
    /// só mandam o modelo para o fim da cadeia, como antes.
    /// </summary>
    public static readonly TimeSpan LongCooldown = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Quanto falta para o provedor principal voltar, quando todos os modelos dele estão numa pausa longa (cota do dia esgotada, por exemplo); nulo se algum
    /// ainda pode ser chamado. Serve para quem só pode ser decidido pelo principal esperar até lá sem chamá-lo à toa.
    /// </summary>
    public TimeSpan? PrimaryWait(string provider, string model)
    {
        provider = provider.ToLowerInvariant().Trim();
        var left = ModelChain(provider, model).Select(m => CooldownLeft(provider, m)).ToList();
        return left.Count > 0 && left.All(l => l >= LongCooldown) ? left.Min() : null;
    }

    /// <summary>Modelo configurado primeiro; fallbacks depois; quem falhou há pouco vai para o fim.</summary>
    public List<string> ModelChain(string provider, string model)
    {
        provider = provider.ToLowerInvariant().Trim();
        if (provider != "gemini") return [model];
        var chain = new[] { model }.Concat(_options.FallbackModels.Where(m => !string.Equals(m, model, StringComparison.OrdinalIgnoreCase))).Distinct().ToList();
        return chain.Where(m => !CoolingDown(provider, m)).Concat(chain.Where(m => CoolingDown(provider, m))).ToList();
    }

    private static bool ShouldFallBack(AiException exc) =>
        exc is AiResponseException or SkippedException || exc.Transient || (exc.HttpStatus is { } s && FallbackStatuses.Contains(s));

    private static bool IsTransient(AiException exc) => exc.Transient || (exc.HttpStatus is { } s && TransientStatuses.Contains(s));

    private static bool WorthAnotherRound(List<AiException> errors) =>
        errors.Any(IsTransient) && errors.All(e => IsTransient(e) || e.HttpStatus == RateLimit);

    private static string FailureLabel(AiException exc) =>
        exc is SkippedException skipped ? $"pulado: {skipped.Detail}"
        : exc is AiResponseException rejected ? (rejected.Message.StartsWith(RejectedPrefix, StringComparison.Ordinal) ? rejected.Message : "resposta inutilizável")
        : exc.HttpStatus == PaymentRequired ? $"HTTP 402: {Text.Take(exc.Message[(exc.Message.IndexOf("): ", StringComparison.Ordinal) + 3 is var at and > 2 ? at : 0)..], 300)}"
        : exc.HttpStatus is >= 500 and var server ? $"HTTP {server}{ServerReason(exc.Message)}" // o motivo do provedor ("The model is overloaded"), que só "HTTP 503" escondia
        : exc.HttpStatus is { } s ? $"HTTP {s}"
        : exc.Message.Length > 0 ? Text.Take(exc.Message.Replace("IA indisponível: ", ""), 160) : exc.GetType().Name; // o motivo (tempo esgotado, limite da conta...), não o nome da classe

    /// <summary>": motivo" que o provedor deu num erro 5xx (a parte depois de "(HTTP n): " da mensagem), ou vazio quando ele não explicou.</summary>
    private static string ServerReason(string message)
    {
        var at = message.IndexOf("): ", StringComparison.Ordinal);
        var reason = at < 0 ? "" : message[(at + 3)..].Trim();
        return reason.Length == 0 || reason.StartsWith("O provedor não retornou", StringComparison.Ordinal) ? "" : ": " + Text.Take(reason, 160);
    }

    // ---------------------------------------------------------------- velocidade observada (para quem tem gente esperando)

    private const double SlowFailureSeconds = 10, LatencyWeight = 0.5;
    private readonly Dictionary<(string Provider, string Model), double> _latency = new();

    private void NoteLatency(string provider, string model, double seconds)
    {
        lock (_gate)
            _latency[(provider, model)] = _latency.TryGetValue((provider, model), out var before) ? before * (1 - LatencyWeight) + seconds * LatencyWeight : seconds;
    }

    /// <summary>Segundos esperados de um modelo: o medido (média móvel) ou, sem medida, um palpite pelo tipo (programa local de agente 40 s, modelo local 60 s, nuvem 8 s).</summary>
    private double ExpectedSeconds(string provider, string model)
    {
        lock (_gate) if (_latency.TryGetValue((provider, model), out var seen)) return seen;
        return FindExtra(provider)?.Entry is { } entry ? entry.Cli ? 40 : entry.Local ? 60 : 8 : 8;
    }

    /// <summary>O app pulou o provedor sem chamá-lo (limite do dia ou do minuto, pedido grande demais, sem visão).</summary>
    private sealed class SkippedException(BudgetSkip kind, string detail) : AiUnavailableException($"pulado: {detail}")
    {
        public BudgetSkip Kind { get; } = kind;
        public string Detail { get; } = detail;
    }

    private string CredentialsFor(string callProvider, AiCall primary) =>
        callProvider == primary.Provider.ToLowerInvariant().Trim() ? primary.ApiKey : FindExtra(callProvider)?.Key ?? "";

    /// <summary>Quanto esperar antes de tentar o modelo de novo: o que o provedor pediu, a virada do dia (cota diária) ou o padrão.</summary>
    private TimeSpan CooldownFor(AiException exc)
    {
        if (exc.HttpStatus is Gone or PaymentRequired) return _options.GoneCooldown; // 402: sem crédito ou plano ativo; insistir a cada 90 s só gasta chamadas
        if (exc.RetryAfter is { } wait && wait > TimeSpan.Zero) return TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds + 1, TimeSpan.FromHours(24).TotalSeconds));
        if (exc.DailyQuota) return Budget.UntilTomorrow() + TimeSpan.FromSeconds(30);
        if (exc is AiResponseException && exc.Message.Contains("resposta vazia", StringComparison.Ordinal)) return TimeSpan.FromMinutes(30); // modelo de raciocínio que não cabe no limite de saída: insistir só gasta minutos
        return _options.Cooldown;
    }

    private async Task<T> WalkChainAsync<T>(AiCall call, Func<string, string, CancellationToken, Task<T>> attempt, Action<string>? onModel, bool extras, CallShape shape, CancellationToken ct)
    {
        var primary = call.Provider.ToLowerInvariant().Trim();
        // O provedor principal também pode ficar de fora de uma finalidade (Configurações › Contas e chaves): então a cadeia começa pelos de reserva liberados.
        var primaryOn = call.Pinned || (_primaryScope?.Invoke(call.Purpose) ?? true);
        if (call.Pinned) extras = false;
        var chain = call.Pinned ? [(Provider: primary, Name: call.Model)] : primaryOn ? ModelChain(call.Provider, call.Model).Select(name => (Provider: primary, Name: name)).ToList() : [];
        var extrasLoaded = !extras;
        List<(string Provider, string Name)> LoadExtras()
        {
            // Quem está em pausa (402 sem plano, 410, cota do dia) vai para o fim da cadeia inteira, não só dentro do próprio provedor.
            var added = ExtraProviders().Where(r => r.Entry.Id != primary && r.Entry.Allows(call.Purpose)).SelectMany(r => r.Entry.Models.Select(m => (r.Entry.Id, m))).ToList();
            if (call.Interactive) added = added.OrderBy(c => ExpectedSeconds(c.Id, c.m)).ToList(); // estável: empates ficam na ordem que o usuário escolheu
            return added.Where(c => !CoolingDown(c.Id, c.m)).Concat(added.Where(c => CoolingDown(c.Id, c.m))).ToList();
        }
        if (!primaryOn && extras)
        {
            extrasLoaded = true;
            chain.AddRange(LoadExtras());
        }
        else if (call.Interactive && extras && !call.Pinned && chain.Count > 0 && chain.All(c => CoolingDown(c.Provider, c.Name)))
        {
            // Com gente esperando, um principal que acabou de falhar (cota do dia, queda) não vai primeiro: perderia uma ida e volta por pergunta.
            extrasLoaded = true;
            var added = LoadExtras();
            chain = [.. added.Where(c => !CoolingDown(c.Provider, c.Name)), .. chain, .. added.Where(c => CoolingDown(c.Provider, c.Name))];
        }
        if (chain.Count == 0)
            throw new AiUnavailableException(call.Purpose == AiPurpose.Decision
                ? "IA indisponível: nenhum provedor está liberado para a triagem e o resgate (Configurações › Contas e chaves)."
                : "IA indisponível: nenhum provedor está liberado para as demais funções (Configurações › Contas e chaves).");
        var failures = new List<(string Label, AiException Error)>();
        var weighed = new List<AiException>();

        async Task<T> InvokeAsync(string provider, string candidate, CancellationToken token)
        {
            if ((provider != primary || call.Pinned) && FindExtra(provider) is { } runtime)
            {
                var (kind, detail) = Budget.Check(runtime.Entry, candidate, shape.Tokens, shape.Vision);
                if (kind != BudgetSkip.None) throw new SkippedException(kind, detail) { Transient = kind == BudgetSkip.Minute };
            }
            // Em pausa longa (cota do dia, sem crédito): chamar de novo só devolve outro 429 e ainda conta no limite do minuto do provedor.
            if (CooldownLeft(provider, candidate) is var left && left >= LongCooldown)
                throw new SkippedException(BudgetSkip.Daily, $"em pausa até {DateTime.Now.Add(left):HH:mm}");
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                var value = await attempt(provider, candidate, token);
                NoteLatency(provider, candidate, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds);
                return value;
            }
            catch (Exception) when (!token.IsCancellationRequested && System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds > SlowFailureSeconds)
            {
                NoteLatency(provider, candidate, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds * 2); // falhou depois de muito tempo: vai para o fim da fila de quem tem gente esperando
                throw;
            }
        }

        void Record(string provider, string candidate, AiException exc)
        {
            failures.Add((provider == primary ? candidate : $"{provider}/{candidate}", exc));
            if (provider == primary || IsTransient(exc) || exc.HttpStatus == RateLimit) weighed.Add(exc);
            if (exc is not AiResponseException and not SkippedException)
            {
                var rest = CooldownFor(exc);
                // Provedor de reserva que estourou o prazo ou caiu (sem status HTTP): com a pausa curta ele era chamado de novo em cada rodada de repetição
                // (21/12/2026: openrouter/free, 4 rodadas x 90 s = 405 s por vaga na fila, com os 3 workers presos). A pausa longa o tira das rodadas
                // seguintes e das outras vagas até ele se recuperar.
                if (provider != primary && exc.Transient && exc.HttpStatus is null && rest <= LongCooldown) rest = LongCooldown + TimeSpan.FromSeconds(1);
                StartCooldown(provider, candidate, rest);
                if (exc.DailyQuota && FindExtra(provider) is { } limited) Budget.ExhaustToday(limited.Entry, candidate);
            }
        }

        AiException Exhausted(AiException last)
        {
            var summary = string.Join("; ", failures.Select(f => $"{f.Label}: {FailureLabel(f.Error)}"));
            var message = $"IA indisponível: nenhum modelo respondeu ({summary}).";
            var status = failures.Select(f => f.Error.HttpStatus).LastOrDefault(s => s is not null);
            AiException final = last is AiResponseException
                ? new AiResponseException(message, last)
                : new AiUnavailableException(message, last) { HttpStatus = status };
            final.ChainTransient = WorthAnotherRound(weighed);
            return final;
        }

        var index = 0;
        while (index < chain.Count)
        {
            var (provider, candidate) = chain[index];
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var runs = new List<(Task<T> Task, string Provider, string Name)> { (InvokeAsync(provider, candidate, linked.Token), provider, candidate) };
            // Com gente esperando, o modelo lento não segura a resposta: passado o prazo, o próximo da cadeia corre junto.
            var hedge = call.Interactive && !call.Pinned && _options.HedgeAfter > TimeSpan.Zero && (index + 1 < chain.Count || !extrasLoaded);
            var consumed = 1;
            var pending = runs;
            AiException? last = null;
            try
            {
                if (hedge && await Task.WhenAny(runs[0].Task, Task.Delay(_options.HedgeAfter, ct)) != runs[0].Task)
                {
                    if (index + 1 >= chain.Count && !extrasLoaded)
                    {
                        extrasLoaded = true;
                        chain.AddRange(LoadExtras());
                    }
                    if (index + 1 < chain.Count)
                    {
                        var (nextProvider, nextName) = chain[index + 1];
                        runs.Add((InvokeAsync(nextProvider, nextName, linked.Token), nextProvider, nextName));
                        consumed = 2;
                    }
                }
                pending = runs.ToList();
                while (pending.Count > 0)
                {
                    var finished = await Task.WhenAny(pending.Select(r => r.Task));
                    var run = pending.First(r => r.Task == finished);
                    pending.Remove(run);
                    try
                    {
                        var value = await finished;
                        if (run.Task != runs[0].Task) NoteLatency(runs[0].Provider, runs[0].Name, _options.HedgeAfter.TotalSeconds * 2); // o lento perdeu a corrida
                        linked.Cancel();
                        onModel?.Invoke(run.Provider == primary ? run.Name : $"{run.Provider}/{run.Name}");
                        return value;
                    }
                    catch (AiException exc)
                    {
                        // Falha de um provedor da cadeia (chave, permissão, limite) não mascara o erro do provedor principal.
                        if (run.Provider == primary && !ShouldFallBack(exc)) throw;
                        Record(run.Provider, run.Name, exc);
                        last = exc;
                    }
                }
            }
            finally
            {
                linked.Cancel();
                foreach (var run in pending) _ = run.Task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); // o cancelado não deixa exceção sem observar
            }
            index += consumed;
            if (index >= chain.Count && !extrasLoaded)
            {
                extrasLoaded = true;
                chain.AddRange(LoadExtras());
            }
            if (index >= chain.Count) throw Exhausted(last!);
        }
        throw new AiUnavailableException("IA indisponível: nenhum modelo respondeu.");
    }

    /// <summary>Passa pela cadeia; se todas as falhas foram passageiras, espera (com jitter) e repete.</summary>
    private async Task<T> WithFallbackAsync<T>(AiCall call, Func<string, string, CancellationToken, Task<T>> attempt, Action<string>? onModel, CancellationToken ct, CallShape shape, bool extras = true)
    {
        var delays = _options.RetryDelays;
        for (var round = 0; round <= delays.Count; round++)
        {
            try { return await WalkChainAsync(call, attempt, onModel, extras, shape, ct); }
            catch (AiException exc) when (round < delays.Count && exc.ChainTransient)
            {
                await _options.Pause(delays[round] * (0.75 + Random.Shared.NextDouble() * 0.5), ct); // workers paralelos não voltam em sincronia
            }
        }
        throw new AiUnavailableException("IA indisponível: nenhum modelo respondeu.");
    }

    // ---------------------------------------------------------------- modelo local na memória

    /// <summary>Endereço do Ollama sem o <c>/v1</c> (a API nativa, onde o descarregamento existe).</summary>
    private static string OllamaRoot(AiProviderEntry entry)
    {
        var url = entry.BaseUrl.TrimEnd('/');
        return url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? url[..^3] : url;
    }

    private static string BareName(string model) => model.EndsWith(":latest", StringComparison.OrdinalIgnoreCase) ? model[..^7] : model;

    /// <summary>Marca o uso do modelo local e rearma o relógio: sem novas chamadas por <see cref="AiClientOptions.LocalIdle"/>, ele é descarregado.</summary>
    private void NoteLocalUse(AiProviderEntry entry, string model)
    {
        if (_options.LocalIdle <= TimeSpan.Zero) return;
        lock (_gate)
        {
            _localLoaded.Add((OllamaRoot(entry), model));
            _localLastUse = _options.UtcNow();
            _idleTimer ??= new Timer(_ => { _ = UnloadIfIdleAsync(); }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _idleTimer.Change(_options.LocalIdle, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Chamado pelo relógio: descarrega se o modelo local está parado há <see cref="AiClientOptions.LocalIdle"/>; senão espera o resto.</summary>
    internal async Task<bool> UnloadIfIdleAsync()
    {
        TimeSpan wait;
        lock (_gate)
        {
            if (_localLoaded.Count == 0) return false;
            wait = _localLastUse + _options.LocalIdle - _options.UtcNow();
            if (_localLoaded.Count > 0 && _localGate.CurrentCount == 0 && wait <= TimeSpan.Zero) wait = TimeSpan.FromSeconds(30); // ainda respondendo
            if (wait > TimeSpan.Zero)
            {
                _idleTimer?.Change(wait, Timeout.InfiniteTimeSpan);
                return false;
            }
        }
        var result = await UnloadLocalAsync();
        return result.Unloaded > 0;
    }

    /// <summary>
    /// Pede ao Ollama que tire da memória (RAM e placa de vídeo) os modelos locais configurados ou usados por este app que estiverem carregados.
    /// Serve ao botão "Descarregar da memória", ao relógio de ociosidade e ao fechamento do app.
    /// </summary>
    public async Task<LocalUnloadResult> UnloadLocalAsync(CancellationToken ct = default)
    {
        var roots = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        void Want(string root, string model)
        {
            if (!roots.TryGetValue(root, out var set)) roots[root] = set = new(StringComparer.OrdinalIgnoreCase);
            set.Add(BareName(model));
        }
        foreach (var runtime in ExtraProviders().Where(r => r.Entry.Local))
            foreach (var model in runtime.Entry.Models) Want(OllamaRoot(runtime.Entry), model);
        lock (_gate)
        {
            foreach (var (root, model) in _localLoaded) Want(root, model);
            _localLoaded.Clear();
            _idleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        if (roots.Count == 0) return new LocalUnloadResult(0, "Nenhum provedor local está ligado.");

        var unloaded = new List<string>();
        var reachable = false;
        foreach (var (root, wanted) in roots)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var listing = await _http.GetAsync(root + "/api/ps", timeout.Token);
                if (!listing.IsSuccessStatusCode) continue;
                reachable = true;
                var loaded = (JsonNode.Parse(await listing.Content.ReadAsStringAsync(timeout.Token)) as JsonObject)?["models"] as JsonArray ?? [];
                foreach (var item in loaded.OfType<JsonObject>())
                {
                    var name = item["name"]?.ToString() ?? item["model"]?.ToString() ?? "";
                    if (name.Length == 0 || !wanted.Contains(BareName(name))) continue;
                    var body = new JsonObject { ["model"] = name, ["keep_alive"] = 0 };
                    using var request = new HttpRequestMessage(HttpMethod.Post, root + "/api/generate") { Content = new StringContent(body.ToJsonString(Json), Encoding.UTF8, "application/json") };
                    using var response = await _http.SendAsync(request, timeout.Token);
                    if (response.IsSuccessStatusCode) unloaded.Add(name);
                }
            }
            catch (Exception exc) when (exc is HttpRequestException or IOException or OperationCanceledException or JsonException && !ct.IsCancellationRequested) { }
        }
        if (unloaded.Count > 0) return new LocalUnloadResult(unloaded.Count, "Descarregado da memória: " + string.Join(", ", unloaded) + ".");
        return new LocalUnloadResult(0, reachable ? "Nada estava carregado na memória." : "Não consegui falar com o Ollama (ele está rodando?).");
    }

    // ---------------------------------------------------------------- teste de um provedor

    /// <summary>PNG 32×32 (quadrado preto em fundo branco) para conferir se o provedor aceita imagem.</summary>
    private const string TestPngBase64 = "iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAIAAAD8GO2jAAAALUlEQVR42mP4T2PAMGrBqAVD2AIGEsGoBaMWjFowasGoBcPTgtEqc9SCEWQBAKuE93k7oq+mAAAAAElFTkSuQmCC";

    /// <summary>
    /// Uma chamada mínima direto ao provedor (fora da cadeia e dos limites), com o primeiro modelo da lista, para confirmar chave, endereço, modelo e
    /// formato de JSON. Com <paramref name="withImage"/>, repete com uma imagem para confirmar a visão.
    /// </summary>
    public async Task<ProviderTestResult> TestAsync(AiProviderRuntime runtime, bool withImage, CancellationToken ct = default)
    {
        var entry = runtime.Entry;
        var models = entry.Models.Where(m => m.Length > 0).Distinct().ToList();
        if (models.Count == 0) return new ProviderTestResult(false, "Informe pelo menos um modelo.", TimeSpan.Zero);
        if (!entry.Local && !entry.Cli && runtime.Key.Length == 0) return new ProviderTestResult(false, "Cole a chave deste provedor antes de testar.", TimeSpan.Zero);
        // Cada modelo da lista é testado (ao mesmo tempo): um modelo lento ou aposentado não esconde os que funcionam.
        var results = await Task.WhenAll(models.Select(model => TestModelAsync(runtime, model, withImage, ct)));
        if (results.Length == 1) return results[0].Result;
        var worked = results.Count(r => r.Result.Ok);
        var lines = results.Select(r => $"  {(r.Result.Ok ? "✓" : "✗")} {r.Model}: {r.Result.Message}" + (r.Result.Elapsed > TimeSpan.Zero ? $" ({r.Result.Elapsed.TotalSeconds:0.0} s)" : ""));
        return new ProviderTestResult(worked > 0, $"{worked} de {results.Length} modelos responderam:{Environment.NewLine}{string.Join(Environment.NewLine, lines)}", TimeSpan.Zero);
    }

    private const int TestTimeoutSeconds = 40; // o Codex tem prazo próprio (mínimo de 180 s em CliRequestAsync)

    private async Task<(string Model, ProviderTestResult Result)> TestModelAsync(AiProviderRuntime runtime, string model, bool withImage, CancellationToken ct)
    {
        var entry = runtime.Entry;
        var schema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["ok"] = new JsonObject { ["type"] = "boolean" } } };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var key = runtime.Key.Length > 0 ? runtime.Key : "ollama";
            await JsonOnceAsync("Reply with a JSON object where ok is true.", schema, entry.Id, model, key, 512, 0.0, null, TestTimeoutSeconds, ct, null, runtime);
            if (!withImage) return (model, new ProviderTestResult(true, $"Funcionou com {model}.", clock.Elapsed));
            var png = Convert.FromBase64String(TestPngBase64);
            var seen = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["black_square"] = new JsonObject { ["type"] = "boolean" } } };
            var reply = await JsonOnceAsync("Is there a black square in the image? Reply with a JSON object where black_square is true or false.", seen, entry.Id, model, key, 512, 0.0, null, TestTimeoutSeconds, ct, (png, "image/png"), runtime);
            var saw = reply["black_square"] is JsonValue v && v.TryGetValue<bool>(out var yes) && yes;
            return (model, new ProviderTestResult(true, saw ? $"Funcionou com {model}, e a imagem foi entendida." : $"Funcionou com {model}; a imagem foi aceita, mas o modelo não viu o quadrado.", clock.Elapsed));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exc) when (exc.InnerException is OperationCanceledException or TaskCanceledException)
        {
            return (model, new ProviderTestResult(false, $"sem resposta em {TestTimeoutSeconds} s (lento demais para a triagem, que é bem maior que este teste)", clock.Elapsed));
        }
        catch (Exception exc) { return (model, new ProviderTestResult(false, Scrub(exc.Message, runtime.Key), clock.Elapsed)); }
    }

    // ---------------------------------------------------------------- uma chamada HTTP

    private sealed record Reply(string Text, bool Truncated);

    private void Record(string provider, string model, JsonObject? result, bool ok, bool quotaError) =>
        _usage?.Record(provider, model, result, ok, quotaError);

    /// <summary>Nível do modo de JSON de um provedor compatível: 0 = <c>schema</c>, 1 = <c>object</c>, 2 = <c>prompt</c>; <paramref name="downgrade"/> desce.</summary>
    private static int JsonLevel(AiProviderEntry entry, int downgrade) =>
        Math.Min(2, Math.Max(0, Array.IndexOf([AiProviders.ModeSchema, AiProviders.ModeObject, AiProviders.ModePrompt], entry.JsonMode)) + downgrade);

    private static TimeSpan? RetryAfterOf(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta) return delta;
        if (header?.Date is { } date) return date - DateTimeOffset.UtcNow;
        return null;
    }

    /// <summary>
    /// O Gemini não manda <c>Retry-After</c>: diz quanto esperar no corpo (<c>RetryInfo.retryDelay</c>, por exemplo "9322s" na cota do dia, que volta à meia-noite
    /// do Pacífico, e "21s" no limite do minuto).
    /// </summary>
    internal static TimeSpan? RetryDelayOf(string body)
    {
        var match = System.Text.RegularExpressions.Regex.Match(body, "\"retryDelay\"\\s*:\\s*\"(\\d+(?:\\.\\d+)?)s\"");
        return match.Success && double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : null;
    }

    private static readonly string[] DailyHints = ["per day", "perday", "per-day", "daily", "requests per day", "rpd", "tpd"];

    private static bool LooksDaily(string body)
    {
        var text = Text.Take(body, 600).ToLowerInvariant();
        return DailyHints.Any(text.Contains);
    }

    private async Task<Reply> CliRequestAsync(AiProviderRuntime cli, string provider, string prompt, string model, int timeoutSeconds, JsonObject? schema,
        (byte[] Data, string Mime)? image, CancellationToken ct)
    {
        // O agente abre, pensa e fecha: bem mais lento que uma chamada HTTP, então o prazo mínimo é maior.
        var timeout = TimeSpan.FromSeconds(Math.Max(timeoutSeconds, schema is null ? 45 : 180)); // texto livre (Assistente) não precisa do prazo longo da triagem
        Budget.Note(cli.Entry, model, ProviderBudget.Estimate(prompt, 0, image is not null));
        try
        {
            var text = await CodexCli.RunAsync(model, prompt, schema is null ? null : Strictify(schema), cli.Entry.Calibrate, image, timeout, ct);
            Record(provider, model, null, true, false);
            return new Reply(text, false);
        }
        catch (AiException exc) when (exc is not AiResponseException)
        {
            Record(provider, model, null, false, exc.HttpStatus == RateLimit);
            throw;
        }
    }

    private async Task<Reply> RequestAsync(string prompt, string provider, string model, string apiKey, int maxOutputTokens, double? temperature,
        int timeoutSeconds, JsonObject? schema, int? thinkingBudget, bool useSchema, CancellationToken ct, (byte[] Data, string Mime)? image = null, int downgrade = 0,
        AiProviderRuntime? chosen = null)
    {
        provider = provider.ToLowerInvariant().Trim();
        // O Codex instalado no computador não é uma API: roda como programa, sem chave.
        if (provider is not ("gemini" or "openai") && (chosen ?? FindExtra(provider)) is { Entry.Cli: true } cli)
            return await CliRequestAsync(cli, provider, prompt, model, timeoutSeconds, schema, image, ct);
        if (apiKey.Length == 0) throw new AiUnavailableException("IA indisponivel: chave nao configurada.");
        string endpoint;
        JsonObject body;
        string? bearer = null;
        string? googleKey = null;
        AiProviderRuntime? extra = null;
        switch (provider)
        {
            case "openai":
                JsonNode input = image is { } shot
                    ? new JsonArray(new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = new JsonArray(
                            new JsonObject { ["type"] = "input_text", ["text"] = prompt },
                            new JsonObject { ["type"] = "input_image", ["image_url"] = $"data:{shot.Mime};base64,{Convert.ToBase64String(shot.Data)}" }),
                    })
                    : prompt;
                body = new JsonObject { ["model"] = model, ["input"] = input, ["store"] = false, ["max_output_tokens"] = maxOutputTokens };
                if (schema is not null)
                    body["text"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "json_schema", ["name"] = "result", ["strict"] = true, ["schema"] = Strictify(schema) } };
                if (temperature is { } t1 && model.StartsWith("gpt-4", StringComparison.OrdinalIgnoreCase)) body["temperature"] = t1;
                endpoint = "https://api.openai.com/v1/responses";
                bearer = apiKey;
                break;
            case "gemini":
            {
                var config = new JsonObject { ["maxOutputTokens"] = maxOutputTokens };
                if (temperature is { } t3) config["temperature"] = t3;
                if (schema is not null)
                {
                    config["responseMimeType"] = "application/json";
                    if (useSchema) config["responseJsonSchema"] = Strictify(schema);
                }
                if (thinkingBudget is { } budget && model.StartsWith("gemini-2.5", StringComparison.OrdinalIgnoreCase))
                    config["thinkingConfig"] = new JsonObject { ["thinkingBudget"] = budget };
                endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{WebUtility.UrlEncode(model)}:generateContent";
                googleKey = apiKey; // no cabeçalho: as chaves novas do AI Studio não funcionam na URL, e assim a chave não vai parar em logs
                body = new JsonObject
                {
                    ["contents"] = new JsonArray(new JsonObject
                    {
                        ["parts"] = image is { } picture
                            ? new JsonArray(new JsonObject { ["text"] = prompt },
                                new JsonObject { ["inline_data"] = new JsonObject { ["mime_type"] = picture.Mime, ["data"] = Convert.ToBase64String(picture.Data) } })
                            : new JsonArray(new JsonObject { ["text"] = prompt }),
                    }),
                    ["generationConfig"] = config,
                };
                break;
            }
            default:
            {
                // Provedor da cadeia (Mistral, NVIDIA, Groq, OpenRouter, TokenHarbor, Ollama...): Chat Completions.
                extra = chosen ?? FindExtra(provider) ?? throw new ArgumentException("Provedor de IA invalido.");
                var entry = extra.Entry;
                var level = JsonLevel(entry, downgrade);
                var content = entry.Calibrate ? AiCalibration.For(schema) + prompt : prompt;
                // Fora do modo estrito o schema vai no prompt e a resposta passa pelo parser tolerante (cercas de código, texto extra).
                if (schema is not null && level > 0)
                    content += "\n\nRespond ONLY with one valid JSON object (no markdown, no commentary) that follows this JSON Schema:\n" + schema.ToJsonString(Json);
                // Com imagem: partes de texto e image_url (data URI); modelo sem visão responde erro e a cadeia segue.
                JsonNode message = image is { } attached
                    ? new JsonArray(
                        new JsonObject { ["type"] = "text", ["text"] = content },
                        new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{attached.Mime};base64,{Convert.ToBase64String(attached.Data)}" } })
                    : content;
                body = new JsonObject
                {
                    ["model"] = model, ["max_tokens"] = maxOutputTokens,
                    ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = message }),
                };
                if (temperature is { } t2) body["temperature"] = t2;
                if (schema is not null && level == 0)
                    body["response_format"] = new JsonObject
                    {
                        ["type"] = "json_schema",
                        ["json_schema"] = new JsonObject { ["name"] = "result", ["strict"] = true, ["schema"] = Strictify(schema) },
                    };
                else if (schema is not null && level == 1)
                    body["response_format"] = new JsonObject { ["type"] = "json_object" };
                endpoint = AiProviders.ChatCompletionsUrl(entry);
                bearer = apiKey;
                break;
            }
        }

        var local = extra?.Entry.Local == true;
        if (local) timeoutSeconds *= LocalTimeoutFactor; // modelo local no próprio PC: bem mais lento que a nuvem
        if (extra is not null) Budget.Note(extra.Entry, model, ProviderBudget.Estimate(prompt, maxOutputTokens, image is not null));
        if (local) await _localGate.WaitAsync(ct); // uma chamada por vez: a placa de vídeo não divide bem
        string responseText;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(body.ToJsonString(Json), Encoding.UTF8, "application/json") };
                if (bearer is not null) request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {bearer}");
                if (googleKey is not null) request.Headers.TryAddWithoutValidation("x-goog-api-key", googleKey);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
                responseText = await response.Content.ReadAsStringAsync(timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    var code = (int)response.StatusCode;
                    var bodyText = responseText.Length > 65536 ? responseText[..65536] : responseText;
                    var quota = QuotaStatuses.Contains(code) || Text.Take(bodyText, 300).ToLowerInvariant().Contains("quota");
                    Record(provider, model, null, false, quota);
                    var detail = DetailFromBody(bodyText, code, provider, model, "Chamada de IA", apiKey);
                    var wait = code == RateLimit ? RetryAfterOf(response) ?? RetryDelayOf(bodyText) : null;
                    var daily = code == RateLimit && LooksDaily(bodyText);
                    if (quota) throw new AiUnavailableException($"IA indisponível: {detail}") { HttpStatus = code, RetryAfter = wait, DailyQuota = daily };
                    throw new AiException(detail) { HttpStatus = code };
                }
            }
            catch (Exception exc) when ((exc is HttpRequestException or IOException or OperationCanceledException) && !ct.IsCancellationRequested)
            {
                Record(provider, model, null, false, true);
                throw new AiUnavailableException($"IA indisponível: {Scrub(exc.Message, apiKey)}", exc) { Transient = true }; // timeout/queda: tenta outro modelo e repete
            }
        }
        finally
        {
            if (local)
            {
                _localGate.Release();
                NoteLocalUse(extra!.Entry, model);
            }
        }

        JsonObject? result;
        try { result = JsonNode.Parse(responseText) as JsonObject; }
        catch (JsonException exc)
        {
            Record(provider, model, null, false, false);
            throw new AiResponseException("IA indisponível: resposta do provedor não é JSON.", exc);
        }
        Record(provider, model, result, true, false);
        result ??= [];
        return provider switch
        {
            "openai" => OpenAiReply(result),
            "gemini" => GeminiReply(result),
            _ => CompatReply(result),
        };
    }

    private static Reply CompatReply(JsonObject result)
    {
        var choice = (result["choices"] as JsonArray)?.FirstOrDefault() as JsonObject;
        var content = (choice?["message"] as JsonObject)?["content"];
        var text = content is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>().Trim() : "";
        return new Reply(text, choice?["finish_reason"]?.ToString() == "length");
    }

    private static Reply OpenAiReply(JsonObject result)
    {
        var parts = new List<string>();
        foreach (var item in (result["output"] as JsonArray) ?? [])
            foreach (var part in ((item as JsonObject)?["content"] as JsonArray) ?? [])
                if (part is JsonObject p && p["type"]?.ToString() == "output_text") parts.Add(p["text"]?.ToString() ?? "");
        var incomplete = result["status"]?.ToString() == "incomplete" && (result["incomplete_details"] as JsonObject)?["reason"]?.ToString() == "max_output_tokens";
        // As partes são pedaços do mesmo texto: juntadas com quebra de linha, a palavra partia no meio ("Administrat ivo").
        return new Reply(string.Concat(parts).Trim(), incomplete);
    }

    private static Reply GeminiReply(JsonObject result)
    {
        var candidates = (result["candidates"] as JsonArray) ?? [];
        var parts = new List<string>();
        foreach (var item in candidates)
            foreach (var part in (((item as JsonObject)?["content"] as JsonObject)?["parts"] as JsonArray) ?? [])
                if (part is JsonObject p && !Odradek.Core.Text.Truthy(p["thought"])) parts.Add(p["text"]?.ToString() ?? "");
        var truncated = candidates.Any(c => (c as JsonObject)?["finishReason"]?.ToString() == "MAX_TOKENS");
        // As partes são pedaços do mesmo texto: juntadas com quebra de linha, a palavra partia no meio ("Administrat ivo").
        return new Reply(string.Concat(parts).Trim(), truncated);
    }

    private static string Scrub(string text, string apiKey) =>
        apiKey.Length == 0 ? text : text.Replace(apiKey, "[chave omitida]").Replace(WebUtility.UrlEncode(apiKey), "[chave omitida]");

    /// <summary>Mantém a explicação do provedor sem expor chave nem URL; não copia HTML arbitrário de proxies.</summary>
    internal static string DetailFromBody(string body, int code, string provider, string model, string operation, string apiKey)
    {
        JsonNode? payload = null;
        try { payload = JsonNode.Parse(body); } catch (JsonException) { }
        var error = (payload as JsonObject)?["error"];
        var parts = new List<string>();
        if (error is JsonObject fields)
        {
            foreach (var field in new[] { "status", "code", "param", "message" })
            {
                if (fields[field] is JsonValue value && value.GetValueKind() is JsonValueKind.String or JsonValueKind.Number && Odradek.Core.Text.Truthy(value))
                    parts.Add(Odradek.Core.Text.PyStrRaw(value));
            }
        }
        else if (error is JsonValue ev && ev.GetValueKind() == JsonValueKind.String)
            parts.Add(ev.GetValue<string>());
        else if (payload is JsonObject top) // Mistral e outros respondem {"message": "..."} ou {"detail": "..."} sem o objeto "error"
        {
            foreach (var field in new[] { "type", "code", "message", "detail" })
                if (top[field] is JsonValue value && value.GetValueKind() is JsonValueKind.String && Odradek.Core.Text.Truthy(value))
                    parts.Add(value.GetValue<string>());
        }
        var detail = parts.Count > 0 ? string.Join(" | ", parts) : "O provedor não retornou uma explicação JSON.";
        detail = Scrub(detail, apiKey);
        detail = Text.Take(WhitespaceRegex().Replace(detail, " ").Trim(), 700);
        if (code == PaymentRequired) detail += " (402: a conta não tem crédito ou plano ativo para esta chave; confira o plano no painel do provedor)";
        return $"{operation}: {provider}/{model} (HTTP {code}): {detail}";
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^```(?:json)?\s*|\s*```$", RegexOptions.IgnoreCase)]
    private static partial Regex FenceRegex();

    internal static JsonObject ParseJsonObject(string text)
    {
        var cleaned = FenceRegex().Replace(text.Trim(), "").Trim();
        return JsonNode.Parse(cleaned) as JsonObject ?? throw new FormatException("a resposta não é um objeto JSON");
    }

    /// <summary>
    /// Uma chamada exigindo JSON conforme o schema. Repete para cobrir JSON inválido e saída truncada (dobrando o orçamento de tokens)
    /// e, no Gemini, o 400 de schema nativo não suportado; esgotado, levanta <see cref="AiResponseException"/> (a fila repete depois).
    /// </summary>
    private async Task<JsonObject> JsonOnceAsync(string prompt, JsonObject schema, string provider, string model, string apiKey, int maxOutputTokens,
        double temperature, int? thinkingBudget, int timeoutSeconds, CancellationToken ct, (byte[] Data, string Mime)? image = null, AiProviderRuntime? chosen = null)
    {
        var tokens = maxOutputTokens;
        var useSchema = true;
        var downgrade = 0;
        var attempts = 3;
        var lastProblem = "resposta vazia";
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            Reply reply;
            try { reply = await RequestAsync(prompt, provider, model, apiKey, tokens, temperature, timeoutSeconds, schema, thinkingBudget, useSchema, ct, image, downgrade, chosen); }
            catch (AiException exc) when (exc.HttpStatus == 400 && useSchema && provider.ToLowerInvariant().Trim() == "gemini")
            {
                useSchema = false; // alguns modelos Gemini rejeitam responseJsonSchema
                continue;
            }
            catch (AiException exc) when (exc.HttpStatus == 400 && (chosen ?? FindExtra(provider.ToLowerInvariant().Trim())) is { } known && JsonLevel(known.Entry, downgrade) < 2)
            {
                downgrade++; // o provedor não aceita esse formato de JSON: desce um nível (schema → object → prompt) sem gastar uma das tentativas
                attempts++;
                continue;
            }
            if (reply.Truncated)
            {
                lastProblem = $"saída truncada em {tokens} tokens";
                tokens = Math.Min(tokens * 2, 32768);
                continue;
            }
            try { return ParseJsonObject(reply.Text); }
            catch (Exception exc) when (exc is JsonException or FormatException) { lastProblem = $"JSON inválido ({exc.Message})"; }
        }
        throw new AiResponseException($"IA indisponível: resposta inutilizável do modelo ({lastProblem}).");
    }
}
