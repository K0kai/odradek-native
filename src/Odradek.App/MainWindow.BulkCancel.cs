using Avalonia.Controls;
using Odradek.Core.Actions;
using Odradek.Core.Apply;
using Odradek.Core.Collector;

namespace Odradek.App;

/// <summary>"Cancelar em lote" de cada fila: um filtro que abre e fecha, com a opção "Todas".</summary>
public partial class MainWindow
{
    private BulkCancelPanel? _aiBulk, _linkedInBulk, _applyBulk;
    private volatile string _aiBulkKind = "";

    private void WireBulkCancel()
    {
        var kinds = new List<(string Key, string Label)> { ("", "Todos os tipos") };
        kinds.AddRange(Format.QueueKinds.Where(k => k.Key != "linkedin_apply").Select(k => (k.Key, k.Value)));
        var kind = new ComboBox { ItemsSource = kinds.Select(k => k.Label).ToList(), SelectedIndex = 0, MinWidth = 240 };
        _aiBulk = new BulkCancelPanel(QueueActions.CancelOptions,
            "Os cancelados saem da fila. “Reenfileirar falhas” os traz de volta (junto com os que falharam).", kind);
        kind.SelectionChanged += (_, _) =>
        {
            _aiBulkKind = kinds[Math.Max(0, kind.SelectedIndex)].Key;
            ResetConfirmations();
            _ = RenderAiBulkCountsAsync();
        };
        WireBulk(QueueBulkExpander, _aiBulk, () => _ = RenderAiBulkCountsAsync(),
            () => new QueueActions(_database).CancelCounts(_aiBulkKind).Where(c => _aiBulk.Selected.Contains(c.Key)).Sum(c => c.Value),
            () => $"{new QueueActions(_database).CancelMany(_aiBulk.Selected, _aiBulkKind)} item(ns) cancelado(s).");

        _linkedInBulk = new BulkCancelPanel(LinkedInQueue.CancelOptions,
            "As vagas canceladas saem da fila sem serem lidas. Para trazê-las de volta, envie de novo pela extensão.");
        WireBulk(LinkedInBulkExpander, _linkedInBulk, ShowLinkedInBulkCounts,
            () => Program.LinkedIn?.CancelCounts().Where(c => _linkedInBulk.Selected.Contains(c.Key)).Sum(c => c.Value) ?? 0,
            () => $"{Program.LinkedIn?.Remove(_linkedInBulk.Selected) ?? 0} vaga(s) retirada(s) da fila.");

        _applyBulk = new BulkCancelPanel(ApplyQueue.CancelOptions,
            "As canceladas vão para “Encerradas”; a vaga continua onde está. Uma que já clicou em enviar não é interrompida.");
        WireBulk(ApplyBulkExpander, _applyBulk, () => _ = RenderApplyRunsAsync(),
            () => ApplyStoreOrNull is { } store ? ApplyQueue.Cancellable(store.List(), _applyBulk.Selected).Count : 0,
            CancelApplyRuns);
    }

    private void WireBulk(Expander expander, BulkCancelPanel panel, Action refresh, Func<int> count, Func<string> work)
    {
        expander.Content = panel;
        expander.Expanded += (_, _) => refresh();
        expander.Collapsed += (_, _) => ResetConfirmations();
        panel.SelectionChanged += ResetConfirmations;
        WireConfirm(panel.Confirm, panel.Back, work, count, n => $"Confirmar: cancelar {n}", nothing: "Nada marcado para cancelar.", after: refresh);
    }

    private string CancelApplyRuns()
    {
        if (ApplyStoreOrNull is not { } store || _applyBulk is null) return "As candidaturas ainda não iniciaram.";
        var runner = Program.EnginesCreated ? Program.Engines.Apply : null;
        var runs = ApplyQueue.Cancellable(store.List(), _applyBulk.Selected);
        // As que esperam saem primeiro: se a em andamento saísse antes, a próxima da fila começaria no meio do lote.
        var cancelled = runs.OrderBy(run => run.State == ApplyStates.Pending ? 0 : 1).Count(run => runner?.CancelOne(run.Id) ?? store.Dismiss(run.Id));
        return cancelled == runs.Count ? $"{cancelled} candidatura(s) cancelada(s)."
            : $"{cancelled} cancelada(s); {runs.Count - cancelled} já tinha(m) terminado ou clicado em enviar.";
    }

    private async Task RenderAiBulkCountsAsync()
    {
        if (_aiBulk is null || !QueueBulkExpander.IsExpanded) return;
        try { _aiBulk.ShowCounts(await Task.Run(() => new QueueActions(_database).CancelCounts(_aiBulkKind))); }
        catch (Exception ex) { Program.Log("Fila (contagem do cancelamento): " + ex.Message); }
    }

    private void ShowLinkedInBulkCounts()
    {
        if (LinkedInBulkExpander.IsExpanded && Program.LinkedIn is { } queue) _linkedInBulk?.ShowCounts(queue.CancelCounts());
    }
}
