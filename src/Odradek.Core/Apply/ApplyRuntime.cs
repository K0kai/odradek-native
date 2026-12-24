using System.Collections.Concurrent;

namespace Odradek.Core.Apply;

/// <summary>
/// O que a candidatura automática pede à interface: chamar a atenção do usuário. Com <c>openUrl</c>, clicar no aviso abre o endereço no
/// navegador padrão dele (onde estão a extensão e os logins), nunca na janela da automação.
/// </summary>
public interface IApplyNotifier
{
    void Attention(ApplyRun run, string message, string? openUrl = null);
}

/// <summary>Sem interface (testes, API sem janela): não avisa nada.</summary>
public sealed class NullApplyNotifier : IApplyNotifier
{
    public void Attention(ApplyRun run, string message, string? openUrl = null) { }
}

/// <summary>
/// Ponte em processo entre o executor das candidaturas, a janela e a API local (como <c>QueueRuntime</c>): aprovação do envio,
/// cookies que a extensão manda e o aviso para acordar o executor.
/// </summary>
public static class ApplyRuntime
{
    public static event Action? WakeRequested;
    public static void Wake() => WakeRequested?.Invoke();

    // ------------------------------------------------------------ aprovação do envio

    private static readonly ConcurrentDictionary<long, TaskCompletionSource<bool>> Approvals = new();

    /// <summary>Espera o usuário aprovar (true) ou recusar (false) o envio; <c>null</c> quando o prazo acaba.</summary>
    public static async Task<bool?> WaitApprovalAsync(long runId, TimeSpan timeout, CancellationToken ct)
    {
        var source = Approvals.GetOrAdd(runId, _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        try
        {
            var done = await Task.WhenAny(source.Task, Task.Delay(timeout, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return done == source.Task ? source.Task.Result : null;
        }
        finally { Approvals.TryRemove(runId, out _); }
    }

    public static bool IsWaitingApproval(long runId) => Approvals.ContainsKey(runId);

    /// <summary>Resposta da janela. Devolve false quando a execução não está esperando (aí a aprovação vale para a próxima tentativa).</summary>
    public static bool Decide(long runId, bool approve) => Approvals.TryGetValue(runId, out var source) && source.TrySetResult(approve);

    // ------------------------------------------------------------ respostas com a página aberta

    private static readonly ConcurrentDictionary<long, TaskCompletionSource<IReadOnlyDictionary<string, string>>> AnswerWaiters = new();

    /// <summary>A candidatura parou numa pergunta e espera a resposta com a página aberta; <c>null</c> quando o prazo acaba.</summary>
    public static async Task<IReadOnlyDictionary<string, string>?> WaitAnswersAsync(long runId, TimeSpan timeout, CancellationToken ct)
    {
        var source = AnswerWaiters.GetOrAdd(runId, _ => new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously));
        try
        {
            var done = await Task.WhenAny(source.Task, Task.Delay(timeout, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return done == source.Task ? source.Task.Result : null;
        }
        finally { AnswerWaiters.TryRemove(runId, out _); }
    }

    public static bool IsWaitingAnswers(long runId) => AnswerWaiters.ContainsKey(runId);

    /// <summary>Entrega as respostas à candidatura que espera com a página aberta; false se ela não está esperando (aí ela recomeça).</summary>
    public static bool DeliverAnswers(long runId, IReadOnlyDictionary<string, string> answers) =>
        AnswerWaiters.TryGetValue(runId, out var source) && source.TrySetResult(answers);

    private static readonly ConcurrentDictionary<long, IReadOnlyDictionary<string, string>> UnsavedAnswers = new();

    /// <summary>Guarda na memória (nunca no banco) as respostas que o usuário não quis salvar, de uma execução que vai recomeçar.</summary>
    public static void HoldUnsaved(long runId, IReadOnlyDictionary<string, string> answers)
    {
        // Soma às que já estavam: a execução recomeça a cada pergunta nova, e uma resposta dada antes (vaga 2626, "esquema vacinal") não pode se perder.
        if (answers.Count > 0) UnsavedAnswers.AddOrUpdate(runId, answers,
            (_, held) => held.Concat(answers).GroupBy(a => a.Key).ToDictionary(g => g.Key, g => g.Last().Value));
    }

    /// <summary>
    /// As respostas não salvas guardadas para a execução. Valem em todas as tentativas dela, até <see cref="ForgetUnsaved"/>:
    /// a execução recomeça sempre que uma pergunta nova chega, e a página volta a pedir o que já foi respondido.
    /// </summary>
    public static IReadOnlyDictionary<string, string> UnsavedFor(long runId) =>
        UnsavedAnswers.TryGetValue(runId, out var answers) ? answers : new Dictionary<string, string>();

    /// <summary>A execução terminou (enviada, manual, cancelada ou falhou): as respostas não salvas dela somem da memória.</summary>
    public static void ForgetUnsaved(long runId) => UnsavedAnswers.TryRemove(runId, out _);

    // ------------------------------------------------------------ cookies pela extensão

    private sealed record CookieSet(IReadOnlyList<BrowserCookie> Cookies, DateTime ReceivedAt);

    private static readonly ConcurrentDictionary<string, DateTime> Requested = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, CookieSet> Received = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, TaskCompletionSource<IReadOnlyList<BrowserCookie>>> Waiters = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> LastSession = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Resumo da sessão: os cookies que indicam login no site (li_at no LinkedIn) ou, em sites desconhecidos, o conjunto de nomes. A extensão manda
    /// os cookies a cada 30 s; só uma mudança nisso (o usuário entrou no site) recomeça as candidaturas que esperavam login. Vazio = sem sessão.
    /// </summary>
    internal static string SessionSignature(string domain, IReadOnlyList<BrowserCookie> cookies)
    {
        var known = PageDetectors.SessionCookies(domain);
        var parts = known.Count > 0
            ? cookies.Where(c => known.Contains(c.Name)).Select(c => $"{c.Name}={c.Value}")
            : cookies.Where(c => PageDetectors.LooksLikeSession(c.Name)).Select(c => c.Name); // estatística e Cloudflare mudam sozinhas: não são uma sessão nova
        var list = parts.Distinct().OrderBy(p => p, StringComparer.Ordinal).ToList();
        if (list.Count == 0) return "";
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", list))))[..16];
    }

    /// <summary>Quanto tempo um pedido de cookies fica na lista que a extensão lê (o login do usuário pode demorar).</summary>
    public static TimeSpan RequestLifetime { get; set; } = TimeSpan.FromHours(2);

    /// <summary>Disparado quando chegam cookies para um domínio pedido: o executor retoma as execuções que esperavam login.</summary>
    public static event Action<string>? CookiesArrived;

    /// <summary>Domínios que a extensão deve enviar agora (os pedidos ainda válidos).</summary>
    public static IReadOnlyList<string> PendingDomains()
    {
        var now = DateTime.UtcNow;
        foreach (var (domain, at) in Requested.Where(kv => now - kv.Value > RequestLifetime).ToList()) Requested.TryRemove(domain, out _);
        return Requested.Keys.OrderBy(d => d, StringComparer.Ordinal).ToList();
    }

    /// <summary>Pede os cookies do domínio à extensão e espera a resposta (lista vazia = a extensão não tem login nele; <c>null</c> = sem resposta).</summary>
    public static async Task<IReadOnlyList<BrowserCookie>?> RequestCookiesAsync(string domain, TimeSpan timeout, CancellationToken ct)
    {
        domain = domain.Trim().TrimStart('.').ToLowerInvariant();
        if (domain.Length == 0) return null;
        if (PageDetectors.NeverCopy(domain).Count > 0) return []; // nada a copiar desses sites: não se pede a sessão do usuário
        Requested[domain] = DateTime.UtcNow;
        var waiter = Waiters.GetOrAdd(domain, _ => new TaskCompletionSource<IReadOnlyList<BrowserCookie>>(TaskCreationOptions.RunContinuationsAsynchronously));
        var done = await Task.WhenAny(waiter.Task, Task.Delay(timeout, ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        Waiters.TryRemove(new KeyValuePair<string, TaskCompletionSource<IReadOnlyList<BrowserCookie>>>(domain, waiter));
        return done == waiter.Task ? waiter.Task.Result : null;
    }

    /// <summary>Mantém o domínio na lista da extensão (execução parada esperando o usuário entrar no site).</summary>
    public static void Watch(string domain)
    {
        domain = domain.Trim().TrimStart('.').ToLowerInvariant();
        // Nesses sites a sessão é a do navegador da automação: pedir a do usuário só faria a extensão ler cookies à toa.
        if (domain.Length > 0 && PageDetectors.NeverCopy(domain).Count == 0) Requested[domain] = DateTime.UtcNow;
    }

    /// <summary>
    /// Cookies que a extensão mandou. Só entram os de domínios pedidos; o resto é descartado. Os tokens de sessão
    /// (<see cref="PageDetectors.NeverCopy"/>, o <c>li_at</c> do LinkedIn) ficam de fora: copiá-los para o navegador da automação
    /// faz o site invalidar a sessão e derruba o login no navegador do usuário.
    /// </summary>
    public static bool Deliver(string domain, IReadOnlyList<BrowserCookie> cookies)
    {
        domain = domain.Trim().TrimStart('.').ToLowerInvariant();
        if (!Requested.ContainsKey(domain)) return false;
        var relevant = cookies.Where(c => DomainMatches(c.Domain, domain) && PageDetectors.Copyable(domain, c.Name)).ToList();
        Received[domain] = new CookieSet(relevant, DateTime.UtcNow);
        if (Waiters.TryGetValue(domain, out var waiter)) waiter.TrySetResult(relevant);
        var signature = SessionSignature(domain, relevant);
        var previous = LastSession.TryGetValue(domain, out var last) ? last : null;
        LastSession[domain] = signature;
        if (signature.Length > 0 && signature != previous) CookiesArrived?.Invoke(domain);
        return true;
    }

    /// <summary>Os últimos cookies recebidos para o domínio (para pôr no navegador antes de abrir a vaga).</summary>
    public static IReadOnlyList<BrowserCookie> Latest(string domain) =>
        Received.TryGetValue(domain.Trim().TrimStart('.').ToLowerInvariant(), out var set) ? set.Cookies : [];

    /// <summary>Esquece o pedido (login resolvido ou execução encerrada).</summary>
    public static void Forget(string domain)
    {
        domain = domain.Trim().TrimStart('.').ToLowerInvariant();
        Requested.TryRemove(domain, out _);
        Received.TryRemove(domain, out _); // o perfil do navegador da candidatura já guarda a sessão
        LastSession.TryRemove(domain, out _);
    }

    public static bool DomainMatches(string cookieDomain, string domain)
    {
        var host = cookieDomain.Trim().TrimStart('.').ToLowerInvariant();
        return host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);
    }

    /// <summary>Limpa tudo (testes).</summary>
    internal static void Reset()
    {
        Requested.Clear();
        Received.Clear();
        Waiters.Clear();
        Approvals.Clear();
        LastSession.Clear();
        AnswerWaiters.Clear();
        UnsavedAnswers.Clear();
    }
}
