using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Odradek.Core;
using Odradek.Core.Apply;

namespace Odradek.App;

/// <summary>Filas › Respostas salvas: o que o usuário deixou salvo ao responder perguntas de formulário, para ver, copiar e apagar.</summary>
public partial class MainWindow
{
    private bool OnSavedTab => _page == Page.Settings && ReferenceEquals(SettingsTabs.SelectedItem, SettingsSavedTab);

    private static readonly Dictionary<string, string> PersonalLabels = new()
    {
        ["gender"] = "gênero", ["sex"] = "sexo", ["sexual_orientation"] = "orientação sexual", ["race"] = "raça/cor", ["religion"] = "religião", ["disability"] = "deficiência",
    };

    private void WireSavedAnswersTab()
    {
        WireConfirm(SavedClearButton, SavedClearCancel,
            () => ApplyStoreOrNull is { } store ? $"{store.DeleteAllSavedAnswers()} resposta(s) apagada(s)." : "Sem acesso ao banco.",
            () => ApplyStoreOrNull?.SavedAnswers().Count ?? 0,
            n => $"Confirmar: apagar {n} resposta(s)", nothing: "Nenhuma resposta salva.",
            after: () => _ = LoadSavedAnswersAsync());
    }

    /// <summary>Relê as respostas salvas do banco e refaz a lista.</summary>
    private async Task LoadSavedAnswersAsync()
    {
        if (ApplyStoreOrNull is not { } store) return;
        List<ApplyStore.SavedAnswer> rows;
        try { rows = await Task.Run(store.SavedAnswers); }
        catch (Exception ex) { Notify($"Não foi possível ler as respostas salvas: {ex.Message}", true); return; }
        SavedHost.Children.Clear();
        var own = rows.Count(r => !r.IsGeneral);
        SavedSummary.Text = rows.Count == 0
            ? "Nenhuma resposta salva. Ao responder uma pergunta em Candidaturas, marque “Salvar para as próximas vagas”."
            : $"{own} resposta(s) a perguntas de formulário" + (rows.Count > own ? $" e {rows.Count - own} resposta(s) pessoal(is) que valem em qualquer site." : ".");
        foreach (var row in rows) SavedHost.Children.Add(SavedRow(row, store));
    }

    private Border SavedRow(ApplyStore.SavedAnswer row, ApplyStore store)
    {
        var title = row.IsGeneral
            ? $"Pergunta pessoal: {PersonalLabels.GetValueOrDefault(row.Question[ApplyStore.PersonalPrefix.Length..], row.Question)} (vale em qualquer site)"
            : Text.Take(row.Question.Trim(), 400);
        var when = DateTime.TryParse(row.UpdatedAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? $"salva em {at.ToLocalTime():dd/MM/yyyy HH:mm}" : "";
        var copy = new Button { Content = "Copiar resposta", Classes = { "quiet", "link" }, Padding = new Avalonia.Thickness(0, 2, 12, 2) };
        copy.Click += async (_, _) => Notify(await Ui.CopyAsync(copy, row.Answer) ? "Resposta copiada." : "Não foi possível copiar a resposta.", false);
        var delete = new Button { Content = "Apagar", Classes = { "quiet", "link" }, Padding = new Avalonia.Thickness(0, 2, 0, 2) };
        delete.Click += (_, _) => _ = RunAsync(() => store.DeleteSavedAnswer(row.Id) ? "Resposta apagada; a pergunta volta para você na próxima vez." : "Esta resposta já tinha sido apagada.",
            () => _ = LoadSavedAnswersAsync());
        return new Border
        {
            Classes = { "card" },
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new SelectableTextBlock { Text = title, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold },
                    new SelectableTextBlock { Text = Text.Take(row.Answer, 1500), TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = when, Classes = { "muted" } },
                    new StackPanel { Orientation = Orientation.Horizontal, Children = { copy, delete } },
                },
            },
        };
    }
}
