using Odradek.Core.Ai;

namespace Odradek.Core.Apply;

/// <summary>
/// Nenhum modelo respondeu no meio da candidatura: em vez de largar o formulário, a mesma chamada é repetida com a página aberta.
/// Esgotadas as esperas, a falha sobe e a execução volta para a fila.
/// </summary>
public static class AiRetry
{
    public static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call, IReadOnlyList<TimeSpan> delays, Action<string> log, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await call(ct); }
            catch (AiUnavailableException) when (attempt < delays.Count)
            {
                log($"IA indisponível; tentando de novo nesta página em {delays[attempt].TotalSeconds:0} s ({attempt + 1} de {delays.Count})");
                await Task.Delay(delays[attempt], ct);
            }
        }
    }
}
