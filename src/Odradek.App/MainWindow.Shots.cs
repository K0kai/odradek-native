using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Media.Imaging;

namespace Odradek.App;

public partial class MainWindow
{
    /// <summary>Capturas das telas (ODRADEK_SHOTS=pasta): uma PNG por tela, para conferir o visual sem tirar print à mão.</summary>
    private async Task ShotsAsync(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            await Task.Delay(2500);
            foreach (var (page, label) in Pages)
            {
                NavList.SelectedIndex = Array.FindIndex(Pages, p => p.Page == page);
                await Task.Delay(1200);
                if (page == Page.Jobs)
                {
                    foreach (var key in new[] { "ignored", "applied", "triage:discarded" })
                    {
                        SelectStatus(key); await Task.Delay(1200);
                        JobsList.SelectedIndex = _jobs.Count > 0 ? 0 : -1; await Task.Delay(500);
                        Save(Path.Combine(folder, $"0-Jobs-{key.Replace(':', '-')}.png"));
                        // o detalhe é longo: mais duas capturas, rolando até o meio e o fim
                        if (DetailTitle.FindAncestorOfType<ScrollViewer>() is { } scroll && scroll.Extent.Height > scroll.Viewport.Height)
                            for (var part = 1; part <= 2; part++)
                            {
                                scroll.Offset = new Vector(0, Math.Min(scroll.Extent.Height - scroll.Viewport.Height, scroll.Viewport.Height * 0.9 * part)); await Task.Delay(400);
                                Save(Path.Combine(folder, $"0-Jobs-{key.Replace(':', '-')}-rolagem{part}.png"));
                            }
                    }
                    SelectStatus("worth"); await Task.Delay(800);
                    BulkToggleButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); await Task.Delay(500); // o "Ignorar em lote" aberto
                    Save(Path.Combine(folder, "1-Jobs-lote.png"));
                    BulkExpander.IsVisible = false; await Task.Delay(400);
                }
                if (page == Page.Assistant && AssistantHost.Children.Contains(AssistantEmpty))
                {
                    AssistantHost.Children.Remove(AssistantEmpty);
                    AssistantHost.Children.Add(Bubble("user", "Quantos anos de experiência você tem com Python?"));
                    AssistantHost.Children.Add(Bubble("assistant", "Tenho cerca de 2 anos de experiência prática com Python, em automações e integrações com APIs.")); await Task.Delay(300);
                }
                if (page == Page.Activity)
                {
                    QueueTabs.SelectedIndex = 0; QueueList.SelectedIndex = _queueRows.Count > 0 ? 0 : -1; await Task.Delay(900);
                    Save(Path.Combine(folder, $"{(int)page}-{page}.png"));
                    if (_queueRows.FirstOrDefault(r => r.Item.Decision is not null) is { } decided) // a triagem com decisão, checklist e histórico
                    {
                        QueueList.SelectedItem = decided; await Task.Delay(1000);
                        Save(Path.Combine(folder, $"{(int)page}-{page}-decisao.png"));
                        if (QueueDetailContent.FindAncestorOfType<ScrollViewer>() is { } queueScroll && queueScroll.Extent.Height > queueScroll.Viewport.Height)
                        {
                            queueScroll.Offset = new Vector(0, queueScroll.Extent.Height); await Task.Delay(400);
                            Save(Path.Combine(folder, $"{(int)page}-{page}-decisao-fim.png"));
                        }
                    }
                    if (_queueRows.FirstOrDefault(r => r.Item.Status is "retry_wait" or "failed") is { } troubled) // IA indisponível: um modelo por linha
                    {
                        QueueList.SelectedItem = troubled; await Task.Delay(1000);
                        if (QueueDetailContent.FindAncestorOfType<ScrollViewer>() is { } top) { top.Offset = new Vector(0, 0); await Task.Delay(400); }
                        Save(Path.Combine(folder, $"{(int)page}-{page}-espera.png")); // o topo: "Aprovar vaga" / "Descartar vaga" de quem ainda espera
                        if (QueueDetailContent.Children.OfType<Expander>().FirstOrDefault() is { } history)
                        {
                            history.IsExpanded = true; await Task.Delay(400);
                            if (QueueDetailContent.FindAncestorOfType<ScrollViewer>() is { } troubledScroll) { troubledScroll.Offset = new Vector(0, troubledScroll.Extent.Height); await Task.Delay(400); }
                        }
                        Save(Path.Combine(folder, $"{(int)page}-{page}-erro.png"));
                    }
                    await BulkShotAsync(QueueBulkExpander, Path.Combine(folder, $"{(int)page}-{page}-lote.png"));
                    QueueTabs.SelectedIndex = LinkedInTabIndex; await Task.Delay(600);
                    LinkedInList.SelectedIndex = _linkedInRows.Count > 0 ? 0 : -1; await Task.Delay(500);
                    Save(Path.Combine(folder, $"{(int)page}-{page}-linkedin.png"));
                    await BulkShotAsync(LinkedInBulkExpander, Path.Combine(folder, $"{(int)page}-{page}-linkedin-lote.png"));
                    QueueTabs.SelectedIndex = IndeedTabIndex; await Task.Delay(600);
                    IndeedList.SelectedIndex = _indeedRows.Count > 0 ? 0 : -1; await Task.Delay(500);
                    Save(Path.Combine(folder, $"{(int)page}-{page}-indeed.png"));
                    QueueTabs.SelectedIndex = LogsTabIndex; await Task.Delay(700);
                    Save(Path.Combine(folder, $"{(int)page}-{page}-logs.png"));
                    QueueTabs.SelectedIndex = UsageTabIndex; await Task.Delay(1500);
                    Save(Path.Combine(folder, $"{(int)page}-{page}-uso.png"));
                    QueueTabs.SelectedIndex = 0;
                    continue;
                }
                if (page == Page.Apply)
                {
                    ApplyList.SelectedIndex = _applyRows.Count > 0 ? 0 : -1; await Task.Delay(800);
                    Save(Path.Combine(folder, $"{(int)page}-{page}.png"));
                    await BulkShotAsync(ApplyBulkExpander, Path.Combine(folder, $"{(int)page}-{page}-lote.png"));
                    if (_applyRows.FirstOrDefault(r => r.State == Odradek.Core.Apply.ApplyStates.Question) is { } asking)
                    {
                        ApplyList.SelectedItem = asking; await Task.Delay(900); // a candidatura que pergunta: campos e a caixa "Salvar"
                        Save(Path.Combine(folder, $"{(int)page}-{page}-pergunta.png"));
                    }
                    if (_applyDetail is { ScreenshotPath: { Length: > 0 } shot } && File.Exists(shot) && ImageViewerWindow.Show(this, shot, "captura") is { } viewer)
                    {
                        await Task.Delay(900);
                        Save(Path.Combine(folder, $"{(int)page}-{page}-captura-ajustada.png"), viewer);
                        viewer.ShowAt(1, new Vector(0, 2200)); await Task.Delay(600);
                        Save(Path.Combine(folder, $"{(int)page}-{page}-captura-100.png"), viewer);
                        viewer.Close();
                    }
                    continue;
                }
                Save(Path.Combine(folder, $"{(int)page}-{page}.png"));
                if (page == Page.Settings)
                {
                    for (var tab = 1; tab < SettingsTabs.ItemCount; tab++) // as editáveis e as fixas (Currículos, Respostas salvas, Aparência)
                    {
                        SettingsTabs.SelectedIndex = tab; await Task.Delay(700);
                        Save(Path.Combine(folder, $"{(int)page}-{page}-{tab}.png"));
                    }
                    SettingsTabs.SelectedIndex = 0;
                    await GuideShotsAsync(folder, "");
                }
            }
            NavList.SelectedIndex = Array.FindIndex(Pages, p => p.Page == Page.Jobs); Width = 1280; Height = 860; SelectStatus("worth"); ThemeBox.SelectedIndex = 1; await Task.Delay(1000);
            Save(Path.Combine(folder, "11-Tema-claro.png"));
            ThemeBox.SelectedIndex = 2; await Task.Delay(1000);
            Save(Path.Combine(folder, "12-Tema-escuro.png"));
            await GuideShotsAsync(folder, "-escuro");
            // A linha de atualização só existe no app instalado (o atualizador fica desligado nas capturas): aqui ela é mostrada à mão.
            VersionText.Text = "Versão 2026.1231.2359"; UpdateButton.IsVisible = true; // o texto mais largo que a linha precisa caber
            await Task.Delay(300);
            Save(Path.Combine(folder, "14-Atualizacao-parada.png"));
            UpdateText.Text = "Nova versão 2026.1231.2359"; UpdateButton.Content = "Atualizar"; UpdateButton.Classes.Set("ready", true);
            await Task.Delay(300);
            Save(Path.Combine(folder, "15-Atualizacao-pronta.png"));
            UpdateButton.IsVisible = false; UpdateText.Text = "";
            ThemeBox.SelectedIndex = 3; await Task.Delay(1000);
            Save(Path.Combine(folder, "13-Tema-dracula.png"));
            ThemeBox.SelectedIndex = 4; await Task.Delay(1000);
            Save(Path.Combine(folder, "13-Tema-midnight.png"));
            Toast.Show("O Odradek continua rodando na bandeja. Use Sair no menu do ícone para encerrar."); await Task.Delay(1200);
            if (Toast.Current is { } toast)
            {
                Program.Log($"SHOTS toast: posição {toast.Position}, tamanho {toast.Bounds.Width}x{toast.Bounds.Height}, área útil {Screens.Primary?.WorkingArea}");
                using var shot = new RenderTargetBitmap(new PixelSize((int)toast.Bounds.Width, (int)toast.Bounds.Height), new Vector(96, 96));
                shot.Render(toast); shot.Save(Path.Combine(folder, "10-Toast.png"));
            }
            NavList.SelectedIndex = Array.FindIndex(Pages, p => p.Page == Page.Jobs); Width = 900; Height = 600; await Task.Delay(1200);
            Save(Path.Combine(folder, "9-Jobs-minimo.png"));
        }
        catch (Exception ex) { Program.Log("SHOTS erro: " + ex); }
        if (Avalonia.Application.Current is App app) await app.QuitAsync();
    }

    /// <summary>O "Cancelar em lote" aberto, com "Todas" marcada.</summary>
    private async Task BulkShotAsync(Expander expander, string path)
    {
        expander.IsExpanded = true; await Task.Delay(700);
        if (expander.Content is BulkCancelPanel panel) panel.GetVisualDescendants().OfType<CheckBox>().First().IsChecked = true;
        await Task.Delay(400);
        Save(path);
        expander.IsExpanded = false;
    }

    /// <summary>Cada guia, uma captura por altura de tela até o fim da rolagem.</summary>
    private async Task GuideShotsAsync(string folder, string suffix)
    {
        foreach (var guide in Guides.All)
        {
            var window = GuidesWindow.Show(this, guide.Id);
            await Task.Delay(600);
            var scroll = window.Page;
            for (var part = 0; ; part++)
            {
                var offset = Math.Min(Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height), scroll.Viewport.Height * part);
                scroll.Offset = new Vector(0, offset); await Task.Delay(300);
                Save(Path.Combine(folder, $"guia-{guide.Id}{suffix}-{part}.png"), window);
                if (offset + scroll.Viewport.Height >= scroll.Extent.Height - 1) break;
            }
        }
        GuidesWindow.Show(this, Guides.Start).Close();
    }

    private void Save(string path, Window? window = null)
    {
        window ??= this;
        var size = new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height);
        using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
        bitmap.Render(window);
        bitmap.Save(path);
    }
}
