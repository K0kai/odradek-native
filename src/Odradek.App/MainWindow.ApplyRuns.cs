using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Dapper;
using Odradek.Core;
using Odradek.Core.Actions;
using Odradek.Core.Apply;
using Odradek.Core.Data;

namespace Odradek.App;

/// <summary>Linha da aba Candidaturas.</summary>
public sealed record ApplyRunRow(long Id, string Title, string Subtitle, string State, string UpdatedAt);

/// <summary>
/// Candidaturas: as candidaturas automáticas, o que cada uma pede ao usuário (pergunta, aprovação do envio, login) e a passagem para
/// o navegador padrão dele quando é preciso continuar à mão.
/// </summary>
public partial class MainWindow
{
    /// <summary>A janela aberta (os avisos da bandeja trazem a aba Candidaturas para a frente).</summary>
    public static MainWindow? Instance { get; private set; }

    private readonly ObservableCollection<ApplyRunRow> _applyRows = [];
    private bool _updatingApply;
    private ApplyRun? _applyDetail;
    private string _applyQuestionsFor = "";
    private Dictionary<long, ApplyGroup> _applyGroups = [];

    /// <summary>As divisões da aba, com o que fazer em cada uma (<c>null</c> = todas).</summary>
    private static readonly (ApplyGroup? Group, string Label, string Todo)[] ApplyFilterOptions =
    [
        (null, "Todas", ""),
        (ApplyGroup.Answer, "Responder", "O que fazer: responda as perguntas abaixo. Marque “Salvar” nas que devem valer para as próximas vagas."),
        (ApplyGroup.Approve, "Aprovar", "O que fazer: confira o que vai ser enviado e a captura, depois aprove ou recuse."),
        (ApplyGroup.SignIn, "Login ou captcha", "O que fazer: entre no site (ou resolva o captcha na janela aberta). A candidatura continua sozinha."),
        (ApplyGroup.Finish, "Terminar à mão", "O que fazer: abra no seu navegador e termine lá, depois marque “Marcar como candidatada”. Se não quiser a vaga, descarte."),
        (ApplyGroup.Queued, "Na fila", ""),
        (ApplyGroup.Sent, "Enviadas", ""),
        (ApplyGroup.Closed, "Encerradas", ""),
    ];

    private ApplyGroup? ApplyFilter => ApplyFilters.SelectedItem is ListBoxItem { Tag: ApplyGroup group } ? group : null;

    private bool OnApplyTab => _page == Page.Apply;
    // A tabela vale mesmo antes de os motores subirem; só interromper a execução em andamento depende do executor.
    private static ApplyStore? ApplyStoreOrNull { get; } = new(Program.Database);

    /// <summary>Abre Candidaturas.</summary>
    public void ShowApplyRuns()
    {
        Navigate(Page.Apply);
        ApplyFilters.SelectedIndex = 0; // o aviso pode ser de uma candidatura que o filtro atual esconde
        var index = Array.FindIndex(Pages, p => p.Page == Page.Apply);
        if (index >= 0 && NavList.SelectedIndex != index) NavList.SelectedIndex = index;
    }

    private void WireApplyTab()
    {
        Instance = this;
        ApplyList.ItemsSource = _applyRows;
        foreach (var (group, label, _) in ApplyFilterOptions) ApplyFilters.Items.Add(new ListBoxItem { Content = label, Tag = group });
        ApplyFilters.SelectedIndex = 0;
        ApplyFilters.SelectionChanged += (_, e) => { e.Handled = true; _ = RenderApplyRunsAsync(); };
        ApplyPauseButton.Click += (_, _) => { ResetConfirmations(); _ = RunAsync(ToggleApplyPause); };
        ApplyResumeOneButton.Click += (_, _) =>
        {
            if (_applyDetail is not { } run || !Program.EnginesCreated) return;
            _ = RunAsync(() => Program.Engines.Apply.ResumeOne(run.Id)
                ? "Candidatura retomada."
                : "Esta candidatura não pode ser retomada agora.", () => _ = RenderApplyRunsAsync());
        };
        ApplyStopOneButton.Click += (_, _) =>
        {
            if (_applyDetail is not { } run || !Program.EnginesCreated) return;
            _ = RunAsync(() => Program.Engines.Apply.StopOne(run.Id)
                ? "Candidatura parada. As outras seguem."
                : "Não dá para parar: ela já terminou ou já clicou em enviar.", () => _ = RenderApplyRunsAsync());
        };
        ApplyAppliedButton.Click += (_, _) => CloseByHand("applied", "Vaga marcada como candidatada.");
        ApplyDiscardButton.Click += (_, _) => CloseByHand("ignored", "Vaga descartada (está em Vagas › Ignoradas).");
        ApplyList.SelectionChanged += (_, _) => { if (!_updatingApply) _ = ShowApplyDetailAsync((ApplyList.SelectedItem as ApplyRunRow)?.Id); };
        WireConfirm(ApplyBackfillButton, ApplyBackfillCancel, BackfillWorth, CountBackfill,
            n => $"Confirmar: {n} vaga(s) para a candidatura automática", nothing: "Nenhuma vaga em “Para revisar” sem candidatura automática.");
        ApplyApproveButton.Click += (_, _) => Decide(approve: true);
        ApplyRejectButton.Click += (_, _) => Decide(approve: false);
        ApplyOpenButton.Click += (_, _) =>
        {
            if (_applyDetail is { } run) ApplyNotifier.OpenInDefaultBrowser(ApplyRunner.ManualUrl(JobUrl(run.JobId), run.Url));
        };
        ApplyLoginButton.Click += async (_, _) =>
        {
            if (_applyDetail is not { } run || !Program.EnginesCreated) return;
            var url = run.Url.Length > 0 ? run.Url : JobUrl(run.JobId);
            ApplyLoginButton.IsEnabled = false;
            Notify("Abrindo o navegador da automação: entre no site e feche a janela quando terminar.", false);
            try { Notify(await Task.Run(() => Program.Engines.Apply.OpenLoginWindowAsync(url)), false); }
            catch (Exception ex) { Notify("Não foi possível abrir o navegador da automação: " + ex.Message, true); }
            finally { ApplyLoginButton.IsEnabled = true; }
        };
        ApplyRetryButton.Click += (_, _) => RunApply(store => store.Retry(_applyDetail!.Id) ? "Candidatura de volta na fila." : "Esta candidatura não pode recomeçar agora.");
        ApplyCancelButton.Click += (_, _) => RunApply(store =>
        {
            var id = _applyDetail!.Id;
            if (!store.Cancel(id)) return "Esta candidatura já terminou.";
            if (Program.EnginesCreated) Program.Engines.Apply.InterruptCurrentIf(id);
            return "Candidatura cancelada.";
        });
        ApplyViewJobButton.Click += (_, _) => { if (_applyDetail is { } run) _ = OpenImportedJobAsync(run.JobId); };
        _ = RenderApplyRunsAsync(); // o número de pendências no cabeçalho da aba
        // Clique na miniatura: abre o visualizador com zoom e arrastar (a captura é da página inteira; reduzida, fica ilegível).
        ApplyScreenshot.PointerPressed += (_, _) =>
        {
            if (_applyDetail is { ScreenshotPath: { Length: > 0 } path } run && File.Exists(path))
                ImageViewerWindow.Show(this, path, run.Title.Length > 0 ? $"{run.Title} — {run.Company}" : "captura da candidatura");
        };
        ToolTip.SetTip(ApplyScreenshot, "Clique para ampliar (zoom e arrastar)");
    }

    /// <summary>
    /// Botão "Auto"/"Candidatura automática" da vaga: põe esta vaga na fila do navegador, mesmo com a opção geral desligada
    /// (ela só decide se as vagas aprovadas entram sozinhas).
    /// </summary>
    private void QueueAutoApply(long jobId, bool tailoredResume = false)
    {
        if (ApplyStoreOrNull is not { } store) return;
        _ = RunAsync(() =>
        {
            var existing = store.List().FirstOrDefault(r => r.JobId == jobId && ApplyStates.Active.Contains(r.State));
            if (existing is not null) return $"Esta vaga já está na candidatura automática ({ApplyStates.Label(existing.State)}). Veja em Candidaturas.";
            if (store.Enqueue(jobId, tailoredResume ? "pedida por você, com currículo sob medida" : "pedida por você", tailoredResume) is null) return "Esta vaga não pode entrar na candidatura automática (já candidatada ou removida).";
            ApplyRuntime.Wake();
            var browserOff = Program.EnginesCreated && !Program.Engines.Apply.BrowserAvailable;
            return browserOff ? "Na fila, mas o navegador da candidatura não está disponível nesta instalação."
                : "Na fila da candidatura automática. Acompanhe em Candidaturas.";
        });
    }

    private static string ToggleApplyPause()
    {
        var paused = QueuePause.IsPaused(Program.Database, QueuePause.Apply);
        var runner = Program.EnginesCreated ? Program.Engines.Apply : null;
        if (paused)
        {
            if (runner is null) QueuePause.Set(Program.Database, QueuePause.Apply, false);
            else runner.Unpause();
            return "Candidaturas retomadas.";
        }
        if (runner is null) { QueuePause.Set(Program.Database, QueuePause.Apply, true); return "Candidaturas paradas."; }
        return runner.Pause() ? "Candidaturas paradas." : "Paradas. A que está em andamento já clicou em enviar e vai terminar.";
    }

    /// <summary>"Marcar como candidatada" e "Descartar vaga": resolvem a vaga e tiram a candidatura de "Terminar à mão".</summary>
    private void CloseByHand(string jobStatus, string notice)
    {
        if (_applyDetail is not { } run || ApplyStoreOrNull is not { } store) return;
        _ = RunAsync(() =>
        {
            store.Cancel(run.Id); // uma que travou ainda está ativa; as já terminadas não mudam
            new JobActions(Program.Database).SetStatus(run.JobId, jobStatus);
            return notice;
        }, () => _ = RenderApplyRunsAsync());
    }

    private void RunApply(Func<ApplyStore, string> work)
    {
        if (ApplyStoreOrNull is not { } store || _applyDetail is null) return;
        _ = RunAsync(() => work(store), () => ApplyRuntime.Wake());
    }

    private static string JobUrl(long jobId)
    {
        using var connection = Program.Database.Open();
        return connection.ExecuteScalar<string?>("SELECT url FROM jobs WHERE id=@jobId", new { jobId }) ?? "";
    }

    private static int CountBackfill()
    {
        using var connection = Program.Database.Open();
        return connection.ExecuteScalar<int>(
            $"SELECT COUNT(*) FROM jobs WHERE status='worth' AND id NOT IN (SELECT job_id FROM apply_runs WHERE state IN ('pending','running','needs_login','question','awaiting_approval','stalled','submitted'))");
    }

    private static string BackfillWorth()
    {
        if (ApplyStoreOrNull is not { } store) return "O executor das candidaturas ainda não iniciou.";
        List<long> ids;
        using (var connection = Program.Database.Open())
            ids = connection.Query<long>(
                "SELECT id FROM jobs WHERE status='worth' AND id NOT IN (SELECT job_id FROM apply_runs WHERE state IN ('pending','running','needs_login','question','awaiting_approval','stalled','submitted')) ORDER BY id").ToList();
        var queued = ids.Count(id => store.Enqueue(id, "enviada por você (Para revisar)") is not null);
        ApplyRuntime.Wake();
        return $"{queued} vaga(s) na fila da candidatura automática. Elas são feitas uma por vez, com intervalo e limite diário.";
    }

    private void Decide(bool approve)
    {
        if (_applyDetail is not { } run || ApplyStoreOrNull is not { } store) return;
        if (ApplyRuntime.Decide(run.Id, approve)) { Notify(approve ? "Envio aprovado." : "Envio recusado: a vaga volta para você.", false); return; }
        // A execução já não estava esperando (prazo acabou): ela é preenchida de novo e pede a confirmação outra vez, com a página aberta.
        // Uma aprovação guardada enviava sozinha um formulário que ninguém tinha visto.
        _ = RunAsync(() =>
        {
            if (approve) return store.Retry(run.Id) ? "Ela será preenchida de novo e vai pedir sua confirmação antes de enviar." : "Esta candidatura não pode recomeçar agora.";
            store.SetState(run.Id, ApplyStates.Manual, "você recusou o envio automático");
            store.MarkManual(run.JobId, "você recusou o envio automático");
            return "Envio recusado: a vaga volta para “Para revisar”.";
        }, () => ApplyRuntime.Wake());
    }

    private async Task RenderApplyRunsAsync()
    {
        try { await RenderApplyRunsCoreAsync(); }
        catch (Exception ex) { Program.Log("Falha ao mostrar as candidaturas: " + ex); }
    }

    private async Task RenderApplyRunsCoreAsync()
    {
        if (ApplyStoreOrNull is not { } store) { ApplyEmpty.IsVisible = true; return; }
        var runs = await Task.Run(() => store.List());
        var waits = await Task.Run(() => WaitReasons(store, runs));
        _applyGroups = ApplyQueue.Groups(runs);
        _applyBulk?.ShowCounts(runs.GroupBy(r => ApplyQueue.CancelKey(r, _applyGroups[r.Id])).ToDictionary(g => g.Key, g => g.Count()));
        var filter = ApplyFilter;
        for (var i = 0; i < ApplyFilterOptions.Length; i++)
        {
            var (group, label, _) = ApplyFilterOptions[i];
            var count = group is null ? runs.Count : _applyGroups.Values.Count(g => g == group);
            if (ApplyFilters.Items[i] is ListBoxItem chip) chip.Content = $"{label} ({count})";
        }
        var wanted = runs.Where(r => filter is null || _applyGroups[r.Id] == filter).OrderBy(r => ApplyQueue.Rank(_applyGroups[r.Id])).Select(r => new ApplyRunRow(r.Id, r.Title.Length > 0 ? $"{r.Title} — {r.Company}" : $"Vaga #{r.JobId}",
            $"{ApplyStates.Label(r.State)}{RowProgress(r)} · {Format.Time(Clock.TryParse(r.UpdatedAt, out var at) ? at : DateTime.UtcNow)}{(waits.TryGetValue(r.Id, out var why) ? " · " + why : "")}{(r.Detail.Length > 0 ? " · " + r.Detail : "")}",
            r.State, r.UpdatedAt)).ToList();
        _updatingApply = true;
        try
        {
            var selected = (ApplyList.SelectedItem as ApplyRunRow)?.Id;
            for (var i = 0; i < wanted.Count; i++)
            {
                if (i == _applyRows.Count) _applyRows.Add(wanted[i]);
                else if (_applyRows[i] != wanted[i]) _applyRows[i] = wanted[i];
            }
            while (_applyRows.Count > wanted.Count) _applyRows.RemoveAt(_applyRows.Count - 1);
            ApplyList.SelectedItem = _applyRows.FirstOrDefault(r => r.Id == selected);
        }
        finally { _updatingApply = false; }
        ApplyEmpty.IsVisible = _applyRows.Count == 0;
        ApplyEmpty.Text = runs.Count == 0 ? "Nenhuma candidatura automática ainda." : "Nada nesta divisão.";
        var paused = QueuePause.IsPaused(Program.Database, QueuePause.Apply);
        SetPauseButton(ApplyPauseButton, paused);
        var waiting = _applyGroups.Values.Count(ApplyQueue.NeedsUser);
        if (_applyNav is not null && _applyNav.Badge != waiting) { _applyNav.Badge = waiting; if (_page == Page.Overview) _ = LoadOverviewAsync(); } // o selo do menu: quantas candidaturas esperam por você
        if (OnApplyTab)
        {
            var active = _applyGroups.Values.Count(g => g == ApplyGroup.Queued);
            var sent = _applyGroups.Values.Count(g => g == ApplyGroup.Sent);
            JobsSubtitle.Text = $"{(paused ? "Parada por você  ·  " : "")}Na fila: {active}  ·  Esperando você: {waiting}  ·  Enviadas: {sent}{(!Program.EnginesCreated || Program.Engines.Apply.BrowserAvailable ? "" : "  ·  navegador indisponível")}";
            JobsSubtitle.IsVisible = true;
        }
        await ShowApplyDetailAsync((ApplyList.SelectedItem as ApplyRunRow)?.Id);
    }

    private async Task ShowApplyDetailAsync(long? id)
    {
        var store = ApplyStoreOrNull;
        var run = id is { } runId && store is not null ? await Task.Run(() => store.Get(runId)) : null;
        _applyDetail = run;
        foreach (var button in new[] { ApplyResumeOneButton, ApplyStopOneButton, ApplyLoginButton, ApplyApproveButton, ApplyRejectButton, ApplyOpenButton, ApplyRetryButton, ApplyCancelButton, ApplyViewJobButton, ApplyAppliedButton, ApplyDiscardButton }) button.IsVisible = false;
        ApplyDetailTodo.IsVisible = false;
        if (run is null)
        {
            ApplyDetailTitle.Text = "Selecione uma candidatura";
            ApplyDetailState.Text = "";
            ApplyDetailBody.Text = "";
            ApplyHistoryHost.Children.Clear();
            ApplyHistoryTitle.IsVisible = false;
            _applyHistoryKey = "";
            ApplyQuestionsHost.IsVisible = false;
            ApplyScreenshot.IsVisible = false;
            _applyQuestionsFor = "";
            return;
        }
        ApplyDetailTitle.Text = run.Title.Length > 0 ? $"{run.Title} — {run.Company}" : $"Vaga #{run.JobId}";
        var where = run.State is ApplyStates.Running or ApplyStates.NeedsCaptcha or ApplyStates.ConfirmSubmit && ApplyLog.Parse(run.Log).LastOrDefault() is { } live
            ? $" — tentativa {live.Number}{(live.CurrentStep.Length > 0 ? " · " + live.CurrentStep : "")}" : "";
        var reason = run.State == ApplyStates.Pending && store is not null
            ? await Task.Run(() => WaitReasons(store, store.List()).GetValueOrDefault(run.Id, "")) : "";
        ApplyDetailState.Text = $"{ApplyStates.Label(run.State)}{where}{(reason.Length > 0 ? " — " + reason : "")}{(run.Detail.Length > 0 ? ": " + run.Detail : "")}";
        var approving = run.State is ApplyStates.ConfirmSubmit or ApplyStates.AwaitingApproval;
        ApplyApproveButton.IsVisible = approving;
        ApplyRejectButton.IsVisible = approving;
        ApplyLoginButton.IsVisible = run.State == ApplyStates.NeedsLogin;
        ApplyOpenButton.IsVisible = run.State is not ApplyStates.Submitted;
        ApplyRetryButton.IsVisible = run.State is ApplyStates.Stalled or ApplyStates.NeedsLogin or ApplyStates.Failed or ApplyStates.Manual or ApplyStates.AwaitingApproval;
        ApplyCancelButton.IsVisible = !ApplyStates.Final.Contains(run.State);
        ApplyViewJobButton.IsVisible = true;
        if (Program.EnginesCreated)
        {
            var runner = Program.Engines.Apply;
            var blocked = run.State == ApplyStates.Pending && (QueuePause.IsHeld(run.NextRunAt) || runner.Paused && !runner.IsReleased(run.Id));
            ApplyResumeOneButton.IsVisible = blocked;
            ApplyStopOneButton.IsVisible = !blocked && (run.State is ApplyStates.Pending or ApplyStates.Running or ApplyStates.NeedsCaptcha or ApplyStates.ConfirmSubmit
                || run.State == ApplyStates.Question && ApplyRuntime.IsWaitingAnswers(run.Id));
        }
        var section = _applyGroups.TryGetValue(run.Id, out var known) ? known : ApplyQueue.GroupOf(run);
        ApplyAppliedButton.IsVisible = ApplyDiscardButton.IsVisible = section == ApplyGroup.Finish;
        var todo = ApplyFilterOptions.First(o => o.Group == section).Todo;
        ApplyDetailTodo.Text = todo;
        ApplyDetailTodo.IsVisible = todo.Length > 0;
        RenderApplyQuestions(run);

        var shown = run.ScreenshotPath is { Length: > 0 } path && File.Exists(path);
        ApplyScreenshot.IsVisible = shown;
        if (shown && !ReferenceEquals(ApplyScreenshot.Tag, run.ScreenshotPath + run.UpdatedAt))
        {
            try
            {
                await using var stream = File.OpenRead(run.ScreenshotPath);
                ApplyScreenshot.Source = new Bitmap(stream);
                ApplyScreenshot.Tag = run.ScreenshotPath + run.UpdatedAt;
            }
            catch (IOException) { ApplyScreenshot.IsVisible = false; }
        }

        var body = new List<string>();
        var filled = ParseFilled(run.FilledJson);
        if (filled.Count > 0)
        {
            body.Add(approving ? "O que vai ser enviado:" : "Preenchido:");
            body.AddRange(filled.Select(f => $"• {Text.Take(f.Question, 90)}: {Text.Take(f.Answer, 160)}  ({SourceLabel(f.Source)})"));
            body.Add("");
        }
        if (run.Model.Length > 0) body.Add($"Modelo: {run.Model}  ·  Tentativas: {run.Attempts}  ·  Passos: {run.Steps}");
        if (run.Url.Length > 0) body.Add($"Última página: {run.Url}");
        RenderApplyHistory(run);
        var text = string.Join(Environment.NewLine, body);
        if (!string.Equals(ApplyDetailBody.Text, text, StringComparison.Ordinal)) ApplyDetailBody.Text = text;
    }

    /// <summary>Por que cada candidatura da fila ainda não começou (só as que têm o que esperar).</summary>
    private static Dictionary<long, string> WaitReasons(ApplyStore store, IReadOnlyList<ApplyRun> runs)
    {
        var gap = ApplySettings.Read(new SettingsStore(Program.Database).All()).MinGapMinutes;
        var last = store.LastFinished();
        var now = DateTime.UtcNow;
        var paused = QueuePause.IsPaused(Program.Database, QueuePause.Apply);
        var runner = Program.EnginesCreated ? Program.Engines.Apply : null;
        return runs.Select(r => (r.Id, Reason: ApplyQueue.WaitReason(r, runs, last, gap, now, paused, runner?.IsReleased(r.Id) == true))).Where(x => x.Reason.Length > 0).ToDictionary(x => x.Id, x => x.Reason);
    }

    /// <summary>"· tentativa 3 · passo 5 · formulário" enquanto a candidatura roda; "· 3 tentativas" depois.</summary>
    private static string RowProgress(ApplyRun run)
    {
        var attempts = ApplyLog.Parse(run.Log);
        if (attempts.Count == 0) return "";
        if (run.State is ApplyStates.Running or ApplyStates.NeedsCaptcha or ApplyStates.ConfirmSubmit)
            return $" · tentativa {attempts[^1].Number}{(attempts[^1].CurrentStep.Length > 0 ? " · " + attempts[^1].CurrentStep : "")}";
        return attempts.Count > 1 ? $" · {attempts.Count} tentativas" : "";
    }

    private string _applyHistoryKey = "";

    /// <summary>
    /// O histórico por tentativa (a mais recente aberta, as anteriores fechadas) e, dentro dela, por passo: o tipo de página, o que a IA
    /// disse e o que aconteceu no passo, recuado. O fim de cada tentativa aparece no título dela.
    /// </summary>
    private void RenderApplyHistory(ApplyRun run)
    {
        var key = $"{run.Id}|{run.Log.Length}|{run.State}";
        if (key == _applyHistoryKey) return; // não fecha o que o usuário abriu nem perde a seleção de texto
        _applyHistoryKey = key;
        ApplyHistoryHost.Children.Clear();
        var attempts = ApplyLog.Parse(run.Log);
        ApplyHistoryTitle.IsVisible = attempts.Count > 0;
        var running = run.State is ApplyStates.Running or ApplyStates.NeedsCaptcha or ApplyStates.ConfirmSubmit;
        for (var index = attempts.Count - 1; index >= 0; index--)
        {
            var attempt = attempts[index];
            var latest = index == attempts.Count - 1;
            var ending = attempt.Outcome is { } outcome ? Text.Take(outcome.Text, 90)
                : latest && running ? $"em andamento{(attempt.CurrentStep.Length > 0 ? " · " + attempt.CurrentStep : "")}" : "interrompida";
            var body = new StackPanel { Spacing = 4, Margin = new Avalonia.Thickness(4, 2, 0, 4) };
            foreach (var line in attempt.Setup) body.Children.Add(HistoryLine(line, indent: 0));
            foreach (var step in attempt.Steps)
            {
                body.Children.Add(new SelectableTextBlock
                {
                    Text = $"Passo {step.Number} · {ApplyLog.PageKindLabel(step.PageKind)}   {step.Time}",
                    FontWeight = Avalonia.Media.FontWeight.SemiBold, Margin = new Avalonia.Thickness(0, 6, 0, 0),
                });
                if (step.Notes.Length > 0) body.Children.Add(new SelectableTextBlock { Text = step.Notes, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "muted" } });
                foreach (var line in step.Lines) body.Children.Add(HistoryLine(line, indent: 14));
            }
            if (attempt.Outcome is { } end)
                body.Children.Add(new SelectableTextBlock
                {
                    Text = $"→ {end.Text}   {end.Time}", TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontWeight = Avalonia.Media.FontWeight.SemiBold,
                    Margin = new Avalonia.Thickness(0, 6, 0, 0),
                });
            foreach (var line in attempt.After) body.Children.Add(HistoryLine(line, indent: 0));
            ApplyHistoryHost.Children.Add(new Expander
            {
                Header = $"Tentativa {attempt.Number} · {attempt.Time} · {ending}",
                IsExpanded = latest, HorizontalAlignment = HorizontalAlignment.Stretch, Content = body,
            });
        }
    }

    private static SelectableTextBlock HistoryLine(ApplyLogLine line, int indent) => new()
    {
        Text = $"{line.Time}  {line.Text}", TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Avalonia.Thickness(indent, 0, 0, 0), Classes = { "muted" },
    };

    private static string SourceLabel(string source) => source switch
    {
        "user" => "sua resposta salva",
        "resume" or "cover_letter" => "arquivo",
        "consent" => "consentimento",
        "page" => "seu perfil, pela extensão",
        "job-source" => "site de origem da vaga",
        "profile" => "seu perfil",
        _ when source.StartsWith("fact:", StringComparison.Ordinal) => "seu perfil",
        _ when source.StartsWith("assistant", StringComparison.Ordinal) => "Assistente",
        _ => source,
    };

    private static List<(string Question, string Answer, string Source)> ParseFilled(string json)
    {
        if (json.Trim().Length == 0) return [];
        try
        {
            return (JsonNode.Parse(json) as JsonArray ?? []).OfType<JsonObject>()
                .Select(o => (Text.PyStr(o["question"]), Text.PyStr(o["answer"]), Text.PyStr(o["source"]))).ToList();
        }
        catch (System.Text.Json.JsonException) { return []; }
    }

    /// <summary>Perguntas que o perfil não respondeu: um campo por pergunta (lista quando há opções) e a escolha de salvar a resposta para as próximas vagas.</summary>
    private void RenderApplyQuestions(ApplyRun run)
    {
        var questions = run.State == ApplyStates.Question ? run.Questions : [];
        var key = $"{run.Id}|{run.QuestionJson}|{run.State}";
        if (key == _applyQuestionsFor) return; // não apaga o que o usuário está digitando
        _applyQuestionsFor = key;
        ApplyQuestionsHost.Children.Clear();
        ApplyQuestionsHost.IsVisible = questions.Count > 0;
        if (questions.Count == 0) return;
        ApplyQuestionsHost.Children.Add(new SelectableTextBlock { Text = "O formulário pergunta (marque “Salvar” para a resposta valer também nas próximas vagas; o que ficar salvo aparece em Filas › Respostas salvas):", TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "muted" } });
        var inputs = new List<(OpenQuestion Question, Func<string> Value, Func<bool> Save)>();
        foreach (var question in questions)
        {
            // Selecionável e com o botão de copiar: a pergunta costuma ser longa e o usuário a leva para outro lugar para responder.
            ApplyQuestionsHost.Children.Add(new SelectableTextBlock { Text = question.Question + (question.Required ? "" : " (opcional)"), TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontWeight = Avalonia.Media.FontWeight.SemiBold });
            var copy = new Button { Content = "Copiar pergunta", Classes = { "quiet", "link" }, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Avalonia.Thickness(0, 2, 0, 2) };
            copy.Click += async (_, _) => Notify(await Ui.CopyAsync(copy, question.Question) ? "Pergunta copiada." : "Não foi possível copiar a pergunta.", false);
            ApplyQuestionsHost.Children.Add(copy);
            if (question.Multiple && question.Options.Count > 0)
            {
                // Múltipla escolha: uma caixa por opção; a resposta junta as marcadas ("Remota; Híbrida").
                var panel = new StackPanel { Spacing = 2 };
                var boxes = question.Options.Select(option => new CheckBox { Content = option }).ToList();
                foreach (var box in boxes) panel.Children.Add(box);
                ApplyQuestionsHost.Children.Add(new TextBlock { Text = "Marque todas as que valem.", Classes = { "muted" } });
                ApplyQuestionsHost.Children.Add(panel);
                inputs.Add((question, () => string.Join(CheckboxGroups.Separator, boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Content!)), AddSaveChoice(question)));
            }
            else if (question.Options.Count > 0)
            {
                var box = new ComboBox { ItemsSource = question.Options.ToList(), HorizontalAlignment = HorizontalAlignment.Stretch };
                ApplyQuestionsHost.Children.Add(box);
                inputs.Add((question, () => box.SelectedItem as string ?? "", AddSaveChoice(question)));
            }
            else
            {
                var box = new TextBox { AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MinHeight = 34, MaxLength = question.MaxLength };
                ApplyQuestionsHost.Children.Add(box);
                inputs.Add((question, () => box.Text ?? "", AddSaveChoice(question)));
            }
        }
        var save = new Button { Content = "Salvar respostas e continuar", Classes = { "primary" }, Margin = new Avalonia.Thickness(0, 4, 0, 0) };
        save.Click += (_, _) =>
        {
            var answers = inputs.Where(i => i.Value().Trim().Length > 0).ToDictionary(i => i.Question.Question, i => i.Value().Trim());
            var missing = inputs.Count(i => i.Question.Required && i.Value().Trim().Length == 0);
            if (missing > 0) { Notify($"Responda as {missing} pergunta(s) obrigatória(s).", true); return; }
            if (ApplyStoreOrNull is not { } store) return;
            var id = run.Id;
            var notSaved = inputs.Where(i => !i.Save()).Select(i => i.Question.Question).ToHashSet();
            _ = RunAsync(() => store.Answer(id, answers, notSaved)
                ? "Respostas enviadas; a candidatura continua de onde parou."
                : "Respostas dadas; a candidatura recomeça na frente da fila.", () => { ApplyRuntime.Wake(); _ = LoadSavedAnswersAsync(); });
        };
        ApplyQuestionsHost.Children.Add(save);
    }

    /// <summary>
    /// A caixa "Salvar" sob a pergunta. Começa marcada, menos nas perguntas incomuns (documento, nome dos pais, salário de hoje),
    /// em que a resposta vale só para esta vaga a menos que o usuário marque.
    /// </summary>
    private Func<bool> AddSaveChoice(OpenQuestion question)
    {
        var byDefault = ApplyStore.SaveByDefault(question.Question);
        var box = new CheckBox { Content = "Salvar para as próximas vagas", IsChecked = byDefault, Margin = new Avalonia.Thickness(0, 0, 0, 4) };
        ToolTip.SetTip(box, byDefault ? "A resposta é reaproveitada quando outro formulário fizer esta pergunta."
            : "Pergunta incomum: começa desmarcada, a resposta vale só para esta vaga. Marque para reaproveitar nas próximas.");
        ApplyQuestionsHost.Children.Add(box);
        return () => box.IsChecked == true;
    }
}
