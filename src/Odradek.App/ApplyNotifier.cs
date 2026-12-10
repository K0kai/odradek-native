using System.Diagnostics;
using Avalonia;
using Avalonia.Threading;
using Odradek.Core.Apply;

namespace Odradek.App;

/// <summary>
/// Avisos da candidatura automática. Com endereço, o clique abre a página no navegador padrão do usuário (com a extensão e os logins
/// dele), nunca na janela da automação; sem endereço, traz o Odradek para a frente em Filas → Candidaturas.
/// </summary>
internal sealed class ApplyNotifier : IApplyNotifier
{
    public void Attention(ApplyRun run, string message, string? openUrl = null)
    {
        Program.Log($"Candidatura #{run.Id} (vaga #{run.JobId}): {message}");
        Toast.Show(message, () =>
        {
            if (openUrl is { Length: > 0 }) OpenInDefaultBrowser(openUrl);
            else Dispatcher.UIThread.Post(() =>
            {
                (Application.Current as App)?.ShowWindow();
                MainWindow.Instance?.ShowApplyRuns();
            });
        });
    }

    /// <summary>Abre no navegador padrão do Windows; só http(s), para um endereço vindo de uma página nunca executar outra coisa.</summary>
    public static void OpenInDefaultBrowser(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { Program.Log("Não foi possível abrir o navegador: " + ex.Message); }
    }
}
