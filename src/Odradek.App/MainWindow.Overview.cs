using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Odradek.Core.Data;

namespace Odradek.App;

/// <summary>"Visão geral": resumo do dia, contagem por status (cada bloco abre a lista), últimas coletas e vagas recentes.</summary>
public partial class MainWindow
{
    private async Task LoadOverviewAsync()
    {
        try
        {
            var (data, daily, setup) = await Task.Run(() => { var queries = new PanelQueries(_database); return (queries.Dashboard(), queries.Daily(), ReadSetup()); });
            Dispatcher.UIThread.Post(() => { if (_page == Page.Overview) RenderOverview(data, daily, setup); });
        }
        catch (Exception ex) { Program.Log("Visão geral: " + ex.Message); }
    }

    /// <summary>O que já está pronto para a primeira coleta: alguma chave de IA, um currículo enviado e pelo menos uma coleta (ou vaga) no banco.</summary>
    private readonly record struct SetupState(bool AiKey, bool Resume, bool Collected)
    {
        public bool Done => AiKey && Resume && Collected;
    }

    private SetupState ReadSetup()
    {
        var settings = new SettingsStore(_database).All();
        var chosen = settings.GetValueOrDefault("ai_provider") is { Length: > 0 } p ? p : "gemini";
        var key = new[] { chosen, "tokenharbor", "mistral", "nvidia", "groq", "openrouter" }.Distinct().Any(name => { try { return Odradek.Core.SecretStore.Get(name).Length > 0; } catch { return false; } });
        using var connection = _database.Open();
        var resume = Dapper.SqlMapper.ExecuteScalar<long>(connection, "SELECT COUNT(*) FROM resumes") > 0;
        var collected = Dapper.SqlMapper.ExecuteScalar<long>(connection, "SELECT (SELECT COUNT(*) FROM runs) + (SELECT COUNT(*) FROM jobs)") > 0;
        return new SetupState(key, resume, collected);
    }

    /// <summary>Uma linha do passo a passo: marca de feito, o que fazer, e o botão que leva à tela certa.</summary>
    private static Control SetupStep(int number, bool done, string title, string hint, string button, Action open)
    {
        var mark = new TextBlock { Text = done ? "✓" : number.ToString(), FontSize = 16, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = title, FontWeight = FontWeight.SemiBold }, new TextBlock { Text = hint, Classes = { "muted" }, TextWrapping = TextWrapping.Wrap } } };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("36,*,Auto") };
        grid.Children.Add(mark);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        if (!done)
        {
            var go = new Button { Content = button, Classes = { "primary" }, VerticalAlignment = VerticalAlignment.Center };
            go.Click += (_, _) => open();
            Grid.SetColumn(go, 2);
            grid.Children.Add(go);
        }
        else text.Opacity = 0.6;
        var card = Ui.Card(grid);
        card.Padding = new Thickness(14, 10);
        return card;
    }

    private void OpenSettingsTab(TabItem? tab, int index = -1)
    {
        OpenPage(Page.Settings);
        if (tab is not null) SettingsTabs.SelectedItem = tab; else if (index >= 0) SettingsTabs.SelectedIndex = index;
    }

    private static TextBlock Heading(string text) => new() { Text = text, Classes = { "h2" }, Margin = new Thickness(0, 6, 0, 0) };

    private void OpenPage(Page page) => NavList.SelectedIndex = Array.FindIndex(Pages, p => p.Page == page);

    /// <summary>Uma linha clicável de "Precisa de você": o número, o que é, e para onde leva.</summary>
    private static Border Attention(long number, string label, string hint, Action open)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = label, FontWeight = FontWeight.SemiBold }, new TextBlock { Text = hint, Classes = { "muted" } } } };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("48,*,Auto") };
        grid.Children.Add(new TextBlock { Text = number.ToString(), FontSize = 24, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var go = new TextBlock { Text = "\uE76C", Classes = { "glyph", "muted" } };
        Grid.SetColumn(go, 2);
        grid.Children.Add(go);
        var card = Ui.Card(grid);
        card.Padding = new Thickness(14, 10);
        card.Cursor = new Cursor(StandardCursorType.Hand);
        card.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left) open(); };
        return card;
    }

    private void RenderOverview(DashboardData data, DailySummary daily, SetupState setup)
    {
        OverviewHost.Children.Clear();

        // Primeiro uso: três passos até a primeira coleta. Some sozinho quando tudo está pronto.
        if (!setup.Done)
        {
            OverviewHost.Children.Add(Heading("Primeiros passos"));
            var steps = new StackPanel { Spacing = 8 };
            steps.Children.Add(SetupStep(1, setup.AiKey, "Cole a chave de uma IA", "A triagem precisa de um provedor. O Gemini tem cota gratuita; o guia em Contas e chaves mostra como criar a chave.", "Abrir Contas e chaves", () => OpenSettingsTab(null, 3)));
            steps.Children.Add(SetupStep(2, setup.Resume, "Envie o seu currículo", "A IA compara cada vaga com ele para dar a nota e dizer o que você atende.", "Abrir Currículos", () => OpenSettingsTab(SettingsResumesTab)));
            steps.Children.Add(SetupStep(3, setup.Collected, "Faça a primeira coleta", "Confira o filtro em Busca e clique em “Iniciar coleta”, na lateral.", "Abrir Busca", () => OpenSettingsTab(null, 0)));
            OverviewHost.Children.Add(steps);
        }

        // O dia em números: os três blocos aparecem mesmo zerados (zero candidaturas hoje também é informação).
        OverviewHost.Children.Add(Heading("Hoje"));
        var day = new WrapPanel();
        var ignoredHint = daily.Today.IgnoredByAi > 0 ? $"{daily.Today.IgnoredByAi} descartada(s) pela IA" : null;
        day.Children.Add(DayTile(daily.Today.Found, daily.Yesterday.Found, "Encontradas", "Vagas novas coletadas hoje, de todas as fontes", null, () => SelectStatus(PanelQueries.AllStatuses)));
        day.Children.Add(DayTile(daily.Today.Applied, daily.Yesterday.Applied, "Candidaturas", "Candidaturas enviadas hoje (automáticas ou marcadas por você)", null, () => SelectStatus("applied")));
        day.Children.Add(DayTile(daily.Today.Ignored, daily.Yesterday.Ignored, "Ignoradas", "Vagas que passaram a ignoradas hoje: descarte da IA, filtros de região e título, vagas encerradas ou decisão sua", ignoredHint, () => SelectStatus("ignored")));
        OverviewHost.Children.Add(day);

        // O que espera por uma decisão: só aparece o que tem alguma coisa. Sem pendência, uma frase diz isso.
        OverviewHost.Children.Add(Heading("Precisa de você"));
        var attention = new StackPanel { Spacing = 8 };
        var waiting = _applyNav?.Badge ?? 0;
        var toReview = data.Counts.TryGetValue("worth", out var worth) ? worth : 0;
        if (waiting > 0) attention.Children.Add(Attention(waiting, "Candidaturas esperando você", "Pergunta, aprovação de envio, login ou captcha", () => OpenPage(Page.Apply)));
        if (toReview > 0) attention.Children.Add(Attention(toReview, "Vagas para revisar", "A IA aprovou: decida se candidata, salva ou ignora", () => SelectStatus("worth")));
        if (attention.Children.Count == 0) attention.Children.Add(Ui.Card(new TextBlock { Text = "Nada esperando por você. As vagas novas aparecem aqui depois da próxima coleta.", Classes = { "muted" }, TextWrapping = TextWrapping.Wrap }));
        OverviewHost.Children.Add(attention);
        if ((_queueNav?.Badge ?? 0) > 0)
        {
            var working = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
            working.Children.Add(Attention(_queueNav!.Badge, "Em andamento nas filas", "Triagem e leitura de vagas seguem sozinhas", () => OpenPage(Page.Activity)));
            OverviewHost.Children.Add(working);
        }

        // Os totais por status: só os que têm vagas (oito blocos quase todos zerados escondiam os que importam).
        OverviewHost.Children.Add(Heading("Vagas"));
        var tiles = new WrapPanel();
        foreach (var (key, _) in Defaults.Statuses)
        {
            var count = data.Counts.TryGetValue(key, out var n) ? n : 0;
            if (count == 0) continue;
            var label = Views.First(v => v.Key == key).Label; // o plural das pílulas de Vagas: aqui o bloco é uma lista, não um status
            var number = new TextBlock { Text = count.ToString(), FontSize = 22, FontWeight = FontWeight.SemiBold };
            var tile = Ui.Card(new StackPanel { Spacing = 2, Children = { number, new TextBlock { Text = label, Classes = { "muted" } } } });
            tile.MinWidth = 150; tile.Margin = new Thickness(0, 0, 10, 10); tile.Padding = new Thickness(14, 10);
            tile.Cursor = new Cursor(StandardCursorType.Hand);
            ToolTip.SetTip(tile, $"Abrir {label}");
            var statusKey = key;
            tile.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left) SelectStatus(statusKey); };
            tiles.Children.Add(tile);
        }
        if (tiles.Children.Count == 0) tiles.Children.Add(new TextBlock { Text = "Nenhuma vaga coletada ainda.", Classes = { "muted" } });
        OverviewHost.Children.Add(tiles);

        // Coletas: data, resultado e quantas vagas vieram. O texto técnico do motor só aparece quando a coleta não terminou bem, e inteiro na dica.
        OverviewHost.Children.Add(Heading("Últimas coletas"));
        var runs = new StackPanel { Spacing = 6 };
        foreach (var run in data.Runs)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("150,110,90,*") };
            row.Children.Add(new TextBlock { Text = Format.Date(run.StartedAt, true), Classes = { "muted" } });
            row.Children.Add(Cell(1, RunState(run.State)));
            row.Children.Add(Cell(2, $"{run.FoundCount} vaga(s)"));
            var clean = RunState(run.State) == "concluída";
            var message = Cell(3, Format.RunSummary(run.Message)); ((TextBlock)message).TextTrimming = TextTrimming.CharacterEllipsis; ((TextBlock)message).Classes.Add("muted");
            row.Children.Add(message);
            if (run.Message.Length > 0) ToolTip.SetTip(row, run.Message);
            runs.Children.Add(row);
        }
        if (data.Runs.Count == 0) runs.Children.Add(new TextBlock { Text = "Nenhuma coleta registrada ainda.", Classes = { "muted" } });
        OverviewHost.Children.Add(Ui.Card(runs));

        OverviewHost.Children.Add(Heading("Vagas recentes"));
        var recent = new StackPanel { Spacing = 6 };
        foreach (var job in data.Jobs)
        {
            var label = Format.StatusLabel(job.Status);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var text = new StackPanel { Children = { new TextBlock { Text = job.Title, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = $"{job.Company} · {job.Location}", Classes = { "muted" }, TextTrimming = TextTrimming.CharacterEllipsis } } };
            row.Children.Add(text);
            var badgeText = new TextBlock { Text = label, FontSize = 11, FontWeight = FontWeight.SemiBold };
            var badge = new Border { Classes = { "badge" }, Child = badgeText, Margin = new Thickness(10, 0, 0, 0) };
            Ui.Paint(badge, badgeText, job.Status == "worth" ? "WarningSoft" : job.Status == "applied" ? "SuccessSoft" : "NeutralSoft", job.Status == "worth" ? "Warning" : job.Status == "applied" ? "Success" : "Muted");
            Grid.SetColumn(badge, 1);
            row.Children.Add(badge);
            recent.Children.Add(row);
        }
        if (data.Jobs.Count == 0) recent.Children.Add(new TextBlock { Text = "Nenhuma vaga coletada ainda.", Classes = { "muted" } });
        OverviewHost.Children.Add(Ui.Card(recent));
    }

    /// <summary>Um bloco do resumo do dia: o número de hoje, o rótulo, um detalhe opcional e a comparação com ontem. Clicar abre a lista.</summary>
    private static Border DayTile(long today, long yesterday, string label, string tip, string? detail, Action open)
    {
        var body = new StackPanel { Spacing = 2, Children = { new TextBlock { Text = today.ToString(), FontSize = 22, FontWeight = FontWeight.SemiBold }, new TextBlock { Text = label, Classes = { "muted" } } } };
        if (detail is not null) body.Children.Add(new TextBlock { Text = detail, FontSize = 11, Classes = { "muted" } });
        body.Children.Add(new TextBlock { Text = $"ontem: {yesterday}", FontSize = 11, Classes = { "muted" }, Opacity = 0.75 });
        var tile = Ui.Card(body);
        tile.MinWidth = 170; tile.Margin = new Thickness(0, 0, 10, 10); tile.Padding = new Thickness(14, 10);
        tile.Cursor = new Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(tile, tip);
        tile.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left) open(); };
        return tile;
    }

    private static TextBlock Cell(int column, string text)
    {
        var block = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(block, column);
        return block;
    }

    private static string RunState(string state) => state switch
    {
        "running" => "em andamento", "finished" or "completed" or "done" => "concluída", "stopped" => "parada", "failed" or "error" => "com falha", _ => state,
    };
}
