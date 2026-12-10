using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Odradek.App;

/// <summary>
/// O corpo do "Cancelar em lote" das filas: "Todas", uma caixa por situação (com a contagem) e o botão que cancela o marcado.
/// A confirmação é a mesma de dois cliques das outras ações destrutivas.
/// </summary>
public sealed class BulkCancelPanel : StackPanel
{
    private readonly CheckBox _all = new() { Content = "Todas", Margin = new Avalonia.Thickness(0, 0, 18, 0), FontWeight = FontWeight.SemiBold };
    private readonly List<(CheckBox Box, string Key, string Label)> _boxes = [];
    private volatile string[] _selected = []; // lido fora da tela pela contagem da confirmação
    private bool _syncing;

    /// <summary>As situações marcadas.</summary>
    public IReadOnlyCollection<string> Selected => _selected;

    public Button Confirm { get; } = new() { Content = "Cancelar marcados", Classes = { "danger" } };
    public Button Back { get; } = new() { Content = "Voltar", IsVisible = false };

    /// <summary>A marcação mudou: o que estava para ser confirmado não vale mais.</summary>
    public event Action? SelectionChanged;

    public BulkCancelPanel(IReadOnlyList<(string Key, string Label)> options, string help, Control? extra = null)
    {
        Spacing = 8;
        var choices = new WrapPanel();
        choices.Children.Add(_all);
        foreach (var (key, label) in options)
        {
            var box = new CheckBox { Content = label, Margin = new Avalonia.Thickness(0, 0, 14, 0) };
            box.IsCheckedChanged += (_, _) => Sync();
            _boxes.Add((box, key, label));
            choices.Children.Add(box);
        }
        _all.IsCheckedChanged += (_, _) =>
        {
            if (_syncing) return;
            _syncing = true;
            foreach (var (box, _, _) in _boxes) box.IsChecked = _all.IsChecked == true;
            _syncing = false;
            Sync();
        };
        Children.Add(choices);
        if (extra is not null) Children.Add(extra);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(Confirm);
        buttons.Children.Add(Back);
        Children.Add(buttons);
        Children.Add(new TextBlock { Text = help, TextWrapping = TextWrapping.Wrap, Classes = { "muted" } });
    }

    private void Sync()
    {
        if (_syncing) return;
        _syncing = true;
        _selected = _boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Key).ToArray();
        _all.IsChecked = _selected.Length == _boxes.Count;
        _syncing = false;
        SelectionChanged?.Invoke();
    }

    public void ShowCounts(IReadOnlyDictionary<string, int> counts)
    {
        foreach (var (box, key, label) in _boxes) box.Content = $"{label} ({counts.GetValueOrDefault(key)})";
        _all.Content = $"Todas ({_boxes.Sum(b => counts.GetValueOrDefault(b.Key))})";
    }
}
