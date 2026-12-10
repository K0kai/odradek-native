using Avalonia.Controls;
using Odradek.Core;
using Odradek.Core.Actions;
using Odradek.Core.Data;

namespace Odradek.App;

/// <summary>"Ignorar em lote" da fila de IA: tira da fila, sem gastar IA, as vagas cujo título contém um texto.</summary>
public partial class MainWindow
{
    private const int IgnorePreviewRows = 8;

    private volatile string _ignoreFilter = "";
    private volatile bool _ignoreRemember = true;
    private TextBlock? _ignorePreview;

    private void WireBulkIgnore()
    {
        var text = new TextBox { PlaceholderText = "Título contém… (ex.: pizzaiolo)", MinWidth = 320, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        var remember = new CheckBox { Content = "Adicionar o texto à lista negra de títulos (vale também para as próximas vagas)", IsChecked = true };
        _ignorePreview = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "muted" }, Text = "Digite um texto para ver as vagas da fila que casam." };
        var confirm = new Button { Content = "Ignorar as vagas encontradas", Classes = { "danger" } };
        var back = new Button { Content = "Voltar", IsVisible = false };
        var buttons = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(confirm);
        buttons.Children.Add(back);
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(text);
        panel.Children.Add(_ignorePreview);
        panel.Children.Add(remember);
        panel.Children.Add(buttons);
        panel.Children.Add(new TextBlock
        {
            Text = "As vagas ignoradas saem da fila e vão para as descartadas, sem nenhuma chamada de IA. Só entram itens que ainda não começaram.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "muted" },
        });
        QueueIgnoreExpander.Content = panel;

        text.TextChanged += (_, _) =>
        {
            _ignoreFilter = (text.Text ?? "").Trim();
            ResetConfirmations();
            _ = RenderIgnorePreviewAsync();
        };
        remember.IsCheckedChanged += (_, _) => _ignoreRemember = remember.IsChecked == true;
        QueueIgnoreExpander.Expanded += (_, _) => _ = RenderIgnorePreviewAsync();
        QueueIgnoreExpander.Collapsed += (_, _) => ResetConfirmations();
        WireConfirm(confirm, back, IgnoreByTitle,
            () => _ignoreFilter.Length == 0 ? 0 : new QueueActions(_database).ActiveTriageItems(_ignoreFilter).Count,
            n => $"Confirmar: ignorar {n}", nothing: "Nenhuma vaga da fila tem esse texto no título.", after: () => _ = RenderIgnorePreviewAsync());
    }

    private string IgnoreByTitle()
    {
        var filter = _ignoreFilter;
        if (filter.Length == 0) return "Digite o texto do título.";
        var queue = new QueueActions(_database);
        var ids = queue.ActiveTriageItems(filter).Select(i => i.QueueId).ToList();
        var ignored = queue.IgnoreJobs(ids, _ => $"Ignorada manualmente em lote: título contém \"{filter}\".");
        if (!_ignoreRemember) return $"{ignored} vaga(s) ignorada(s) e retirada(s) da fila.";
        var store = new SettingsStore(_database);
        store.Set(TitleFilter.SettingKey, TitleFilter.Append(store.Get(TitleFilter.SettingKey), filter));
        return $"{ignored} vaga(s) ignorada(s) e retirada(s) da fila; \"{filter}\" entrou na lista negra.";
    }

    private async Task RenderIgnorePreviewAsync()
    {
        if (_ignorePreview is null || !QueueIgnoreExpander.IsExpanded) return;
        var filter = _ignoreFilter;
        if (filter.Length == 0) { _ignorePreview.Text = "Digite um texto para ver as vagas da fila que casam."; return; }
        try
        {
            var items = await Task.Run(() => new QueueActions(_database).ActiveTriageItems(filter));
            if (filter != _ignoreFilter) return; // o texto mudou enquanto contava
            _ignorePreview.Text = items.Count == 0
                ? "Nenhuma vaga da fila tem esse texto no título."
                : $"{items.Count} vaga(s) na fila:\n" + string.Join("\n", items.Take(IgnorePreviewRows).Select(i => $"• {i.Title} — {i.Company}"))
                    + (items.Count > IgnorePreviewRows ? $"\n… e mais {items.Count - IgnorePreviewRows}." : "");
        }
        catch (Exception ex) { Program.Log("Fila (prévia do ignorar em lote): " + ex.Message); }
    }
}
