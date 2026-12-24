using System.Text.Json.Nodes;
using Odradek.Core.Actions;
using Odradek.Core.Ai;
using Odradek.Core.Data;

namespace Odradek.Core.Tests;

/// <summary>A cadeia de provedores gratuitos (Mistral, Groq, NVIDIA, OpenRouter, Ollama...) depois do provedor principal.</summary>
public class ProviderChainTests
{
    private static readonly AiCall Call = new("gemini", "gemini-main", "GEM-KEY");
    private static readonly JsonObject Schema = JsonNode.Parse("""{"type":"object","properties":{"ok":{"type":"boolean"}}}""")!.AsObject();
    private const string Chat = """{"choices":[{"message":{"content":"{\"ok\": true}"},"finish_reason":"stop"}],"usage":{"prompt_tokens":120,"completion_tokens":30}}""";

    private static AiProviderRuntime Runtime(string id, string key = "KEY", Func<AiProviderEntry, AiProviderEntry>? tune = null, params string[] models)
    {
        var entry = AiProviders.Preset(id)! with { Enabled = true, Models = models.Length > 0 ? models : AiProviders.Preset(id)!.Models };
        return new AiProviderRuntime(tune is null ? entry : tune(entry), key);
    }

    private static (AiClient Client, List<TimeSpan> Pauses, Func<DateTime> Clock, Action<TimeSpan> Advance) Build(FakeAiHandler handler, UsageTracker? usage = null, params AiProviderRuntime[] extras)
    {
        var pauses = new List<TimeSpan>();
        var now = new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);
        var options = new AiClientOptions
        {
            FallbackModels = [], RetryDelays = [], UtcNow = () => now,
            Pause = (span, _) => { pauses.Add(span); return Task.CompletedTask; },
        };
        var client = new AiClient(new HttpClient(handler), usage, null, options, () => extras);
        return (client, pauses, () => now, span => now += span);
    }

    private sealed class SlowFirstHandler : HttpMessageHandler
    {
        public int Calls;
        public readonly TaskCompletionSource<bool> SlowCancelled = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref Calls) == 1)
            {
                try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                catch (OperationCanceledException) { SlowCancelled.TrySetResult(true); throw; }
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(Chat) };
        }
    }

    [Fact]
    public async Task An_interactive_call_starts_the_next_model_when_the_first_is_slow_and_cancels_the_loser()
    {
        var handler = new SlowFirstHandler();
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [], HedgeAfter = TimeSpan.FromMilliseconds(80) };
        var client = new AiClient(new HttpClient(handler), null, null, options, () => [Runtime("groq", "GROQ-KEY", null, "openai/gpt-oss-120b")]);
        string? used = null;
        var text = await client.TextAsync("p", Call with { Interactive = true }, onModel: m => used = m).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("""{"ok": true}""", text);
        Assert.Equal("groq/openai/gpt-oss-120b", used);
        Assert.True(await handler.SlowCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task A_call_nobody_waits_for_never_runs_two_models_at_once()
    {
        var handler = new SlowFirstHandler();
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [], HedgeAfter = TimeSpan.FromMilliseconds(30) };
        var client = new AiClient(new HttpClient(handler), null, null, options, () => [Runtime("groq", "GROQ-KEY", null, "openai/gpt-oss-120b")]);
        var pending = client.TextAsync("p", Call);
        await Task.Delay(300);
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task An_interactive_call_skips_a_primary_that_is_cooling_down_and_starts_with_the_providers_that_answer()
    {
        // 1ª pergunta: o principal cai (cota) e o groq responde; 2ª pergunta: o principal nem é tentado.
        var handler = new FakeAiHandler().Reply(429, """{"error":{"message":"quota"}}""").Reply(200, Chat).Reply(200, Chat);
        var (client, _, _, _) = Build(handler, null, Runtime("groq", "GROQ-KEY", null, "openai/gpt-oss-120b"));
        var interactive = Call with { Interactive = true };
        await client.TextAsync("p", interactive);
        await client.TextAsync("p", interactive);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("generativelanguage", handler.Requests[0].Host);
        Assert.DoesNotContain("generativelanguage", handler.Requests[1].Host);
        Assert.DoesNotContain("generativelanguage", handler.Requests[2].Host);
    }

    [Fact]
    public async Task Chain_goes_from_the_primary_to_each_provider_in_order_with_its_own_url_and_key()
    {
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(429, """{"error":{"message":"rate"}}""").Reply(200, Chat);
        var (client, _, _, _) = Build(handler, null, Runtime("groq", "GROQ-KEY", null, "openai/gpt-oss-120b"), Runtime("mistral", "MIS-KEY"));
        string? used = null;
        var result = await client.JsonAsync("p", Schema, Call, onModel: m => used = m);
        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Equal("mistral/mistral-small-latest", used);
        Assert.Equal(("mistral", "mistral-small-latest"), AiClient.SplitModelLabel("gemini", used!));
        Assert.Equal(["generativelanguage.googleapis.com", "api.groq.com", "api.mistral.ai"], handler.Requests.Select(r => r.Host).Take(3).ToArray());
        Assert.Equal("GROQ-KEY", handler.Requests[1].Bearer);
        Assert.Equal("MIS-KEY", handler.Requests[2].Bearer);
        Assert.EndsWith("/v1/chat/completions", handler.Requests[2].Url);
    }

    // Cada finalidade tem a própria lista: os de reserva vêm sem triagem/resgate, e o provedor principal também pode sair de uma delas.
    [Fact]
    public async Task Decisions_skip_reserve_providers_that_are_not_cleared_for_them()
    {
        var handler = new FakeAiHandler().Reply(503, "{}");
        var (client, _, _, _) = Build(handler, null, Runtime("mistral"));
        await Assert.ThrowsAsync<AiUnavailableException>(() => client.JsonAsync("p", Schema, Call with { Purpose = AiPurpose.Decision }));
        Assert.Equal(["generativelanguage.googleapis.com"], handler.Requests.Select(r => r.Host).ToArray()); // o Mistral não foi chamado
    }

    [Fact]
    public async Task Decisions_use_a_reserve_provider_once_it_is_cleared_for_them()
    {
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(200, Chat);
        var (client, _, _, _) = Build(handler, null, Runtime("mistral", tune: e => e with { UseForDecisions = true }));
        string? used = null;
        await client.JsonAsync("p", Schema, Call with { Purpose = AiPurpose.Decision }, onModel: m => used = m);
        Assert.StartsWith("mistral/", used);
    }

    [Fact]
    public async Task General_calls_still_reach_the_reserve_providers()
    {
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(200, Chat);
        var (client, _, _, _) = Build(handler, null, Runtime("mistral"));
        string? used = null;
        await client.JsonAsync("p", Schema, Call, onModel: m => used = m);
        Assert.StartsWith("mistral/", used);
    }

    [Fact]
    public async Task A_primary_left_out_of_a_purpose_makes_the_chain_start_at_the_reserve_providers()
    {
        var handler = new FakeAiHandler().Reply(200, Chat);
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [], Pause = (_, _) => Task.CompletedTask };
        var client = new AiClient(new HttpClient(handler), null, null, options, () => [Runtime("mistral")], purpose => purpose != AiPurpose.General);
        await client.JsonAsync("p", Schema, Call); // demais funções: o Gemini está desligado
        Assert.Equal(["api.mistral.ai"], handler.Requests.Select(r => r.Host).ToArray());
        var none = new AiClient(new HttpClient(new FakeAiHandler()), null, null, options, () => [Runtime("mistral")], _ => false);
        var error = await Assert.ThrowsAsync<AiUnavailableException>(() => none.JsonAsync("p", Schema, Call with { Purpose = AiPurpose.Decision }));
        Assert.Contains("nenhum provedor", error.Message);
    }

    [Fact]
    public void The_purpose_choices_survive_a_round_trip_and_default_to_the_preset()
    {
        var mistral = AiProviders.Preset("mistral")!;
        Assert.False(mistral.UseForDecisions);
        Assert.True(AiProviders.Preset("tokenharbor")!.UseForDecisions);
        var json = AiProviders.Serialize([mistral with { UseForDecisions = true, UseForGeneral = false }]);
        var loaded = AiProviders.Load(AiProviders.Normalize(json), null).Single(e => e.Id == "mistral");
        Assert.True(loaded.UseForDecisions);
        Assert.False(loaded.UseForGeneral);
        Assert.DoesNotContain("decisions", AiProviders.Serialize([mistral])); // o que não mudou não é guardado: o app acompanha a predefinição
    }

    [Fact]
    public async Task Json_mode_schema_sends_a_strict_response_format_and_keeps_the_schema_out_of_the_prompt()
    {
        var handler = new FakeAiHandler().Reply(200, Chat);
        var (client, _, _, _) = Build(handler, null, Runtime("mistral"));
        await client.JsonAsync("p", Schema, Call with { Provider = "mistral", Model = "mistral-small-latest", ApiKey = "MIS" });
        var body = handler.Requests[0].Body;
        Assert.Equal("json_schema", body["response_format"]!["type"]!.ToString());
        Assert.True(body["response_format"]!["json_schema"]!["strict"]!.GetValue<bool>());
        Assert.DoesNotContain("JSON Schema", body["messages"]![0]!["content"]!.ToString());
    }

    [Theory]
    [InlineData("object", "json_object", true)]
    [InlineData("prompt", null, true)]
    public async Task Json_mode_object_and_prompt_put_the_schema_in_the_prompt(string mode, string? format, bool inPrompt)
    {
        var handler = new FakeAiHandler().Reply(200, Chat);
        var (client, _, _, _) = Build(handler, null, Runtime("groq", tune: e => e with { JsonMode = mode }));
        await client.JsonAsync("p", Schema, Call with { Provider = "groq", Model = "openai/gpt-oss-120b", ApiKey = "G" });
        var body = handler.Requests[0].Body;
        Assert.Equal(format, body["response_format"]?["type"]?.ToString());
        Assert.Equal(inPrompt, body["messages"]![0]!["content"]!.ToString().Contains("JSON Schema"));
    }

    [Fact]
    public async Task A_400_on_the_json_format_steps_down_one_level_at_a_time_without_losing_the_call()
    {
        var handler = new FakeAiHandler()
            .Reply(400, """{"error":{"message":"response_format json_schema not supported"}}""")
            .Reply(400, """{"error":{"message":"response_format json_object not supported"}}""")
            .Reply(200, Chat);
        var (client, _, _, _) = Build(handler, null, Runtime("groq"));
        var result = await client.JsonAsync("p", Schema, Call with { Provider = "groq", Model = "openai/gpt-oss-120b", ApiKey = "G" });
        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Equal("json_schema", handler.Requests[0].Body["response_format"]!["type"]!.ToString());
        Assert.Equal("json_object", handler.Requests[1].Body["response_format"]!["type"]!.ToString());
        Assert.Null(handler.Requests[2].Body["response_format"]);
        Assert.Contains("JSON Schema", handler.Requests[2].Body["messages"]![0]!["content"]!.ToString());
    }

    [Fact]
    public async Task A_402_without_a_plan_moves_to_the_next_provider_shows_the_explanation_and_is_not_retried_for_hours()
    {
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(402, """{"object":"error","message":"You need a subscription to access this API.","type":"billing_no_api_budget_configured","code":"2314"}""").Reply(200, Chat).Reply(503, "{}").Reply(200, Chat);
        var (client, _, _, _) = Build(handler, null, Runtime("mistral"), Runtime("groq"));
        string? used = null;
        await client.JsonAsync("p", Schema, Call, onModel: m => used = m);
        Assert.StartsWith("groq/", used);
        await client.JsonAsync("p", Schema, Call, onModel: m => used = m);
        Assert.True(handler.Requests.Count(r => r.Host == "api.mistral.ai") == 1, string.Join(",", handler.Requests.Select(r => r.Host.Contains("groq") ? "G" : "g"))); // segunda rodada nem chama o Mistral: pausa de horas
        var failing = new FakeAiHandler().Reply(503, "{}").Reply(402, """{"message":"You need a subscription to access this API."}""");
        var (other, _, _, _) = Build(failing, null, Runtime("mistral"));
        var error = await Assert.ThrowsAsync<AiUnavailableException>(() => other.JsonAsync("p", Schema, Call));
        Assert.Contains("You need a subscription", error.Message);
    }

    [Fact]
    public async Task A_5xx_failure_keeps_the_reason_the_provider_gave()
    {
        var handler = new FakeAiHandler().Reply(503, """{"error":{"code":503,"message":"The model is overloaded. Please try again later.","status":"UNAVAILABLE"}}""");
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [], Pause = (_, _) => Task.CompletedTask };
        var client = new AiClient(new HttpClient(handler), null, null, options, () => []);
        var error = await Assert.ThrowsAsync<AiUnavailableException>(() => client.JsonAsync("p", Schema, Call));
        Assert.Contains("HTTP 503: UNAVAILABLE | 503 | The model is overloaded", error.Message);
    }

    [Fact]
    public async Task A_reserve_provider_that_times_out_is_not_called_again_in_the_retry_rounds_of_the_same_call()
    {
        // Gemini 503 na rodada 1 e o Mistral estoura o prazo; as rodadas 2 e 3 só chamam o Gemini (antes o Mistral esperava mais 90 s em cada uma).
        var handler = new FakeAiHandler().Reply(503, "{}").Throw(new TaskCanceledException("The operation was canceled.")).Reply(503, "{}").Gemini("""{"ok": true}""");
        var now = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        var options = new AiClientOptions
        {
            FallbackModels = [], RetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(6)], UtcNow = () => now,
            Pause = (_, _) => Task.CompletedTask,
        };
        var client = new AiClient(new HttpClient(handler), null, null, options, () => [Runtime("mistral")]);
        await client.JsonAsync("p", Schema, Call);
        Assert.Equal("G,M,G,G", string.Join(",", handler.Requests.Select(r => r.Host.Contains("mistral", StringComparison.Ordinal) ? "M" : "G")));
    }

    [Fact]
    public async Task A_request_too_big_for_the_per_minute_tokens_skips_the_provider_without_calling_it()
    {
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(200, Chat);
        var (client, _, _, _) = Build(handler, null, Runtime("groq"), Runtime("mistral"));
        var big = new string('x', 60_000); // ~15 mil tokens: passa dos 8 mil por minuto do Groq
        string? used = null;
        await client.JsonAsync(big, Schema, Call, onModel: m => used = m);
        Assert.StartsWith("mistral/", used);
        Assert.DoesNotContain(handler.Requests, r => r.Host == "api.groq.com");
    }

    [Fact]
    public async Task Per_minute_limit_skips_when_full_and_the_window_slides_after_a_minute()
    {
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(200, Chat).Reply(503, "{}").Reply(200, Chat).Reply(503, "{}").Reply(200, Chat);
        var (client, _, _, advance) = Build(handler, null, Runtime("openrouter", tune: e => e with { Limits = e.Limits with { Rpm = 2, Rpd = 0 } }), Runtime("mistral"));
        string? used = null;
        for (var i = 0; i < 2; i++) { await client.JsonAsync("p", Schema, Call, onModel: m => used = m); Assert.StartsWith("openrouter/", used); }
        handler.Reply(503, "{}").Reply(200, Chat);
        await client.JsonAsync("p", Schema, Call, onModel: m => used = m); // 3ª no mesmo minuto: OpenRouter pulado
        Assert.StartsWith("mistral/", used);
        Assert.Equal(2, handler.Requests.Count(r => r.Host == "openrouter.ai"));
        advance(TimeSpan.FromSeconds(61));
        await client.JsonAsync("p", Schema, Call, onModel: m => used = m);
        Assert.Equal(3, handler.Requests.Count(r => r.Host == "openrouter.ai"));
    }

    [Fact]
    public async Task Daily_limit_is_shared_across_models_when_the_provider_says_so_and_resets_at_midnight_utc()
    {
        var handler = new FakeAiHandler();
        var (client, _, _, advance) = Build(handler, null,
            Runtime("openrouter", tune: e => e with { Limits = new AiProviderLimits(Rpd: 2, DailyShared: true) }, models: ["a:free", "b:free"]), Runtime("mistral"));
        for (var i = 0; i < 2; i++) handler.Reply(503, "{}").Reply(200, Chat);
        await client.JsonAsync("p", Schema, Call);
        await client.JsonAsync("p", Schema, Call);
        handler.Reply(503, "{}").Reply(200, Chat);
        string? used = null;
        await client.JsonAsync("p", Schema, Call, onModel: m => used = m);
        Assert.StartsWith("mistral/", used);
        Assert.Equal(2, handler.Requests.Count(r => r.Host == "openrouter.ai"));
        Assert.Equal(2, client.Budget.Today("openrouter").Calls);
        advance(TimeSpan.FromHours(15)); // passou da meia-noite UTC
        handler.Reply(503, "{}").Reply(200, Chat);
        await client.JsonAsync("p", Schema, Call, onModel: m => used = m);
        Assert.StartsWith("openrouter/", used);
    }

    [Fact]
    public async Task Retry_after_sets_how_long_the_model_rests()
    {
        var handler = new FakeAiHandler();
        handler.Reply(429, """{"error":{"message":"rate limit"}}""");
        var clientHandler = new RetryAfterHandler(handler, TimeSpan.FromMinutes(20));
        var now = DateTime.UtcNow;
        var client = new AiClient(new HttpClient(clientHandler), null, null, new AiClientOptions { FallbackModels = ["gemini-backup"], RetryDelays = [], UtcNow = () => now });
        handler.Reply(200, """{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}""");
        Assert.Equal("ok", await client.TextAsync("p", Call));
        now += TimeSpan.FromMinutes(10); // o padrão (90 s) já teria passado
        Assert.Equal(["gemini-backup", "gemini-main"], client.ModelChain("gemini", "gemini-main"));
        now += TimeSpan.FromMinutes(11);
        Assert.Equal(["gemini-main", "gemini-backup"], client.ModelChain("gemini", "gemini-main"));
    }

    [Fact]
    public async Task A_daily_quota_429_stops_calling_that_provider_for_the_rest_of_the_day()
    {
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(429, """{"error":{"message":"Rate limit reached for requests per day (RPD): Limit 1000"}}""").Reply(200, Chat);
        var (client, _, _, _) = Build(handler, null, Runtime("groq", "KEY", null, "openai/gpt-oss-120b"), Runtime("mistral"));
        await client.JsonAsync("p", Schema, Call);
        handler.Reply(503, "{}").Reply(200, Chat);
        string? used = null;
        await client.JsonAsync("p", Schema, Call, onModel: m => used = m);
        Assert.StartsWith("mistral/", used);
        Assert.Single(handler.Requests, r => r.Host == "api.groq.com");
    }

    [Fact]
    public async Task Image_calls_skip_providers_without_vision()
    {
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(200, Chat);
        var (client, _, _, _) = Build(handler, null, Runtime("groq"), Runtime("mistral"));
        string? used = null;
        await client.VisionJsonAsync("p", [1, 2, 3], "image/png", Schema, Call, onModel: m => used = m);
        Assert.StartsWith("mistral/", used);
        Assert.DoesNotContain(handler.Requests, r => r.Host == "api.groq.com");
        var content = handler.Requests[1].Body["messages"]![0]!["content"]!.AsArray();
        Assert.Equal("image_url", content[1]!["type"]!.ToString());
    }

    [Fact]
    public async Task Everything_skipped_or_failed_reports_each_reason_and_keeps_the_http_status()
    {
        var handler = new FakeAiHandler().Reply(429, """{"error":{"message":"rate"}}""");
        var (client, _, _, _) = Build(handler, null, Runtime("groq"));
        var big = new string('x', 60_000);
        var ex = await Assert.ThrowsAsync<AiUnavailableException>(() => client.TextAsync(big, Call));
        Assert.Equal(429, ex.HttpStatus);
        Assert.Contains("gemini-main: HTTP 429", ex.Message);
        Assert.Contains("groq/openai/gpt-oss-120b: pulado", ex.Message);
    }

    [Fact]
    public async Task A_local_provider_needs_no_key_and_is_called_with_a_placeholder()
    {
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(200, Chat);
        var registry = AiProviders.Resolve("""[{"id":"ollama","enabled":true}]""", "", _ => "");
        Assert.Contains(registry, r => r.Entry.Id == "ollama");
        var (client, _, _, _) = Build(handler, null, registry.Where(r => r.Entry.Id == "ollama").ToArray());
        string? used = null;
        await client.JsonAsync("p", Schema, Call, onModel: m => used = m);
        Assert.Equal("ollama/odradek-local", used);
        Assert.Equal("localhost", handler.Requests[1].Host);
    }

    [Fact]
    public async Task Tokens_of_compatible_providers_are_counted_in_the_usage_store()
    {
        using var t = new TempDb();
        var usage = new UsageTracker(t.Db);
        var handler = new FakeAiHandler().Reply(200, Chat);
        var (client, _, _, _) = Build(handler, usage, Runtime("mistral"));
        await client.JsonAsync("p", Schema, Call with { Provider = "mistral", Model = "mistral-small-latest", ApiKey = "M" });
        var bucket = (UsageTracker.Load(new SettingsStore(t.Db).Get(UsageTracker.StoreKey))["days"] as JsonObject)!.First(kv => kv.Key.StartsWith("mistral|")).Value!;
        Assert.Equal(120, bucket["tokens_in"]!.GetValue<long>());
        Assert.Equal(30, bucket["tokens_out"]!.GetValue<long>());
    }

    [Fact]
    public void Labels_with_a_slash_in_the_model_name_split_only_at_the_provider()
    {
        Assert.Equal(("nvidia", "meta/llama-3.3-70b-instruct"), AiClient.SplitModelLabel("gemini", "nvidia/meta/llama-3.3-70b-instruct"));
        Assert.Equal(("gemini", "models/gemini-3.5-flash"), AiClient.SplitModelLabel("gemini", "models/gemini-3.5-flash"));
        Assert.Equal(("gemini", "gemini-3.5-flash"), AiClient.SplitModelLabel("gemini", "gemini-3.5-flash"));
    }

    // ---------------------------------------------------------------- registro e configurações

    [Fact]
    public void Without_saved_choices_the_registry_is_the_presets_and_tokenharbor_keeps_its_old_models_field()
    {
        var list = AiProviders.Load(null, "deepseek-v4.1-flash:free, mimo-v2.6-flash:free");
        Assert.Equal(["mistral", "nvidia", "groq", "openrouter", "tokenharbor", "codex", "ollama"], list.Select(e => e.Id));
        Assert.Equal(["deepseek-v4.1-flash:free", "mimo-v2.6-flash:free"], list.Single(e => e.Id == "tokenharbor").Models);
        Assert.False(list.Single(e => e.Id == "ollama").Enabled);
    }

    [Fact]
    public void The_installed_chatgpt_codex_needs_no_key_and_stays_out_of_decisions_until_cleared()
    {
        var codex = AiProviders.Preset("codex")!;
        Assert.True(codex.Cli);
        Assert.False(codex.Enabled);
        Assert.False(codex.UseForDecisions);
        Assert.False(new AiProviderRuntime(codex, "cli").Usable); // desligado
        Assert.True(new AiProviderRuntime(codex with { Enabled = true }, "cli").Usable); // ligado, sem chave
        var usable = AiProviders.Resolve("""[{"id":"codex","enabled":true}]""", "", _ => "");
        Assert.Equal(["codex"], usable.Select(r => r.Entry.Id));
        Assert.True(usable[0].Entry.Cli); // vem da predefinição, não do JSON do usuário
    }

    [Fact]
    public void Resolve_keeps_only_enabled_providers_that_have_a_key_in_the_saved_order()
    {
        var saved = """[{"id":"groq"},{"id":"mistral","enabled":false},{"id":"nvidia","enabled":true,"models":["meta/llama-3.1-8b-instruct"]}]""";
        var keys = new Dictionary<string, string> { ["groq"] = "G", ["mistral"] = "M", ["nvidia"] = "N" };
        var usable = AiProviders.Resolve(saved, "", name => keys.GetValueOrDefault(name, ""));
        Assert.Equal(["groq", "nvidia"], usable.Select(r => r.Entry.Id));
        Assert.Equal(["meta/llama-3.1-8b-instruct"], usable[1].Entry.Models);
    }

    [Fact]
    public void Providers_that_failed_the_triage_check_are_off_by_default_until_the_user_turns_them_on()
    {
        var keys = new Dictionary<string, string> { ["nvidia"] = "N", ["openrouter"] = "O", ["mistral"] = "M" };
        var byDefault = AiProviders.Resolve("", "", name => keys.GetValueOrDefault(name, "")).Select(r => r.Entry.Id).ToList();
        Assert.Equal(["mistral"], byDefault);
        var turnedOn = AiProviders.Resolve("""[{"id":"nvidia","enabled":true},{"id":"openrouter","enabled":true}]""", "", name => keys.GetValueOrDefault(name, "")).Select(r => r.Entry.Id).ToList();
        Assert.Equal(["mistral", "nvidia", "openrouter"], turnedOn.Order().ToList());
    }

    [Fact]
    public void Saved_limits_override_the_presets_and_custom_providers_need_a_base_url()
    {
        var saved = """[{"id":"groq","limits":{"rpm":10,"tpd":50000}},{"id":"meuprov","base_url":"https://api.exemplo.com/v1","models":["m1"],"json_mode":"object"}]""";
        var list = AiProviders.Load(saved, "");
        Assert.Equal(10, list.Single(e => e.Id == "groq").Limits.Rpm);
        Assert.Equal(50000, list.Single(e => e.Id == "groq").Limits.Tpd);
        Assert.Equal(1000, list.Single(e => e.Id == "groq").Limits.Rpd); // o que ele não mudou continua o da predefinição
        var custom = list.Single(e => e.Id == "meuprov");
        Assert.True(custom.Custom);
        Assert.Equal("object", custom.JsonMode);
        Assert.True(AiProviders.IsKnownId("meuprov"));
        Assert.Equal(("meuprov", "m1"), AiClient.SplitModelLabel("gemini", "meuprov/m1"));
    }

    [Theory]
    [InlineData("""[{"id":"gemini"}]""")]
    [InlineData("""[{"id":"Groq"}]""")]
    [InlineData("""[{"id":"groq"},{"id":"groq"}]""")]
    [InlineData("""[{"id":"groq","json_mode":"xml"}]""")]
    [InlineData("""[{"id":"groq","models":["a b"]}]""")]
    [InlineData("""[{"id":"novo"}]""")]
    [InlineData("""[{"id":"novo","base_url":"http://exemplo.com/v1"}]""")]
    [InlineData("""[{"id":"groq","limits":{"rpm":-1}}]""")]
    [InlineData("""{"id":"groq"}""")]
    public void Invalid_registry_json_is_rejected(string json) => Assert.Throws<FormatException>(() => AiProviders.Normalize(json));

    [Fact]
    public void Settings_save_stores_the_normalized_registry_and_rejects_a_bad_one()
    {
        using var t = new TempDb();
        var actions = new SettingsActions(t.Db);
        actions.Save(new Dictionary<string, string> { ["ai_providers_json"] = """[{"id":"groq","enabled":true,"vision":true,"junk":1}]""" });
        var stored = new SettingsStore(t.Db).Get("ai_providers_json");
        Assert.DoesNotContain("junk", stored);
        Assert.Contains("groq", stored);
        var error = Assert.Throws<ActionException>(() => actions.Save(new Dictionary<string, string> { ["ai_providers_json"] = """[{"id":"gemini"}]""" }));
        Assert.StartsWith("Provedores de IA:", error.Message);
        Assert.True(SettingsActions.IsSecretKey("provider_key_mistral"));
        Assert.Throws<ActionException>(() => actions.Save(new Dictionary<string, string> { ["provider_key_Gemini"] = "x" }));
    }

    // ---------------------------------------------------------------- botão Testar e Uso e cotas

    [Fact]
    public async Task Test_calls_only_the_chosen_provider_and_reports_success_and_image_support()
    {
        var handler = new FakeAiHandler().Reply(200, Chat).Reply(200, """{"choices":[{"message":{"content":"{\"black_square\": true}"},"finish_reason":"stop"}]}""");
        var (client, _, _, _) = Build(handler);
        var result = await client.TestAsync(Runtime("mistral", "MIS-KEY"), withImage: true);
        Assert.True(result.Ok);
        Assert.Contains("imagem foi entendida", result.Message);
        Assert.All(handler.Requests, r => { Assert.Equal("api.mistral.ai", r.Host); Assert.Equal("MIS-KEY", r.Bearer); });
        Assert.Equal("image_url", handler.Requests[1].Body["messages"]![0]!["content"]![1]!["type"]!.ToString());
    }

    [Fact]
    public async Task Test_tries_every_listed_model_and_reports_each_one()
    {
        var handler = new FakeAiHandler().Reply(200, Chat).Reply(200, Chat).Reply(200, Chat);
        var (client, _, _, _) = Build(handler);
        var result = await client.TestAsync(Runtime("nvidia", "NV-KEY", null, "a/one", "b/two", "c/three"), withImage: false);
        Assert.True(result.Ok);
        Assert.Contains("3 de 3 modelos responderam", result.Message);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(["a/one", "b/two", "c/three"], handler.Requests.Select(r => r.Body["model"]!.ToString()).Order().ToArray());
        foreach (var model in new[] { "a/one", "b/two", "c/three" }) Assert.Contains(model, result.Message);
    }

    [Fact]
    public async Task Test_reports_a_bad_key_without_leaking_it_and_asks_for_a_key_before_calling()
    {
        var handler = new FakeAiHandler().Reply(401, """{"error":{"message":"invalid key MIS-SECRET"}}""");
        var (client, _, _, _) = Build(handler);
        var bad = await client.TestAsync(Runtime("mistral", "MIS-SECRET"), withImage: false);
        Assert.False(bad.Ok);
        Assert.DoesNotContain("MIS-SECRET", bad.Message);
        Assert.Contains("401", bad.Message);

        var none = await client.TestAsync(Runtime("mistral", ""), withImage: false);
        Assert.False(none.Ok);
        Assert.Contains("chave", none.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public void Usage_screen_lists_enabled_providers_with_a_key_or_with_usage_and_their_limits()
    {
        using var t = new TempDb();
        var store = new SettingsStore(t.Db);
        var now = new DateTime(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc);
        var usage = new JsonObject();
        UsageTracker.RecordCall(usage = UsageTracker.Load(""), "groq", "openai/gpt-oss-120b", 1000, 200, true, false, now);
        UsageTracker.RecordCall(usage, "nvidia", "x", 0, 0, false, true, now.AddDays(-3));
        store.Save(new Dictionary<string, string> { [UsageTracker.StoreKey] = usage.ToJsonString(), ["ai_providers_json"] = """[{"id":"mistral","enabled":false},{"id":"groq"},{"id":"nvidia","enabled":true}]""" });
        var data = UsageReader.Read(t.Db, now, id => id == "groq");
        Assert.Equal(["groq", "nvidia"], data.Chain.Select(c => c.Id)); // mistral desligado; nvidia sem chave, mas com uso no mês
        Assert.Equal(1, data.Chain[0].Day.CallsOk);
        Assert.Equal(1000, data.Chain[0].Day.TokensIn);
        Assert.Equal(1000, data.Chain[0].Limits.Rpd);
        Assert.Equal(0, data.Chain[1].Day.CallsError);
        Assert.Equal(1, data.Chain[1].Month.CallsError);
    }

    // ---------------------------------------------------------------- modelo local na memória

    private static AiProviderRuntime LocalRuntime(string model = "odradek-local") =>
        new(AiProviders.Preset("ollama")! with { Enabled = true, Models = [model] }, "ollama");

    private static FakeAiHandler Ps(FakeAiHandler handler, params string[] loaded) =>
        handler.Reply(200, new JsonObject { ["models"] = new JsonArray(loaded.Select(n => (JsonNode?)new JsonObject { ["name"] = n }).ToArray()) }.ToJsonString());

    [Fact]
    public async Task Manual_unload_asks_ollama_to_drop_only_the_loaded_local_models_with_keep_alive_zero()
    {
        var handler = Ps(new FakeAiHandler(), "odradek-local:latest", "outro-projeto:latest").Reply(200, "{}");
        var (client, _, _, _) = Build(handler, null, LocalRuntime());
        var result = await client.UnloadLocalAsync();
        Assert.Equal(1, result.Unloaded);
        Assert.Contains("odradek-local", result.Message);
        Assert.Equal(2, handler.Requests.Count); // /api/ps e um único descarregamento: o modelo de outro projeto fica quieto
        Assert.EndsWith("/api/ps", handler.Requests[0].Url);
        Assert.EndsWith("/api/generate", handler.Requests[1].Url);
        Assert.Equal("odradek-local:latest", handler.Requests[1].Body["model"]!.ToString());
        Assert.Equal(0, handler.Requests[1].Body["keep_alive"]!.GetValue<int>());
    }

    [Fact]
    public async Task Manual_unload_reports_nothing_loaded_or_ollama_off_without_throwing()
    {
        var (client, _, _, _) = Build(Ps(new FakeAiHandler()), null, LocalRuntime());
        Assert.Equal(0, (await client.UnloadLocalAsync()).Unloaded);

        var off = new FakeAiHandler().Throw(new HttpRequestException("recusou"));
        var (client2, _, _, _) = Build(off, null, LocalRuntime());
        var result = await client2.UnloadLocalAsync();
        Assert.Equal(0, result.Unloaded);
        Assert.Contains("Ollama", result.Message);

        var (client3, _, _, _) = Build(new FakeAiHandler(), null, Runtime("mistral"));
        Assert.Contains("Nenhum provedor local", (await client3.UnloadLocalAsync()).Message);
    }

    [Fact]
    public async Task Idle_check_waits_while_the_model_is_recent_then_unloads_after_the_idle_time()
    {
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(200, Chat);
        var now = new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [], UtcNow = () => now, LocalIdle = TimeSpan.FromMinutes(5), Pause = (_, _) => Task.CompletedTask };
        var client = new AiClient(new HttpClient(handler), null, null, options, () => [LocalRuntime()]);
        await client.JsonAsync("p", Schema, Call);                 // usou o modelo local
        now += TimeSpan.FromMinutes(2);
        Assert.False(await client.UnloadIfIdleAsync());            // ainda recente: não descarrega
        Assert.Equal(2, handler.Requests.Count);
        Ps(handler, "odradek-local:latest").Reply(200, "{}");
        now += TimeSpan.FromMinutes(4);                            // 6 min parado
        Assert.True(await client.UnloadIfIdleAsync());
        Assert.EndsWith("/api/generate", handler.Requests[^1].Url);
        Assert.False(await client.UnloadIfIdleAsync());            // nada mais a fazer até o próximo uso
    }

    [Fact]
    public async Task Idle_unload_can_be_turned_off_and_cloud_providers_never_start_the_clock()
    {
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(200, Chat);
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [], LocalIdle = TimeSpan.Zero };
        var client = new AiClient(new HttpClient(handler), null, null, options, () => [LocalRuntime()]);
        await client.JsonAsync("p", Schema, Call);
        Assert.False(await client.UnloadIfIdleAsync());

        var cloud = new FakeAiHandler().Reply(503, "{}").Reply(200, Chat);
        var (client2, _, _, _) = Build(cloud, null, Runtime("mistral"));
        await client2.JsonAsync("p", Schema, Call);
        Assert.False(await client2.UnloadIfIdleAsync());
        Assert.Equal(2, cloud.Requests.Count);
    }

    /// <summary>Acrescenta Retry-After às respostas 429 do falso.</summary>
    private sealed class RetryAfterHandler(HttpMessageHandler inner, TimeSpan wait) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if ((int)response.StatusCode == 429) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(wait);
            return response;
        }
    }
}
