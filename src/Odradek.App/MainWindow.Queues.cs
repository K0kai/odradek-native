using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Threading;
using Odradek.Core.Actions;
using Odradek.Core.Collector;
using Odradek.Core.Data;
using Odradek.Core.Queue;

namespace Odradek.App;

/// <summary>
/// Linha das subabas de vagas que a extensão envia (LinkedIn e Indeed): em leitura, na fila ou já processada (<see cref="Outcome"/> preenchido).
/// <see cref="Url"/> só é usada pelo Indeed, onde o endereço depende do país.
/// </summary>
public sealed record LinkedInRow(string Id, string Title, string Subtitle, ImportOutcome? Outcome, DateTime? ProcessedAt, string Url = "");

/// <summary>Página "Filas": as subabas, o selo do menu e a tela da fila de vagas do LinkedIn que a extensão alimenta (a do Indeed fica em outro arquivo).</summary>
public partial class MainWindow
{
    private const int LinkedInTabIndex = 1;

    private readonly ObservableCollection<LinkedInRow> _linkedInRows = [];
    private string _aiSummary = "";
    private long _aiActive;
    private bool _updatingLinkedIn;
    private DispatcherTimer? _linkedInTimer; // só para a contagem regressiva da espera
    private JobRecord? _focusJob; // "Ver vaga": a vaga a mostrar quando a lista de Vagas carregar

    private bool OnLinkedInTab => _page == Page.Activity && QueueTabs.SelectedIndex == LinkedInTabIndex;

    private void WireQueueTabs()
    {
        LinkedInList.ItemsSource = _linkedInRows;
        QueuePauseButton.Click += (_, _) =>
        {
            ResetConfirmations();
            _ = RunAsync(() =>
            {
                var queue = new QueueActions(_database);
                if (QueuePause.IsPaused(_database, QueuePause.Ai)) { queue.Resume(); return "Fila de IA retomada."; }
                queue.Pause();
                return "Fila de IA parada. O que estava em andamento voltou para a fila.";
            });
        };
        QueueResumeOneButton.Click += (_, _) =>
        {
            ResetConfirmations();
            if (QueueList.SelectedItem is not QueueRow row) return;
            var id = row.Item.Id;
            _ = RunAsync(() => new QueueActions(_database).ResumeOne(id)
                ? "Item retomado."
                : "Este item não pode ser retomado agora.", RenderQueueItemButtons);
        };
        QueueStopOneButton.Click += (_, _) =>
        {
            ResetConfirmations();
            if (QueueList.SelectedItem is not QueueRow row) return;
            var id = row.Item.Id;
            _ = RunAsync(() => new QueueActions(_database).StopOne(id)
                ? "Item parado. Ele fica na fila até você retomar."
                : "Este item não pode ser parado agora.", RenderQueueItemButtons);
        };
        LinkedInStopOneButton.Click += (_, _) =>
        {
            ResetConfirmations();
            if (Program.LinkedIn is not { } queue || LinkedInList.SelectedItem is not LinkedInRow row) return;
            _ = RunAsync(() => queue.StopOne(row.Id)
                ? "Vaga parada. Ela fica na fila até você retomar."
                : "Esta vaga não está mais na fila.");
        };
        LinkedInResumeOneButton.Click += (_, _) =>
        {
            ResetConfirmations();
            if (Program.LinkedIn is not { } queue || LinkedInList.SelectedItem is not LinkedInRow row) return;
            _ = RunAsync(() => queue.ResumeOne(row.Id)
                ? "Vaga retomada."
                : "Esta vaga não pode ser retomada agora.");
        };
        LinkedInPauseButton.Click += (_, _) =>
        {
            ResetConfirmations();
            if (Program.LinkedIn is not { } queue) return;
            _ = RunAsync(() =>
            {
                if (queue.Snapshot().Paused) { queue.Unpause(); return "Leitura das vagas do LinkedIn retomada."; }
                queue.Pause();
                return "Leitura parada. As vagas continuam na fila.";
            });
        };
        QueueTabs.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, QueueTabs)) return; // a seleção das listas de dentro também sobe até aqui
            ResetConfirmations();
            ShowQueueTab();
            LoadActivityTab();
        };
        WireIndeedTab();
        WireApplyTab();
        WireSavedAnswersTab();
        WireBulkCancel();
        WireBulkIgnore();
        LinkedInList.SelectionChanged += (_, _) => { if (!_updatingLinkedIn) ShowLinkedInDetail(LinkedInList.SelectedItem as LinkedInRow); };
        LinkedInResumeButton.Click += (_, _) => { ResetConfirmations(); Program.LinkedIn?.SkipWait(); };
        WireConfirm(LinkedInClearButton, LinkedInClearCancel,
            () => $"{Program.LinkedIn?.ClearPending() ?? 0} vaga(s) retirada(s) da fila.",
            () => Program.LinkedIn?.Clearable ?? 0, nothing: "Nenhuma vaga aguardando na fila.");
        LinkedInOpenButton.Click += (_, _) =>
        {
            if (LinkedInList.SelectedItem is LinkedInRow row) Format.OpenInBrowser($"https://www.linkedin.com/jobs/view/{row.Id}/");
        };
        LinkedInViewJobButton.Click += (_, _) =>
        {
            if (LinkedInList.SelectedItem is LinkedInRow { Outcome.JobId: { } id }) _ = OpenImportedJobAsync(id);
        };
    }

    /// <summary>Desenha o que a subaba escolhida mostra (a lista de IA é lida à parte, por <see cref="LoadQueueAsync"/>).</summary>
    private void ShowQueueTab()
    {
        SetPauseButton(QueuePauseButton, QueuePause.IsPaused(_database, QueuePause.Ai));
        RenderQueueItemButtons();
        RenderLinkedInQueue();
        RenderIndeedQueue();
        RenderQueueSubtitle();
    }

    /// <summary>"Parar este" no item que anda; "Retomar este" no que está parado (por ele mesmo ou pela fila).</summary>
    private void RenderQueueItemButtons()
    {
        var item = (QueueList.SelectedItem as QueueRow)?.Item;
        var waiting = item?.Status is "pending" or "retry_wait";
        var blocked = waiting && (QueuePause.IsHeld(item!.NextRunAt) || QueuePause.IsPaused(_database, QueuePause.Ai) && !QueueRuntime.IsReleased(_database, item.Id));
        QueueResumeOneButton.IsVisible = blocked;
        QueueStopOneButton.IsVisible = item?.Status == "running" || waiting && !blocked;
    }

    private void RenderQueueSubtitle()
    {
        if (_page != Page.Activity) return;
        JobsTitle.Text = "Atividade";
        var text = QueuePause.IsPaused(_database, QueuePause.Ai) && _aiSummary.Length > 0 ? "Parada por você  ·  " + _aiSummary : _aiSummary;
        if (OnLinkedInTab)
        {
            text = Program.LinkedIn?.Snapshot() is { } now
                ? $"Pendentes: {now.Pending.Count}  ·  Importadas: {now.Inserted}  ·  Já conhecidas: {now.Duplicates}  ·  Descartadas: {now.Dropped}  ·  Com falha: {now.Failed}"
                : "";
        }
        else if (OnIndeedTab)
        {
            text = Program.Indeed?.Snapshot() is { } now
                ? $"Pendentes: {now.Pending.Count}  ·  Importadas: {now.Inserted}  ·  Já conhecidas: {now.Duplicates}  ·  Descartadas: {now.Dropped}  ·  Com falha: {now.Failed}"
                : "";
        }
        if (OnLogsTab || OnUsageTab) text = "";
        JobsSubtitle.Text = text;
        JobsSubtitle.IsVisible = text.Length > 0;
    }

    /// <summary>O mesmo botão para e retoma; o texto diz o que o clique faz.</summary>
    private static void SetPauseButton(Button button, bool paused)
    {
        button.Content = paused ? "Retomar" : "Parar tudo";
        button.Tag = paused ? "\uE768" : "\uE71A";
        button.Classes.Set("primary", paused);
    }

    /// <summary>Selo do menu: o que ainda falta nas filas; cada subaba mostra o seu número.</summary>
    private void RenderQueueBadge()
    {
        long linkedIn = Program.LinkedIn?.Pending ?? 0;
        long indeed = Program.Indeed?.Pending ?? 0;
        var total = _aiActive + linkedIn + indeed;
        if (_queueNav is not null && _queueNav.Badge != total) { _queueNav.Badge = total; if (_page == Page.Overview) _ = LoadOverviewAsync(); }
        QueueIndeedTab.Header = indeed > 0 ? $"Vagas do Indeed ({indeed})" : "Vagas do Indeed";
        QueueAiTab.Header = _aiActive > 0 ? $"Processamento de IA ({_aiActive})" : "Processamento de IA";
        QueueLinkedInTab.Header = linkedIn > 0 ? $"Vagas do LinkedIn ({linkedIn})" : "Vagas do LinkedIn";
    }

    // ---------- filas › vagas do LinkedIn ----------

    private static List<LinkedInRow> LinkedInRows(LinkedInQueueSnapshot now)
    {
        var rows = new List<LinkedInRow>();
        var reading = now.CurrentBatch.ToHashSet();
        foreach (var id in now.CurrentBatch) rows.Add(new LinkedInRow(id, $"Vaga {id}", "Lendo agora", null, null));
        var position = 0;
        foreach (var id in now.Pending)
            if (!reading.Contains(id))
                rows.Add(new LinkedInRow(id, $"Vaga {id}", now.Stopped?.Contains(id) == true ? "Parada por você"
                    : now.Released?.Contains(id) == true ? "Retomada · a próxima a ser lida" : $"Na fila · posição {++position}", null, null));
        foreach (var done in now.History)
        {
            var outcome = done.Outcome;
            rows.Add(new LinkedInRow(outcome.Id, outcome.Title.Length > 0 ? outcome.Title : $"Vaga {outcome.Id}",
                $"{Format.Time(done.ProcessedAt)} · {OutcomeText(outcome)}", outcome, done.ProcessedAt));
        }
        return rows;
    }

    private static string OutcomeText(ImportOutcome outcome) => outcome.Kind switch
    {
        ImportResult.Inserted => "Importada",
        ImportResult.Duplicate => "Já conhecida",
        ImportResult.Dropped => "Descartada — " + outcome.Detail,
        _ => "Falhou — " + outcome.Detail,
    };

    /// <summary>Atualiza a lista mexendo só nas linhas que mudaram (a rolagem fica onde está) e devolve a seleção à mesma vaga.</summary>
    private static void SyncRows(ListBox list, ObservableCollection<LinkedInRow> rows, List<LinkedInRow> wanted)
    {
        var selected = list.SelectedItem as LinkedInRow;
        for (var i = 0; i < wanted.Count; i++)
        {
            if (i == rows.Count) rows.Add(wanted[i]);
            else if (rows[i] != wanted[i]) rows[i] = wanted[i];
        }
        while (rows.Count > wanted.Count) rows.RemoveAt(rows.Count - 1);
        // A mesma id pode voltar à fila depois de uma falha: primeiro procura a mesma linha, depois a vaga (que passou da fila ao histórico).
        list.SelectedItem = selected is null ? null
            : rows.FirstOrDefault(r => r.Id == selected.Id && r.ProcessedAt == selected.ProcessedAt) ?? rows.FirstOrDefault(r => r.Id == selected.Id);
    }

    private void RenderLinkedInQueue()
    {
        var queue = Program.LinkedIn;
        if (queue is null) return;
        var now = queue.Snapshot();
        _updatingLinkedIn = true;
        try { SyncRows(LinkedInList, _linkedInRows, LinkedInRows(now)); }
        finally { _updatingLinkedIn = false; }
        LinkedInEmpty.IsVisible = _linkedInRows.Count == 0;
        RenderLinkedInState(now);
        ShowLinkedInDetail(LinkedInList.SelectedItem as LinkedInRow);
        RenderQueueSubtitle();
        ShowLinkedInBulkCounts();
        UpdateLinkedInTimer();
    }

    private void RenderLinkedInState(LinkedInQueueSnapshot now)
    {
        var seconds = now.WaitingSeconds;
        var left = seconds < 60 ? $"{seconds} s" : $"{seconds / 60} min {seconds % 60:00} s";
        SetPauseButton(LinkedInPauseButton, now.Paused);
        var state = now.Paused ? "Parada por você." : now.Wait switch
        {
            LinkedInWait.RateLimit => $"Esperando {left}: o LinkedIn pediu calma.",
            LinkedInWait.Network => $"Esperando {left}: sem acesso à rede ou ao banco.",
            LinkedInWait.Pace => "Rodando.",
            _ => now.Running ? "Rodando." : now.Pending.Count > 0 ? "Parada, com vagas guardadas." : "Parada: não há vagas na fila.",
        };
        LinkedInStateText.Text = now.Pending.Count > 0 ? $"{state}{Environment.NewLine}{now.Pending.Count} vaga(s) por ler." : state;
        LinkedInResumeButton.IsVisible = now.Wait is LinkedInWait.RateLimit or LinkedInWait.Network;
    }

    private void ShowLinkedInDetail(LinkedInRow? row)
    {
        var now = Program.LinkedIn?.Snapshot();
        var waiting = row is { Outcome: null } && now is not null;
        var blocked = waiting && (now!.Stopped?.Contains(row!.Id) == true || now.Paused && !now.CurrentBatch.Contains(row!.Id) && now.Released?.Contains(row.Id) != true);
        LinkedInResumeOneButton.Content = now is { Paused: true } ? "Ler só esta" : "Retomar esta";
        LinkedInResumeOneButton.IsVisible = blocked;
        LinkedInStopOneButton.IsVisible = waiting && !blocked;
        LinkedInOpenButton.IsVisible = row is not null;
        LinkedInViewJobButton.IsVisible = row?.Outcome?.JobId is not null;
        if (row is null) { LinkedInDetailTitle.Text = "Selecione uma vaga da fila"; LinkedInDetailBody.Text = ""; return; }
        LinkedInDetailTitle.Text = row.Title;
        var body = $"Id no LinkedIn: {row.Id}{Environment.NewLine}{row.Subtitle}";
        if (row.Outcome is null) body += Environment.NewLine + "O título aparece depois que a vaga for lida.";
        if (!string.Equals(LinkedInDetailBody.Text, body, StringComparison.Ordinal)) LinkedInDetailBody.Text = body; // não desfaz um texto selecionado
    }

    private void UpdateLinkedInTimer()
    {
        var counting = OnLinkedInTab && Program.LinkedIn?.Snapshot().WaitingSeconds > 0;
        if (!counting) { _linkedInTimer?.Stop(); return; }
        if (_linkedInTimer is null)
        {
            _linkedInTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _linkedInTimer.Tick += (_, _) =>
            {
                if (!OnLinkedInTab || Program.LinkedIn?.Snapshot() is not { } now) { _linkedInTimer.Stop(); return; }
                RenderLinkedInState(now);
                if (now.WaitingSeconds == 0) _linkedInTimer.Stop();
            };
        }
        if (!_linkedInTimer.IsEnabled) _linkedInTimer.Start();
    }

    // ---------- ir para a vaga importada ----------

    private async Task OpenImportedJobAsync(long id)
    {
        try
        {
            var job = await Task.Run(() => new PanelQueries(_database).Job(id));
            if (job is null) { Notify("Essa vaga não está mais no banco.", true); return; }
            _focusJob = job;
            SelectStatus(job.Status);
            _ = ReloadJobsAsync();
        }
        catch (Exception ex) { Notify($"Não foi possível abrir a vaga: {ex.Message}", true); }
    }

    /// <summary>Chamado quando a lista de Vagas carrega: seleciona a vaga pedida ou, se ela estiver em outra página, mostra só o detalhe.</summary>
    private void FocusRequestedJob()
    {
        if (_focusJob is not { } wanted || wanted.Status != _status) return;
        _focusJob = null;
        var row = _jobs.FirstOrDefault(j => j.Id == wanted.Id);
        JobsList.SelectedItem = row;
        if (row is null) ShowDetail(wanted);
        else JobsList.ScrollIntoView(row);
    }
}
