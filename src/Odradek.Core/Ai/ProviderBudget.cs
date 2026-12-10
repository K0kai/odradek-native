namespace Odradek.Core.Ai;

/// <summary>Por que o app pulou um provedor sem chamá-lo.</summary>
public enum BudgetSkip
{
    None,
    /// <summary>Limite por minuto: esperar resolve.</summary>
    Minute,
    /// <summary>Limite do dia (UTC) esgotado.</summary>
    Daily,
    /// <summary>O pedido sozinho não cabe no contexto ou nos tokens por minuto do provedor.</summary>
    Context,
    /// <summary>O pedido leva imagem e o provedor não aceita.</summary>
    Vision,
}

/// <summary>
/// Conta chamadas e tokens estimados de cada provedor para respeitar os limites gratuitos antes de chamar. Fica em memória:
/// ao reiniciar o app os contadores zeram, e um 429 do provedor volta a pausar o modelo (ver o cooldown do <see cref="AiClient"/>).
/// </summary>
public sealed class ProviderBudget(Func<DateTime>? utcNow = null)
{
    private readonly Func<DateTime> _now = utcNow ?? (() => DateTime.UtcNow);
    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<(DateTime At, long Tokens)>> _minute = [];
    private readonly record struct DayCount(DateOnly Day, long Calls, long Tokens);
    private readonly Dictionary<string, DayCount> _day = [];

    /// <summary>Tokens estimados de um pedido: ~4 caracteres por token na entrada, mais a saída pedida e ~1.500 se houver imagem.</summary>
    public static long Estimate(string prompt, int maxOutputTokens, bool hasImage) => prompt.Length / 4 + maxOutputTokens + (hasImage ? 1500 : 0);

    private static string Key(AiProviderEntry entry, string model, bool daily) => daily && entry.Limits.DailyShared ? entry.Id : $"{entry.Id}|{model}";

    public (BudgetSkip Kind, string Detail) Check(AiProviderEntry entry, string model, long estimatedTokens, bool needsVision)
    {
        if (needsVision && !entry.Vision) return (BudgetSkip.Vision, "sem imagem");
        var limits = entry.Limits;
        if (limits.ContextTokens > 0 && estimatedTokens > limits.ContextTokens) return (BudgetSkip.Context, $"pedido de ~{estimatedTokens} tokens passa do contexto ({limits.ContextTokens})");
        if (limits.Tpm > 0 && estimatedTokens > limits.Tpm) return (BudgetSkip.Context, $"pedido de ~{estimatedTokens} tokens passa do limite por minuto ({limits.Tpm})");
        if (limits.Tpd > 0 && estimatedTokens > limits.Tpd) return (BudgetSkip.Context, $"pedido de ~{estimatedTokens} tokens passa do limite do dia ({limits.Tpd})");
        var now = _now();
        lock (_gate)
        {
            var today = DateOnly.FromDateTime(now);
            if (_day.TryGetValue(Key(entry, model, true), out var day) && day.Day == today)
            {
                if (limits.Rpd > 0 && day.Calls >= limits.Rpd) return (BudgetSkip.Daily, $"{day.Calls}/{limits.Rpd} chamadas hoje");
                if (limits.Tpd > 0 && day.Tokens + estimatedTokens > limits.Tpd) return (BudgetSkip.Daily, $"~{day.Tokens}/{limits.Tpd} tokens hoje");
            }
            if (limits.Rpm > 0 || limits.Tpm > 0)
            {
                var window = Window(Key(entry, model, false), now);
                if (limits.Rpm > 0 && window.Count >= limits.Rpm) return (BudgetSkip.Minute, $"{window.Count}/{limits.Rpm} chamadas no último minuto");
                if (limits.Tpm > 0 && window.Sum(w => w.Tokens) + estimatedTokens > limits.Tpm) return (BudgetSkip.Minute, "tokens do último minuto no limite");
            }
        }
        return (BudgetSkip.None, "");
    }

    /// <summary>Registra uma tentativa (mesmo as que falham: o provedor também as conta).</summary>
    public void Note(AiProviderEntry entry, string model, long estimatedTokens)
    {
        var now = _now();
        lock (_gate)
        {
            Window(Key(entry, model, false), now).Enqueue((now, estimatedTokens));
            var key = Key(entry, model, true);
            var today = DateOnly.FromDateTime(now);
            var day = _day.TryGetValue(key, out var found) && found.Day == today ? found : new DayCount(today, 0, 0);
            _day[key] = new DayCount(today, day.Calls + 1, day.Tokens + estimatedTokens);
        }
    }

    /// <summary>Marca o dia como esgotado (o provedor respondeu 429 de cota diária).</summary>
    public void ExhaustToday(AiProviderEntry entry, string model)
    {
        var now = _now();
        lock (_gate)
        {
            var key = Key(entry, model, true);
            var today = DateOnly.FromDateTime(now);
            var day = _day.TryGetValue(key, out var found) && found.Day == today ? found : new DayCount(today, 0, 0);
            _day[key] = new DayCount(today, Math.Max(day.Calls, entry.Limits.Rpd), Math.Max(day.Tokens, entry.Limits.Tpd));
        }
    }

    /// <summary>Chamadas e tokens estimados de hoje (UTC) de um provedor, somando os modelos. Alimenta Uso e cotas.</summary>
    public (long Calls, long Tokens) Today(string providerId)
    {
        var today = DateOnly.FromDateTime(_now());
        lock (_gate)
            return _day.Where(kv => (kv.Key == providerId || kv.Key.StartsWith(providerId + "|", StringComparison.Ordinal)) && kv.Value.Day == today)
                .Aggregate((0L, 0L), (sum, kv) => (sum.Item1 + kv.Value.Calls, sum.Item2 + kv.Value.Tokens));
    }

    /// <summary>Segundos até a virada do dia UTC (quando a cota diária volta).</summary>
    public TimeSpan UntilTomorrow()
    {
        var now = _now();
        return now.Date.AddDays(1) - now;
    }

    private Queue<(DateTime At, long Tokens)> Window(string key, DateTime now)
    {
        if (!_minute.TryGetValue(key, out var queue)) _minute[key] = queue = new();
        while (queue.Count > 0 && now - queue.Peek().At >= TimeSpan.FromSeconds(60)) queue.Dequeue();
        return queue;
    }
}
