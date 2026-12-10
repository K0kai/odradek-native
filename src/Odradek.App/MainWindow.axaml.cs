using Avalonia.Controls;
using Avalonia.Media;
using Odradek.Core.Ai;
using System.Collections.ObjectModel;
using Avalonia.Threading;
using Odradek.Core;
using Odradek.Core.Data;
using Odradek.LocalApi;

namespace Odradek.App;

/// <summary>Linha da lista da fila (título e subtítulo já formatados); o item completo vem junto para o detalhe.</summary>
public sealed record QueueRow(string Title, string Subtitle, QueueItem Item);

public partial class MainWindow : Window
{
    // Seis telas, na ordem do fluxo: ver o que precisa de mim, revisar vagas, acompanhar candidaturas, perguntar, conferir o que o app faz, configurar.
    private enum Page { Overview, Jobs, Apply, Assistant, Activity, Settings }

    /// <summary>Ícones do menu (Segoe Fluent Icons; no Windows 10 cai para Segoe MDL2 Assets).</summary>
    private static readonly Dictionary<Page, string> NavGlyphs = new()
    {
        [Page.Overview] = "\uE80F", [Page.Jobs] = "\uE8FD", [Page.Apply] = "\uE724", [Page.Assistant] = "\uE8BD", [Page.Activity] = "\uE895", [Page.Settings] = "\uE713",
    };

    private static readonly (Page Page, string Label)[] Pages =
    [
        (Page.Overview, "Início"), (Page.Jobs, "Vagas"), (Page.Apply, "Candidaturas"), (Page.Assistant, "Assistente"),
        (Page.Activity, "Atividade"), (Page.Settings, "Configurações"),
    ];

    private Page _page = Page.Jobs;
    private bool _firstOpen = true;
    private readonly ObservableCollection<JobRecord> _jobs = [];
    private readonly ObservableCollection<QueueRow> _queueRows = [];
    private readonly Database _database = Program.Database; // leitura e ações: o esquema do banco já tem de estar atual (o app Python migra; este não)
    private int _reloadPending;
    private string _status = "worth";
    private string _sort = "";
    private int _pageNumber = 1, _pages = 1;
    private int _minMatch;
    private string _query = "";
    private long _jobsTotal;
    private bool _jobsLoaded;
    private DateTime _jobsUpdatedAt = DateTime.Now;
    private string _loadedKey = ""; // chave da consulta da última leitura: igual → só reconcilia a lista; diferente → troca inteira
    private NavItem? _jobsNav, _queueNav, _applyNav;
    // Uma única lista de visões das vagas, mostrada como pílulas acima da lista. As cinco primeiras aparecem sempre; as outras só quando têm vagas ou estão escolhidas.
    // Os status vêm de Defaults.Statuses; as "triage:*" têm consulta própria (descartadas pela IA e aguardando triagem).
    private static readonly (string Key, string Label)[] Views =
    [
        ("worth", "Para revisar"), ("saved", "Salvas"), ("applied", "Candidatadas"), ("ignored", "Ignoradas"), ("triage:discarded", "Descartadas pela IA"),
        ("triage:pending", "Aguardando triagem"), ("blocked", "Envio indisponível"), ("new", "Novas"), ("review", "Em triagem"), ("prepared", "Carta preparada"),
        (PanelQueries.AllStatuses, "Todas"),
    ];
    private static readonly HashSet<string> AlwaysShownViews = ["worth", "saved", "applied", "ignored", "triage:discarded", PanelQueries.AllStatuses];
    private Dictionary<string, long> _viewCounts = [];
    private string _viewChipsSignature = "";
    private bool _swappingViews;
    private string _dateFrom = "", _dateTo = ""; // lidos das caixas na thread da tela; a consulta roda em outra
    private static readonly int[] MinOptions = [0, 50, 60, 70, 80, 90];
    private readonly ObservableCollection<LogEntry> _logs = [];
    private static readonly (string Label, string Token)[] SortOptions =
        [("Mais recentes", ""), ("Maior nota", "match_desc"), ("Menor nota", "match_asc"), ("Postagem recente", "posted_desc")];
    private SettingsEditor? _settingsEditor;

    // ---------- navegação ----------

    /// <summary>Única porta de entrada das telas: mostra o painel da página, esconde os outros e dispara a leitura dela.</summary>
    private void Navigate(Page page)
    {
        _page = page;
        var onJobs = page == Page.Jobs;
        JobsPane.IsVisible = onJobs; JobsControls.IsVisible = onJobs; FilterHost.IsVisible = onJobs;
        OverviewPane.IsVisible = page == Page.Overview;
        QueueTabs.IsVisible = page == Page.Activity;
        ApplyPane.IsVisible = page == Page.Apply;
        ResetConfirmations(); // uma confirmação armada não sobrevive à troca de tela
        UpdateLinkedInTimer();
        UpdateIndeedTimer();
        AssistantPane.IsVisible = page == Page.Assistant;
        SettingsTabs.IsVisible = page == Page.Settings;
        JobsTitle.Text = Pages.First(p => p.Page == page).Label;
        JobsSubtitle.IsVisible = false;
        JobsSubtitle.ClearValue(TextBlock.ForegroundProperty);
        if (onJobs) RebuildViewChips();
        FadeIn(page switch
        {
            Page.Overview => OverviewPane, Page.Jobs => JobsPane, Page.Apply => ApplyPane, Page.Activity => QueueTabs, Page.Assistant => AssistantPane, _ => SettingsTabs,
        });
        switch (page)
        {
            case Page.Overview: _ = LoadOverviewAsync(); break;
            case Page.Jobs: UpdateJobControls(); RenderJobsHeader(); _ = ReloadJobsAsync(); break;
            case Page.Apply: _ = RenderApplyRunsAsync(); break;
            case Page.Activity: ShowQueueTab(); LoadActivityTab(); break;
            case Page.Settings: _ = LoadSettingsAsync(); LoadSettingsExtraTab(); break;
        }
    }

    // Abas de "Atividade" (a ordem é a do XAML) e as abas fixas de "Configurações" que não vêm de SettingsLayout.
    private const int LogsTabIndex = 3, UsageTabIndex = 4;
    private bool OnLogsTab => _page == Page.Activity && QueueTabs.SelectedIndex == LogsTabIndex;
    private bool OnUsageTab => _page == Page.Activity && QueueTabs.SelectedIndex == UsageTabIndex;
    private bool OnResumesTab => _page == Page.Settings && ReferenceEquals(SettingsTabs.SelectedItem, SettingsResumesTab);

    /// <summary>Lê o que a aba aberta de Atividade mostra.</summary>
    private void LoadActivityTab()
    {
        if (OnLogsTab) _ = LoadLogsAsync();
        else if (OnUsageTab) _ = LoadUsageAsync();
        else if (!OnLinkedInTab && !OnIndeedTab) _ = LoadQueueAsync();
    }

    /// <summary>Currículos e Respostas salvas moraram em telas próprias; agora são abas de Configurações e só leem quando abertas.</summary>
    private void LoadSettingsExtraTab()
    {
        if (OnResumesTab) _ = LoadResumesAsync();
        else if (OnSavedTab) _ = LoadSavedAnswersAsync();
    }

    // ---------- vagas ----------

    /// <summary>Botões que dependem da aba de vagas escolhida: ignorar em lote só em "Para revisar", conferir só em "Descartadas pela IA".</summary>
    private void UpdateJobControls()
    {
        BulkToggleButton.IsVisible = _status == "worth";
        if (_status != "worth") BulkExpander.IsVisible = false;
        ReviewedButton.IsVisible = _status == "triage:discarded";
        PurgeIgnoredButton.IsVisible = _status == "ignored";
        ResetConfirmations(); // uma confirmação armada não sobrevive à troca de aba
        UpdateFilterChrome();
    }

    /// <summary>Lê a lista de vagas fora da tela e troca a lista. Várias mudanças seguidas viram uma leitura só.</summary>
    private async Task ReloadJobsAsync()
    {
        if (Interlocked.Exchange(ref _reloadPending, 1) == 1) return;
        await Task.Delay(150);
        Interlocked.Exchange(ref _reloadPending, 0);
        try
        {
            var queries = new PanelQueries(_database);
            var key = $"{_status}|{_pageNumber}|{_minMatch}|{_sort}|{_dateFrom}|{_dateTo}|{_query}";
            var page = await Task.Run(() =>
            {
                if (!_status.StartsWith("triage:", StringComparison.Ordinal))
                {
                    var j = queries.Jobs(_pageNumber, 50, _status, _minMatch, _sort, _dateFrom, _dateTo, _query);
                    return (Items: j.Items, Total: j.Total, Page: j.Page, Pages: j.Pages);
                }
                var t = queries.Triage(_status["triage:".Length..], _pageNumber, 50, _minMatch, _sort, _dateFrom, _dateTo, _query);
                return (Items: t.Items, Total: t.Total, Page: t.Page, Pages: t.Pages);
            });
            var counts = await Task.Run(() => queries.Dashboard().Counts);
            var byStatus = counts.ToDictionary(c => c.Key, c => (long)c.Value);
            Dispatcher.UIThread.Post(() =>
            {
                _viewCounts = byStatus;
                RebuildViewChips();
                if (_jobsNav is not null) _jobsNav.Badge = counts.TryGetValue("worth", out var worth) ? worth : 0;
                JobsEmpty.Text = "Nenhuma vaga nesta lista."; JobsEmpty.IsVisible = page.Items.Count == 0;
                _pageNumber = page.Page; _pages = page.Pages;
                PageText.Text = $"{_pageNumber} / {_pages}";
                PrevButton.IsEnabled = _pageNumber > 1; NextButton.IsEnabled = _pageNumber < _pages;
                var selectedId = (JobsList.SelectedItem as JobRecord)?.Id;
                var sameQuery = key == _loadedKey && _jobsLoaded;
                _loadedKey = key;
                if (!sameQuery)
                {
                    // Outra consulta (aba, filtro, página): troca a lista inteira.
                    _jobs.Clear();
                    foreach (var job in page.Items) _jobs.Add(job);
                    _jobsUpdatedAt = DateTime.Now;
                }
                else if (ReconcileJobs(page.Items) is { } added)
                {
                    // Mesma consulta: só as linhas que mudaram. Quem chegou agora entra com o destaque.
                    _jobsUpdatedAt = DateTime.Now;
                    if (added.Count > 0) Dispatcher.UIThread.Post(() => FlashJobs(added), DispatcherPriority.Background);
                }
                JobsList.SelectedItem = selectedId is null ? null : _jobs.FirstOrDefault(j => j.Id == selectedId); // a seleção sobrevive às ações
                FocusRequestedJob();
                if (JobsList.SelectedItem is null && _detailJob is null && _jobs.Count > 0) JobsList.SelectedIndex = 0; // o detalhe nunca fica vazio com vagas na lista
                _jobsLoaded = true;
                _jobsTotal = page.Total;
                RenderJobsHeader();
                Program.Log($"Lista carregada: {page.Items.Count} de {page.Total} vagas.");
            });
        }
        catch (Exception ex) { Dispatcher.UIThread.Post(() => { if (_page == Page.Jobs) JobsTitle.Text = "Não foi possível ler o banco"; }); Program.Log("Lista de vagas: " + ex.Message); }
    }

    /// <summary>
    /// Refaz as pílulas das visões quando mudou o que elas mostram (rótulo, contagem ou a visão escolhida); sem mudança, não mexe, para não piscar nem perder o foco.
    /// Trocar as pílulas não é uma escolha do usuário: <see cref="_swappingViews"/> impede que isso recarregue a lista.
    /// </summary>
    private void RebuildViewChips()
    {
        var shown = Views.Where(v => AlwaysShownViews.Contains(v.Key) || v.Key == _status
            || !v.Key.StartsWith("triage:", StringComparison.Ordinal) && _viewCounts.TryGetValue(v.Key, out var n) && n > 0).ToList();
        string Text((string Key, string Label) v) => !v.Key.StartsWith("triage:", StringComparison.Ordinal) && v.Key != PanelQueries.AllStatuses && _viewCounts.TryGetValue(v.Key, out var n)
            ? $"{v.Label} ({n})" : v.Label;
        var signature = _status + "|" + string.Join("|", shown.Select(Text));
        if (signature == _viewChipsSignature) return;
        _viewChipsSignature = signature;
        _swappingViews = true;
        try
        {
            var items = shown.Select(v => new ListBoxItem { Content = Text(v), Tag = v.Key }).ToList();
            JobViewChips.ItemsSource = items;
            JobViewChips.SelectedItem = items.FirstOrDefault(i => (string?)i.Tag == _status);
        }
        finally { _swappingViews = false; }
    }

    /// <summary>Abre Vagas já na visão pedida (um status ou uma das "triage:").</summary>
    private void SelectStatus(string key)
    {
        if (_status != key) _pageNumber = 1;
        _status = key;
        if (_page != Page.Jobs) { NavList.SelectedIndex = Array.FindIndex(Pages, p => p.Page == Page.Jobs); return; } // a navegação monta a lista
        RebuildViewChips();
        UpdateJobControls();
        RenderJobsHeader();
        _ = ReloadJobsAsync();
    }

    /// <summary>Título "Vagas" e "N vagas · atualizado há X min" (verde enquanto é recente). A visão escolhida fica nas pílulas.</summary>
    private void RenderJobsHeader()
    {
        JobsList.Classes.Set("discarded", _status == "triage:discarded");
        if (_page != Page.Jobs) return;
        JobsTitle.Text = "Vagas";
        if (!_jobsLoaded) { JobsSubtitle.IsVisible = false; return; }
        var age = DateTime.Now - _jobsUpdatedAt;
        var recent = age.TotalSeconds < 45;
        var ago = recent ? "atualizado agora" : age.TotalMinutes < 60 ? $"atualizado há {Math.Max(1, (int)Math.Round(age.TotalMinutes))} min" : $"atualizado há {(int)age.TotalHours} h";
        JobsSubtitle.Text = $"{(_jobsTotal == 1 ? "1 vaga" : $"{_jobsTotal} vagas")} · {ago}";
        JobsSubtitle.Foreground = Palette.Brush(recent ? "Success" : "Muted");
        JobsSubtitle.IsVisible = true;
    }

    /// <summary>Dois registros da mesma vaga que a tela mostraria igual (a comparação por valor do record não serve: as listas internas são instâncias novas).</summary>
    private static bool SameJob(JobRecord a, JobRecord b) =>
        a.Id == b.Id && a.Title == b.Title && a.Company == b.Company && a.Location == b.Location && a.Status == b.Status && a.MatchScore == b.MatchScore
        && a.Notes == b.Notes && a.CoverLetter == b.CoverLetter && a.Description == b.Description
        && (a.Assessment?.Requirements.Select(r => r.Kind + r.Status).SequenceEqual(b.Assessment?.Requirements.Select(r => r.Kind + r.Status) ?? []) ?? b.Assessment is null);

    /// <summary>Acerta <see cref="_jobs"/> com a lista lida mexendo só no que mudou. Devolve null se nada mudou, senão os ids que acabaram de chegar.</summary>
    private IReadOnlyList<long>? ReconcileJobs(IReadOnlyList<JobRecord> items)
    {
        var changed = false;
        var wanted = items.Select(j => j.Id).ToHashSet();
        for (var i = _jobs.Count - 1; i >= 0; i--)
            if (!wanted.Contains(_jobs[i].Id)) { _jobs.RemoveAt(i); changed = true; }
        var added = new List<long>();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (i < _jobs.Count && _jobs[i].Id == item.Id)
            {
                if (!SameJob(_jobs[i], item)) { _jobs[i] = item; changed = true; }
                continue;
            }
            var elsewhere = -1;
            for (var k = i + 1; k < _jobs.Count; k++) if (_jobs[k].Id == item.Id) { elsewhere = k; break; }
            if (elsewhere >= 0) _jobs.RemoveAt(elsewhere); else added.Add(item.Id);
            _jobs.Insert(i, item);
            changed = true;
        }
        while (_jobs.Count > items.Count) { _jobs.RemoveAt(_jobs.Count - 1); changed = true; }
        return changed ? added : null;
    }

    /// <summary>Realça por um instante as linhas que acabaram de chegar (o fundo esmaece quando a classe sai).</summary>
    private void FlashJobs(IReadOnlyList<long> ids)
    {
        foreach (var id in ids)
        {
            var index = _jobs.ToList().FindIndex(j => j.Id == id);
            if (index < 0 || JobsList.ContainerFromIndex(index) is not ListBoxItem row) continue;
            row.Classes.Add("fresh");
            DispatcherTimer.RunOnce(() => row.Classes.Remove("fresh"), TimeSpan.FromMilliseconds(900));
        }
    }

    // ---------- filas › processamento de IA ----------

    private int _queueBadgeBusy;

    private void SetQueueBadge(long aiActive) { _aiActive = aiActive; RenderQueueBadge(); }

    /// <summary>Atualiza só o número do menu quando a fila muda com outra tela aberta (uma consulta de contagem, sem carregar a lista). Mudanças em rajada se juntam.</summary>
    private async Task RefreshQueueBadgeAsync()
    {
        // 0 = parado, 1 = consultando, 2 = consultando e chegou outra mudança no meio. Quem encontra 1 ou 2 só marca 2 e sai; quem consulta repete até sair com 1 → 0.
        if (Interlocked.Exchange(ref _queueBadgeBusy, 1) != 0) { Volatile.Write(ref _queueBadgeBusy, 2); return; }
        try
        {
            while (true)
            {
                var active = await Task.Run(() => { _ = Program.LinkedIn; return new PanelQueries(_database).QueueActiveCount(); }); // a 1ª vez lê o arquivo da fila do LinkedIn
                Dispatcher.UIThread.Post(() => SetQueueBadge(active));
                if (Interlocked.CompareExchange(ref _queueBadgeBusy, 0, 1) == 1) return; // nada novo chegou: terminou, e o estado já voltou a 0
                Volatile.Write(ref _queueBadgeBusy, 1); // chegou outra mudança: consulta de novo
            }
        }
        catch (Exception ex)
        {
            Program.Log("Selo da fila: " + ex.Message);
            Volatile.Write(ref _queueBadgeBusy, 0);
        }
    }

    private async Task LoadQueueAsync()
    {
        try
        {
            var page = await Task.Run(() => new PanelQueries(_database).Queue());
            var summary = string.Join("  ·  ", new[] { "pending", "running", "retry_wait", "succeeded", "failed" }
                .Select(k => $"{Format.QueueStatus(k)}: {(page.Counts.TryGetValue(k, out var n) ? n : 0)}"));
            Dispatcher.UIThread.Post(() =>
            {
                var selected = (QueueList.SelectedItem as QueueRow)?.Item.Id;
                SetQueueBadge(new[] { "pending", "running", "retry_wait" }.Sum(k => page.Counts.TryGetValue(k, out var active) ? active : 0));
                _aiSummary = summary;
                RenderQueueSubtitle();
                _ = RenderAiBulkCountsAsync();
                QueueEmpty.Text = "Nenhum item na fila."; QueueEmpty.IsVisible = page.Items.Count == 0;
                _queueRows.Clear();
                foreach (var item in page.Items)
                    _queueRows.Add(new QueueRow(SubjectTitle(item) is { Length: > 0 } subject ? subject : Format.Kind(item.Kind), QueueSubtitle(item), item));
                QueueList.SelectedItem = selected is null ? null : _queueRows.FirstOrDefault(r => r.Item.Id == selected);
                if (QueueList.SelectedItem is null) _ = ShowQueueDetailAsync(null);
                if (page.Items.Count == 0) QueueDetailTitle.Text = ""; // a lista já diz que está vazia
            });
        }
        catch (Exception ex) { Program.Log("Fila: " + ex.Message); }
    }

    private static string Sub(QueueItem item, string key) => item.Subject is { } s && s.TryGetValue(key, out var v) ? v?.ToString() ?? "" : "";

    private static string SubjectTitle(QueueItem item)
    {
        switch (Sub(item, "type"))
        {
            case "resume": return "Currículo " + (Sub(item, "language") is { Length: > 0 } l ? l.ToUpperInvariant() : "—");
            case "support_doc": return $"Documento de apoio #{Sub(item, "doc_id")}";
            case "worth": return "Verificação diária" + (Sub(item, "scheduled_date") is { Length: > 0 } d ? $" de {d}" : "");
            case "job": return item.Subject!["missing"] is true ? $"Vaga #{Sub(item, "job_id")} (removida)" : (Sub(item, "title") is { Length: > 0 } t ? t : "Sem título");
            default: return "";
        }
    }

    /// <summary>Estado, tipo do trabalho e o que aconteceu por último. O número do item e as tentativas só aparecem quando importam (e inteiros no detalhe).</summary>
    private static string QueueSubtitle(QueueItem item)
    {
        var parts = new List<string> { QueueStatusText(item) };
        if (item.Attempts > 1) parts.Add($"tentativa {item.Attempts} de {item.MaxAttempts}");
        if (item.LastStep.Length > 0)
        {
            // "13:55:10 concluído: IA descartou vaga…" → só o resultado: o estado já está no começo da linha e a hora, no detalhe.
            var step = System.Text.RegularExpressions.Regex.Replace(item.LastStep, @"^\d{2}:\d{2}:\d{2} concluído: ", "");
            parts.Add(item.Status is "retry_wait" or "failed" ? Format.QueueFailureHint(item.LastStep) : Format.ProgressTimes(step));
        }
        parts.Add(Format.Kind(item.Kind)); // por último: é o que o corte do fim da linha leva primeiro
        return string.Join(" · ", parts.Where(p => p.Length > 0));
    }

    private static string QueueStatusText(QueueItem item) =>
        item.Status == "pending" && QueuePause.IsHeld(item.NextRunAt) ? "Parado por você" : Format.QueueStatus(item.Status);

    /// <summary>Detalhe de um item: assunto, decisão da IA, andamento e (carregados à parte) histórico completo e checklist.</summary>
    private async Task ShowQueueDetailAsync(QueueRow? row)
    {
        QueueOpenButton.IsVisible = false; QueueCancelButton.IsVisible = false; QueueRetryButton.IsVisible = false; QueueDecideRow.IsVisible = false;
        RenderQueueItemButtons();
        if (row is null) { QueueDetailTitle.Text = "Selecione um item da fila"; QueueDetailContent.Children.Clear(); return; }
        var item = row.Item;
        QueueDetailTitle.Text = $"#{item.Id} · {Format.Kind(item.Kind)}";
        QueueOpenButton.IsVisible = Sub(item, "url").Length > 0;
        QueueCancelButton.IsVisible = item.Status is "pending" or "running" or "retry_wait";
        QueueRetryButton.IsVisible = item.Kind != "linkedin_apply" && item.Status is "running" or "retry_wait" or "failed" or "cancelled";
        // Triagem que ainda não começou (inclusive a guardada esperando o Gemini confirmar um descarte): você pode decidir no lugar da IA.
        QueueDecideRow.IsVisible = item.Kind == "job_apply" && item.Status is "pending" or "retry_wait" && Sub(item, "type") == "job" && item.Subject!["missing"] is not true;
        var place = Sub(item, "type") == "job" && item.Subject!["missing"] is not true
            ? string.Join(" · ", new[] { Sub(item, "company"), Sub(item, "location") }.Where(s => s.Length > 0)) : "";
        var facts = new List<(string, string)> { ("Criado", Format.Date(item.CreatedAt, true)) };
        if (item.NextRunAt.Length > 0 && !QueuePause.IsHeld(item.NextRunAt) && item.Status is "pending" or "retry_wait")
            facts.Add(("Próxima execução", Format.Date(item.NextRunAt, true)));
        void Render(string progress, bool partial, Odradek.Core.Data.Assessment? audit, bool auditPending)
        {
            QueueDetailContent.Children.Clear();
            foreach (var block in QueueDetailView.Build(item, SubjectTitle(item), place, QueueStatusText(item), facts, Format.ProgressTimes(progress), partial, audit, auditPending))
                QueueDetailContent.Children.Add(block);
        }
        Render(item.Progress, item.ProgressMore, null, item.Decision is not null);
        try
        {
            var (progress, audit) = await Task.Run(() =>
            {
                var q = new PanelQueries(_database);
                return (item.ProgressMore ? q.QueueProgress(item.Id) : null, item.Decision is null ? null : q.QueueAssessment(item.Id));
            });
            if ((QueueList.SelectedItem as QueueRow)?.Item.Id != item.Id) return; // o usuário já escolheu outro item
            Render(progress ?? item.Progress, false, audit, false);
        }
        catch (Exception ex) { Program.Log("Detalhe da fila: " + ex.Message); }
    }

    // ---------- logs, uso ----------

    private async Task LoadLogsAsync()
    {
        var entries = await Task.Run(() => new EventLogStore(_database).List(200));
        _logs.Clear(); foreach (var entry in entries) _logs.Add(entry);
        LogsEmpty.Text = "Nenhum registro ainda."; LogsEmpty.IsVisible = _logs.Count == 0;
    }

    private async Task LoadUsageAsync()
    {
        await RenderUsageAsync(); // o que já está salvo, na hora
        if (_usageLoading) return;
        _usageLoading = true;
        try { await RefreshQuotasAsync(); await RenderUsageAsync(); }
        finally { _usageLoading = false; }
    }

    private async Task RenderUsageAsync()
    {
        var usage = await Task.Run(() => UsageReader.Read(_database));
        var nl = Environment.NewLine;
        if (usage.Apify is { Error.Length: 0 } a)
        {
            ShowQuota(ApifyFigure, ApifyValue, ApifyCaption, ApifyBar, $"US$ {a.UsedUsd:0.00}", $"de US$ {a.Limit:0.00}", a.Percent);
            ApifyText.Text = $"{a.Percent:0}% do limite · {(a.CycleLabel.Length > 0 ? a.CycleLabel : "ciclo não informado")}{nl}Última consulta: {Format.Date(a.FetchedAt, true)}";
        }
        else
        {
            ShowQuota(ApifyFigure, ApifyValue, ApifyCaption, ApifyBar, "", "", 0);
            ApifyText.Text = usage.Apify?.Error ?? "Ainda sem consulta (atualiza durante a coleta).";
        }
        if (string.IsNullOrEmpty(TokenHarborText.Text)) TokenHarborText.Text = "Consultando…";
        var storage = usage.Storage;
        StorageValue.Text = storage is null ? "" : Format.Bytes(storage.TotalBytes);
        StorageCaption.Text = storage is { FreeBytes: > 0 } ? $"{Format.Bytes(storage.FreeBytes)} para compactar" : "";
        StorageText.Text = storage is null ? "jobs.db ainda não existe."
            : $"{Format.Number(storage.Jobs)} vaga(s), {Format.Number(storage.JobsWithDescription)} com descrição, {Format.Number(storage.CoverLetters)} carta(s).";
        var folder = Path.GetDirectoryName(_database.Path) ?? "";
        StoragePath.Text = $"Pasta: {folder}";
        ToolTip.SetTip(StoragePath, folder);
        BackupText.Text = usage.Backup is { } b
            ? (b.Ok ? $"Backup feito em {Format.Date(b.At, true)}: {b.Rows} linha(s) em {b.Seconds:0.##}s." : $"Com falha em {Format.Date(b.At, true)}: {b.Error}")
            : "Nenhum backup ainda.";
        var ai = usage.Ai;
        AiTitle.Text = $"Inteligência artificial — {(ai.Provider == "gemini" ? "Gemini" : ai.Provider == "openai" ? "OpenAI" : ai.Provider)} {ai.Model}";
        (AiDayLabel.Text, AiMonthLabel.Text) = (ai.DayLabel, ai.MonthLabel);
        ShowBucket(ai.Day, AiDayCalls, AiDayQuota, AiDayIn, AiDayOut);
        ShowBucket(ai.Month, AiMonthCalls, AiMonthQuota, AiMonthIn, AiMonthOut);
        ShowProviderUsage(usage.Chain);
    }

    /// <summary>Uma linha por provedor de reserva: chamadas de hoje sobre o limite do dia, erros de cota e tokens.</summary>
    private void ShowProviderUsage(IReadOnlyList<ProviderUsage> chain)
    {
        ProviderUsagePanel.IsVisible = chain.Count > 0;
        ProviderUsageList.Children.Clear();
        foreach (var provider in chain)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("1.1*,*,*,*,*") };
            var name = new StackPanel { Spacing = 0 };
            name.Children.Add(new TextBlock { Text = provider.Name, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            name.Children.Add(new TextBlock { Text = AiProviders.Describe(provider.Limits, provider.Local), Classes = { "muted" }, FontSize = 11, TextWrapping = TextWrapping.Wrap });
            grid.Children.Add(name);
            var limit = provider.Limits.Rpd > 0 ? $" de {Format.Number(provider.Limits.Rpd)}" : "";
            var cells = new[] { Format.Number(provider.Day.CallsOk) + limit, Format.Number(provider.Day.CallsQuotaError), Format.Number(provider.Day.TokensIn), Format.Number(provider.Day.TokensOut) };
            for (var i = 0; i < cells.Length; i++)
            {
                var cell = new TextBlock { Text = cells[i], Classes = { "figure" }, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
                Grid.SetColumn(cell, i + 1);
                grid.Children.Add(cell);
            }
            ProviderUsageList.Children.Add(grid);
        }
    }

    private static void ShowBucket(UsageBucket bucket, TextBlock calls, TextBlock quotaErrors, TextBlock tokensIn, TextBlock tokensOut)
    {
        calls.Text = Format.Number(bucket.CallsOk);
        quotaErrors.Text = Format.Number(bucket.CallsQuotaError);
        tokensIn.Text = Format.Number(bucket.TokensIn);
        tokensOut.Text = Format.Number(bucket.TokensOut);
    }

    /// <summary>Número em destaque e barra de uma cota; sem <paramref name="value"/> (sem chave, erro ou sem consulta) sobra só o texto do cartão.</summary>
    private static void ShowQuota(Control figure, TextBlock valueText, TextBlock captionText, ProgressBar bar, string value, string caption, double percent)
    {
        figure.IsVisible = bar.IsVisible = value.Length > 0;
        valueText.Text = value;
        captionText.Text = caption;
        bar.Value = percent;
        bar.Foreground = Palette.Brush(Palette.QuotaBrushKey(percent));
    }

    // ---------- configurações ----------

    private async Task LoadSettingsAsync()
    {
        if (_settingsEditor is null || _settingsEditor.Dirty) return; // rascunho não salvo: não reconstrói as abas por cima
        var stored = await Task.Run(() => new SettingsStore(_database).All());
        var values = Defaults.Settings.ToDictionary(s => s.Key, s => s.Value);
        foreach (var (key, value) in stored) values[key] = value; // o que está salvo vale mais que o padrão
        _settingsEditor.Build(SettingsTabs, values);
    }

    /// <summary>Abre Configurações já no cartão da extensão (<c>--extensao</c>, a opção que o instalador oferece).</summary>
    internal async Task OpenExtensionSettingsAsync()
    {
        NavList.SelectedIndex = Array.FindIndex(Pages, p => p.Page == Page.Settings);
        await Task.Delay(600); // a troca de tela dispara a montagem das abas
        await LoadSettingsAsync();
        SettingsTabs.SelectedIndex = Array.FindIndex(SettingsLayout.Tabs, t => t.Sections.Any(s => s.Fields.Any(f => f.Key == "__extension_token_hash__")));
        await Task.Delay(400);
        _settingsEditor?.ExtensionCard?.BringIntoView();
    }

    // ---------- janela ----------

    public MainWindow()
    {
        InitializeComponent();
        VersionText.Text = "Versão " + (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "desconhecida");
        // As abas de Configurações que não vêm de SettingsLayout (Currículos, Respostas salvas, Aparência) nascem no XAML; o editor as põe depois das suas.
        var extraTabs = SettingsTabs.Items.OfType<TabItem>().ToList();
        SettingsTabs.Items.Clear();
        _settingsEditor = new SettingsEditor(_database, Notify) { ExtraTabs = extraTabs };
        SettingsTabs.SelectionChanged += (_, e) => { if (ReferenceEquals(e.Source, SettingsTabs)) LoadSettingsExtraTab(); };
        GuidesButton.Click += (_, _) => GuidesWindow.Show(this, null);
        JobsList.ItemsSource = _jobs;
        // Linhas são contêineres reaproveitados: nenhum deles pode voltar à lista com a opacidade da saída esmaecida (vaga invisível, mas selecionável).
        JobsList.ContainerClearing += (_, e) => e.Container.ClearValue(Avalonia.Visual.OpacityProperty);
        JobsList.ContainerPrepared += (_, e) => e.Container.ClearValue(Avalonia.Visual.OpacityProperty);
        RebuildViewChips(); // abre em "Vagas › Para revisar"
        JobViewChips.SelectionChanged += (_, e) =>
        {
            e.Handled = true; // a seleção das listas de dentro sobe até aqui
            if (_swappingViews || JobViewChips.SelectedItem is not ListBoxItem { Tag: string key } || key == _status) return;
            _status = key;
            _pageNumber = 1;
            UpdateJobControls();
            RenderJobsHeader();
            _ = ReloadJobsAsync();
        };
        BulkToggleButton.Click += (_, _) => BulkExpander.IsVisible = !BulkExpander.IsVisible;
        JobsList.SelectionChanged += (_, _) => ShowDetail(JobsList.SelectedItem as JobRecord);
        SortBox.ItemsSource = SortOptions.Select(o => o.Label).ToList();
        SortBox.SelectedIndex = 0;
        SortBox.SelectionChanged += (_, _) =>
        {
            if (SortBox.SelectedIndex < 0) return;
            _sort = SortOptions[SortBox.SelectedIndex].Token;
            _pageNumber = 1;
            _ = ReloadJobsAsync();
        };
        PrevButton.Click += (_, _) => { if (_pageNumber > 1) { _pageNumber--; _ = ReloadJobsAsync(); } };
        NextButton.Click += (_, _) => { if (_pageNumber < _pages) { _pageNumber++; _ = ReloadJobsAsync(); } };
        MinBox.ItemsSource = MinOptions.Select(n => n == 0 ? "Qualquer nota" : $"Nota ≥ {n}").ToList();
        MinBox.SelectedIndex = 0;
        MinBox.SelectionChanged += (_, _) => { if (MinBox.SelectedIndex < 0) return; _minMatch = MinOptions[MinBox.SelectedIndex]; _pageNumber = 1; _ = ReloadJobsAsync(); };
        WireFilterFields();
        LogsList.ItemsSource = _logs;
        _logs.CollectionChanged += (_, _) => LogsEmpty.IsVisible = _logs.Count == 0;
        LogsEmpty.IsVisible = false; // vira "Nenhum registro ainda." depois da primeira leitura
        WirePolish();
        QueueList.ItemsSource = _queueRows;
        QueueList.SelectionChanged += (_, _) => _ = ShowQueueDetailAsync(QueueList.SelectedItem as QueueRow);
        WireActions();
        WireQueueTabs();
        WireEngines();

        var navItems = Pages.Select((p, i) => new NavItem(NavGlyphs[p.Page], p.Label, $"{p.Label} (Ctrl+{(i + 1) % 10})")).ToList();
        _jobsNav = navItems[Array.FindIndex(Pages, p => p.Page == Page.Jobs)];
        _queueNav = navItems[Array.FindIndex(Pages, p => p.Page == Page.Activity)];
        _applyNav = navItems[Array.FindIndex(Pages, p => p.Page == Page.Apply)];
        NavList.ItemsSource = navItems;
        NavList.SelectedIndex = Array.FindIndex(Pages, p => p.Page == Page.Jobs);
        NavList.SelectionChanged += (_, _) => { if (NavList.SelectedIndex >= 0) Navigate(Pages[NavList.SelectedIndex].Page); };
        // "atualizado há X min" envelhece sozinho
        var ageTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        ageTimer.Tick += (_, _) => RenderJobsHeader();
        ageTimer.Start();

        // Cada tela se atualiza sozinha quando o que ela mostra muda (e só então).
        ChangeBus.Shared.Published += change => Dispatcher.UIThread.Post(() =>
        {
            switch (change)
            {
                case QueueChanged: if (_page == Page.Activity) _ = LoadQueueAsync(); else _ = RefreshQueueBadgeAsync(); break;
                case LinkedInQueueChanged: RenderQueueBadge(); if (_page == Page.Activity) RenderLinkedInQueue(); break;
                case IndeedQueueChanged: RenderQueueBadge(); if (_page == Page.Activity) RenderIndeedQueue(); break;
                case ApplyRunsChanged: _ = RenderApplyRunsAsync(); break;
                case SettingsChanged when _page == Page.Activity: ShowQueueTab(); break; // "Parar tudo" / "Retomar"
                case LogAppended appended: _logs.Insert(0, appended.Entry); if (_logs.Count > 500) _logs.RemoveAt(_logs.Count - 1); break;
                case LogsCleared: _logs.Clear(); break;
                case JobsChanged: if (_page == Page.Apply) _ = RenderApplyRunsAsync(); _ = ReloadJobsAsync(); if (_page == Page.Overview) _ = LoadOverviewAsync(); break;
                case SettingsChanged when OnUsageTab: _ = LoadUsageAsync(); break;
                case QuotaChanged when OnUsageTab: _ = LoadUsageAsync(); break;
                case CollectorChanged: RefreshCollector(); if (_page == Page.Overview) _ = LoadOverviewAsync(); break;
                case ResumesChanged when OnResumesTab: _ = LoadResumesAsync(); break;
            }
        });
        _ = ReloadJobsAsync();
        _ = RefreshQueueBadgeAsync();
        Opened += (_, _) =>
        {
            if (!_firstOpen) return;
            _firstOpen = false;
            // Meta do plano: janela visível em menos de 1 s a frio (conta desde o início do processo).
            var ms = Program.ProcessAgeMs();
            StartupText.Text = $"Janela visível {ms:F0} ms depois do início do processo.";
            Program.Log($"Janela visível em {ms:F0} ms.");
            var smoke = Environment.GetEnvironmentVariable("ODRADEK_SMOKE");
            if (smoke == "1") _ = SmokeAsync();
            else if (smoke == "2") _ = SmokeActionsAsync();
            if (Environment.GetEnvironmentVariable("ODRADEK_SHOTS") is { Length: > 0 } shots) _ = ShotsAsync(shots);
        };
    }

    /// <summary>Teste de fumaça (ODRADEK_SMOKE=1): visita cada tela, seleciona o primeiro item e registra só contagens e tamanhos (nunca o conteúdo).</summary>
    private async Task SmokeAsync()
    {
        try
        {
            await Task.Delay(1500);
            foreach (var (page, label) in Pages)
            {
                NavList.SelectedIndex = Array.FindIndex(Pages, p => p.Page == page);
                await Task.Delay(900);
                switch (page)
                {
                    case Page.Jobs:
                        JobsList.SelectedIndex = _jobs.Count > 0 ? 0 : -1; await Task.Delay(200);
                        Program.Log($"SMOKE {label}: {_jobs.Count} vagas, título='{JobsTitle.Text}', detalhe {DetailBody.Text?.Length ?? 0} caracteres, botões={JobButtons.IsVisible}, lote={BulkExpander.IsVisible}");
                        break;
                    case Page.Activity:
                        QueueTabs.SelectedIndex = 0; await Task.Delay(300);
                        QueueList.SelectedIndex = _queueRows.Count > 0 ? 0 : -1; await Task.Delay(900);
                        Program.Log($"SMOKE {label} › IA: {_queueRows.Count} itens, título='{JobsTitle.Text}', detalhe {QueueDetailContent.Children.Count} blocos");
                        QueueTabs.SelectedIndex = 1; await Task.Delay(500);
                        LinkedInList.SelectedIndex = _linkedInRows.Count > 0 ? 0 : -1; await Task.Delay(300);
                        Program.Log($"SMOKE {label} › LinkedIn: {_linkedInRows.Count} itens, subtítulo='{JobsSubtitle.Text}', cabeçalho='{QueueLinkedInTab.Header}', detalhe {LinkedInDetailBody.Text?.Length ?? 0} caracteres");
                        QueueTabs.SelectedIndex = IndeedTabIndex; await Task.Delay(500);
                        IndeedList.SelectedIndex = _indeedRows.Count > 0 ? 0 : -1; await Task.Delay(300);
                        Program.Log($"SMOKE {label} › Indeed: {_indeedRows.Count} itens, subtítulo='{JobsSubtitle.Text}', cabeçalho='{QueueIndeedTab.Header}', detalhe {IndeedDetailBody.Text?.Length ?? 0} caracteres");
                        QueueTabs.SelectedIndex = LogsTabIndex; await Task.Delay(500);
                        Program.Log($"SMOKE {label} › Logs: {_logs.Count} linhas");
                        QueueTabs.SelectedIndex = UsageTabIndex; await Task.Delay(900);
                        Program.Log($"SMOKE {label} › Uso e cotas: apify='{ApifyText.Text}' barra={ApifyBar.Value:0} ia='{AiTitle.Text}' backup={BackupText.Text?.Length}");
                        QueueTabs.SelectedIndex = 0;
                        break;
                    case Page.Apply:
                        ApplyList.SelectedIndex = _applyRows.Count > 0 ? 0 : -1; await Task.Delay(600);
                        Program.Log($"SMOKE {label}: {_applyRows.Count} itens, subtítulo='{JobsSubtitle.Text}', selo={_applyNav?.Badge}, perguntas={ApplyQuestionsHost.Children.Count}, detalhe {ApplyDetailBody.Text?.Length ?? 0} caracteres");
                        break;
                    case Page.Overview: Program.Log($"SMOKE {label}: {OverviewHost.Children.Count} blocos"); break;
                    case Page.Settings:
                        Program.Log($"SMOKE {label}: {SettingsTabs.ItemCount} abas");
                        SettingsTabs.SelectedItem = SettingsResumesTab; await Task.Delay(700);
                        Program.Log($"SMOKE {label} › Currículos: {ResumesHost.Children.Count} cartões");
                        SettingsTabs.SelectedItem = SettingsSavedTab; await Task.Delay(500);
                        SettingsTabs.SelectedIndex = 0;
                        break;
                    case Page.Assistant: Program.Log($"SMOKE {label}: visível={AssistantPane.IsVisible}"); break;
                }
            }
            Program.Log("SMOKE fim");
        }
        catch (Exception ex) { Program.Log("SMOKE erro: " + ex); }
        if (Avalonia.Application.Current is App app) await app.QuitAsync();
    }

    /// <summary>Clique no X esconde na bandeja; <see cref="App.Quit"/> fecha de verdade.</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!App.Quitting)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true; // só na primeira vez da sessão: onde o app foi parar
                Toast.Show("O Odradek continua rodando na bandeja. Use Sair no menu do ícone para encerrar.");
            }
        }
        base.OnClosing(e);
    }

    private bool _trayHintShown;
}
