using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using System.Text.Json.Nodes;
using Odradek.Core;
using Odradek.Core.Actions;
using Odradek.Core.Ai;
using Odradek.Core.Collector;
using Odradek.Core.Data;

namespace Odradek.App;

/// <summary>Pedaços de tela repetidos: rótulo + controle, cartão com borda, botão.</summary>
public static class Ui
{
    public static StackPanel Labeled(string label, Control control, string? help = null) =>
        Labeled(new TextBlock { Text = label, Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center }, control, help);

    /// <summary>Como <see cref="Labeled(string, Control, string?)"/>, com um cabeçalho livre (rótulo + selo, por exemplo).</summary>
    public static StackPanel Labeled(Control header, Control control, string? help = null)
    {
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(WithHelp(header, help));
        panel.Children.Add(control);
        return panel;
    }

    /// <summary>O controle com o marcador (?) ao lado; sem explicação, o próprio controle.</summary>
    public static Control WithHelp(Control control, string? help)
    {
        if (string.IsNullOrEmpty(help)) return control;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(control);
        row.Children.Add(new HelpMark { Text = help });
        return row;
    }

    public static Border Card(Control child) => new() { Child = child, Classes = { "card" } };

    public static async Task<bool> CopyAsync(Control from, string value)
    {
        try
        {
            if (TopLevel.GetTopLevel(from)?.Clipboard is not { } clipboard) return false;
            await clipboard.SetTextAsync(value);
            return true;
        }
        catch (Exception ex)
        {
            Program.Log("Não consegui copiar: " + ex.Message);
            return false;
        }
    }

    /// <summary>Selo colorido (fundo e texto pelas cores do tema, que acompanham a troca claro/escuro).</summary>
    public static void Paint(Border badge, TextBlock text, string backgroundKey, string foregroundKey)
    {
        badge.Bind(Border.BackgroundProperty, badge.GetResourceObservable(backgroundKey));
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable(foregroundKey));
    }

    public static Button Button(string text, Action onClick)
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>Chama <paramref name="changed"/> quando o valor editável do controle muda (e não a cada passagem do mouse).</summary>
    public static void OnEdited(Control control, Action changed) =>
        control.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty || e.Property == ToggleButton.IsCheckedProperty
                || e.Property == CalendarDatePicker.SelectedDateProperty || e.Property == SelectingItemsControl.SelectedIndexProperty || e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty) changed();
        };
}

/// <summary>
/// Configurações editáveis, em 4 abas com rascunho: cada aba mostra "Alterações não salvas" e tem o seu botão Salvar. Só os campos
/// alterados são enviados (os segredos só quando preenchidos) e a validação é a de <see cref="SettingsActions"/>.
/// </summary>
public sealed class SettingsEditor(Database db, Action<string, bool> notify)
{
    private sealed class Entry(SettingField field, Func<string> read, Action<string> reset)
    {
        public SettingField Field { get; } = field;
        public Func<string> Read { get; } = read;
        public Action<string> Reset { get; } = reset; // define o valor "salvo" (limpa o campo de segredo)
        public string Baseline { get; set; } = read();
        public bool Dirty => Field.Kind == FieldKind.Secret ? Read().Length > 0 : Read() != Baseline;
    }

    private sealed class TabState
    {
        public required SettingTab Tab { get; init; }
        public required TabItem Item { get; init; }
        public List<Entry> Entries { get; } = [];
        public TextBlock State { get; } = new() { Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center };
        public Button Save { get; } = new() { Content = "Salvar", IsEnabled = false, Classes = { "primary" } };
    }

    private readonly List<TabState> _tabs = [];

    /// <summary>Abas que não vêm de <see cref="SettingsLayout"/> (Currículos, Respostas salvas, Aparência): ficam depois das editáveis.</summary>
    public IReadOnlyList<TabItem> ExtraTabs { get; init; } = [];

    /// <summary>Alguma aba tem rascunho não salvo (a tela não reconstrói as abas nesse caso).</summary>
    public bool Dirty => _tabs.Any(t => t.Entries.Any(e => e.Dirty));

    public void Build(TabControl host, IReadOnlyDictionary<string, string> values)
    {
        var selected = Math.Max(0, host.SelectedIndex);
        _tabs.Clear();
        _secretViews.Clear();
        _providerRead = null;
        foreach (var tab in SettingsLayout.Tabs)
        {
            var state = new TabState { Tab = tab, Item = new TabItem { Header = tab.Label } };
            var panel = new StackPanel { Spacing = 12, Margin = new Thickness(0, 12, 12, 12), Width = 720, HorizontalAlignment = HorizontalAlignment.Left };
            state.Save.Click += async (_, _) => await SaveAsync(state);
            foreach (var section in tab.Sections) panel.Children.Add(BuildSection(state, section, values));
            // O Salvar fica numa barra fixa embaixo da aba: acompanha o usuário enquanto ele rola e está sempre perto do campo que ele mexeu.
            var footer = new Border { Classes = { "savebar" }, Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { state.Save, state.State } } };
            var page = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
            page.Children.Add(new ScrollViewer { Content = panel });
            Grid.SetRow(footer, 1);
            page.Children.Add(footer);
            state.Item.Content = page;
            _tabs.Add(state);
            Refresh(state);
        }
        var all = _tabs.Select(t => t.Item).Concat(ExtraTabs).ToList();
        host.ItemsSource = all;
        host.SelectedIndex = Math.Min(selected, all.Count - 1);
    }

    private static void OpenGuide(Control from, string id) => GuidesWindow.Show(TopLevel.GetTopLevel(from) as Window, id);

    private Control BuildSection(TabState state, SettingSection section, IReadOnlyDictionary<string, string> values)
    {
        var card = new StackPanel { Spacing = 8 };
        var title = Ui.WithHelp(new TextBlock { Text = section.Title, Classes = { "h2" }, VerticalAlignment = VerticalAlignment.Center }, section.Help);
        if (section.Guide.Length == 0) card.Children.Add(title);
        else
        {
            var guide = new Button { Content = section.Guide == Guides.Actors ? "Guia dos actors" : "Guia passo a passo", Classes = { "quiet", "link" } };
            guide.Click += (_, _) => OpenGuide(guide, section.Guide == SettingsLayout.AiGuide
                ? (_providerRead?.Invoke() == "openai" ? Guides.OpenAi : Guides.Gemini) // o do provedor escolhido agora na tela
                : section.Guide);
            var header = new DockPanel();
            DockPanel.SetDock(guide, Dock.Right);
            header.Children.Add(guide);
            title.HorizontalAlignment = HorizontalAlignment.Left;
            header.Children.Add(title);
            card.Children.Add(header);
        }
        foreach (var field in section.Fields)
        {
            if (field.Key == "__extension_token_hash__") { card.Children.Add(BuildExtension()); continue; }
            if (field.Kind == FieldKind.Providers) { card.Children.Add(BuildProviders(state, values)); continue; }
            if (field.Kind == FieldKind.Actors) { card.Children.Add(BuildActors(state, field, values)); continue; }
            var (control, entry) = BuildField(field, values);
            card.Children.Add(control);
            if (field.Kind == FieldKind.Filter) card.Children.Add(BuildFilterAction(state, field, values));
            if (entry is null) continue;
            state.Entries.Add(entry);
        }
        if (section.Title == "E-mail (SMTP)")
        {
            var result = new TextBlock { Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
            var test = Ui.Button("Enviar e-mail de teste", () => { });
            test.Click += async (_, _) =>
            {
                test.IsEnabled = false; result.Text = "Enviando…";
                try { var r = await new EmailActions(db).SendTestAsync(); result.Text = r.Notice; notify(r.Notice, !r.Ok); }
                finally { test.IsEnabled = true; }
            };
            ToolTip.SetTip(test, "Usa o que já está salvo: salve a aba antes.");
            card.Children.Add(test);
            card.Children.Add(result);
        }
        return Ui.Card(card);
    }

    private (Control Control, Entry? Entry) BuildField(SettingField field, IReadOnlyDictionary<string, string> values)
    {
        var raw = values.TryGetValue(field.Key, out var v) ? v : "";
        switch (field.Kind)
        {
            case FieldKind.Filter:
            {
                var shown = new SelectableTextBlock { Text = SettingsLayout.Display(field, values), TextWrapping = TextWrapping.Wrap };
                _filterTexts[field.Key] = shown;
                return (shown, null); // o título da seção já diz qual filtro é
            }
            case FieldKind.Toggle:
            {
                var box = new CheckBox { Content = field.Label, IsChecked = raw == "1" };
                var entry = new Entry(field, () => box.IsChecked == true ? "1" : "0", s => box.IsChecked = s == "1");
                Attach(box, entry);
                return (Ui.WithHelp(box, field.Help), entry);
            }
            case FieldKind.Select:
            {
                var options = (field.Options ?? []).ToList();
                if (options.All(o => o.Value != raw)) options.Insert(0, (raw, raw.Length == 0 ? "—" : raw));
                var combo = new ComboBox { ItemsSource = options.Select(o => o.Label).ToList(), SelectedIndex = options.FindIndex(o => o.Value == raw), MinWidth = 260 };
                var entry = new Entry(field, () => combo.SelectedIndex >= 0 ? options[combo.SelectedIndex].Value : raw, s => combo.SelectedIndex = options.FindIndex(o => o.Value == s));
                Attach(combo, entry);
                if (field.Key == "ai_provider") _providerRead = entry.Read; // a chave da IA mostra o estado do provedor escolhido
                return (Ui.Labeled(field.Label, combo), entry);
            }
            case FieldKind.Sources:
            {
                var boxes = SettingsLayout.SourceOptions.Select(o => (o.Id, Box: new CheckBox { Content = o.Label })).ToList();
                var panel = new StackPanel { Spacing = 2 };
                string Read()
                {
                    var items = raw.Split(',').Select(s => s.Trim().ToLowerInvariant()).Where(s => s.Length > 0).ToList();
                    foreach (var (id, box) in boxes)
                    {
                        if (box.IsChecked == true && !items.Contains(id)) items.Add(id);
                        if (box.IsChecked != true) items.Remove(id);
                    }
                    return string.Join(',', items);
                }
                foreach (var (id, box) in boxes) { box.IsChecked = raw.Split(',').Select(s => s.Trim().ToLowerInvariant()).Contains(id); panel.Children.Add(box); }
                var entry = new Entry(field, Read, s => { foreach (var (id, box) in boxes) box.IsChecked = s.Split(',').Contains(id); });
                foreach (var (_, box) in boxes) Attach(box, entry);
                return (Ui.Labeled(field.Label, panel), entry);
            }
            case FieldKind.Secret:
            {
                var box = new TextBox { PasswordChar = '•', MinWidth = 320 };
                var entry = new Entry(field, () => box.Text ?? "", _ => box.Text = "");
                Attach(box, entry);

                // Selo ao lado do rótulo (como o "Configurada ✓" do painel web): verde com a chave no cofre, azul com uma nova digitada
                // e ainda não salva, cinza sem chave. A chave da IA segue o provedor escolhido agora na tela, não só o salvo.
                var badgeText = new TextBlock { FontSize = 11, FontWeight = FontWeight.SemiBold };
                var badge = new Border { Classes = { "badge" }, Child = badgeText };
                void Update()
                {
                    var provider = _providerRead?.Invoke() ?? (values.TryGetValue("ai_provider", out var p) ? p : null);
                    var (stored, origin) = SecretStore.Lookup(SettingsLayout.SecretName(field, provider));
                    if (entry.Read().Length > 0)
                    {
                        badgeText.Text = "●  Nova chave: salve para aplicar";
                        Ui.Paint(badge, badgeText, "AccentSoft", "Accent");
                        box.PlaceholderText = "";
                    }
                    else if (stored.Length > 0)
                    {
                        badgeText.Text = origin == SecretStore.Origin.Environment ? "✓  Configurada (variável de ambiente)" : "✓  Configurada";
                        Ui.Paint(badge, badgeText, "SuccessSoft", "Success");
                        box.PlaceholderText = "Deixe vazio para manter a atual";
                    }
                    else
                    {
                        badgeText.Text = "Não configurada";
                        Ui.Paint(badge, badgeText, "NeutralSoft", "Muted");
                        box.PlaceholderText = "Cole a chave aqui";
                    }
                }
                _secretViews[entry] = Update;
                Update();
                var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                header.Children.Add(new TextBlock { Text = field.Label, Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center });
                header.Children.Add(badge);
                ToolTip.SetTip(badge, "O valor fica no Cofre de Credenciais do Windows e nunca volta para a tela.");
                return (Ui.Labeled(header, box, field.Help), entry);
            }
            default:
                if (SettingsLayout.Sliders.TryGetValue(field.Key, out var range))
                {
                    var current = int.TryParse(raw, out var n) ? Math.Clamp(n, range.Min, range.Max) : range.Default;
                    var slider = new Slider { Minimum = range.Min, Maximum = range.Max, Value = current, TickFrequency = 1, IsSnapToTickEnabled = true, MinWidth = 320 };
                    var caption = new TextBlock { Opacity = 0.7 };
                    void Show() => caption.Text = field.Key == "job_selection_optimism"
                        ? $"{(int)slider.Value} — exige {SettingsLayout.Coverage((int)slider.Value)}% dos requisitos obrigatórios"
                        : (int)slider.Value <= 1 ? "até 24 horas" : $"até {(int)slider.Value} dias";
                    Show();
                    slider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) Show(); };
                    var entry = new Entry(field, () => ((int)slider.Value).ToString(), s => slider.Value = int.TryParse(s, out var m) ? m : range.Default) { Baseline = current.ToString() };
                    Attach(slider, entry);
                    var panel = new StackPanel { Spacing = 2 };
                    panel.Children.Add(slider); panel.Children.Add(caption);
                    return (Ui.Labeled(field.Label, panel), entry);
                }
                if (SettingsLayout.PromptDefaults.TryGetValue(field.Key, out var promptDefault))
                {
                    // Vazio = padrão: a caixa mostra o texto padrão (editável). Texto igual ao padrão não é guardado, então o app segue o padrão quando ele melhora.
                    string Shown(string s) => s.Trim().Length == 0 ? promptDefault : s;
                    var prompt = new TextBox { Text = Shown(raw), MinWidth = 320, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 220, MaxHeight = 420 };
                    var promptEntry = new Entry(field, () => prompt.Text ?? "", s => prompt.Text = Shown(s));
                    Attach(prompt, promptEntry);
                    var status = new TextBlock { Classes = { "muted" }, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
                    var restore = new Button { Content = "Restaurar o padrão", Classes = { "quiet" } };
                    void Refresh()
                    {
                        var isDefault = (prompt.Text ?? "").Trim() == promptDefault.Trim();
                        status.Text = isDefault ? "Texto padrão" : "Personalizado";
                        restore.IsEnabled = !isDefault; // sempre à vista: sem alteração, não há o que restaurar
                    }
                    prompt.TextChanged += (_, _) => Refresh();
                    restore.Click += (_, _) => prompt.Text = promptDefault;
                    Refresh();
                    var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
                    bar.Children.Add(status); bar.Children.Add(restore);
                    var box = new StackPanel { Spacing = 4 };
                    box.Children.Add(prompt); box.Children.Add(bar);
                    return (Ui.Labeled(field.Label, box, field.Help), promptEntry);
                }
                var text = new TextBox { Text = raw, MinWidth = 320, TextWrapping = TextWrapping.Wrap };
                if (SettingsLayout.MultiLine.Contains(field.Key)) { text.AcceptsReturn = true; text.MinHeight = 110; text.MaxHeight = 260; }
                var textEntry = new Entry(field, () => text.Text ?? "", s => text.Text = s);
                Attach(text, textEntry);
                return (Ui.Labeled(field.Label, text, field.Help), textEntry);
        }
    }

    /// <summary>Uma linha da lista de provedores: o que a tela deixa mudar, sobre a predefinição.</summary>
    private sealed class ProviderRow(AiProviderEntry baseEntry, CheckBox enabled, TextBox models, CheckBox vision, ComboBox mode, CheckBox decisions, CheckBox general, CheckBox calibrate)
    {
        public static readonly string[] Modes = [AiProviders.ModeSchema, AiProviders.ModeObject, AiProviders.ModePrompt];
        public AiProviderEntry Base { get; } = baseEntry;
        public CheckBox Enabled { get; } = enabled;
        public TextBox Models { get; } = models;
        public CheckBox Vision { get; } = vision;
        public ComboBox Mode { get; } = mode;
        public CheckBox Decisions { get; } = decisions;
        public CheckBox General { get; } = general;
        public CheckBox Calibrate { get; } = calibrate;
        public Entry? Key { get; set; }

        public AiProviderEntry Current() => Base with
        {
            Enabled = Enabled.IsChecked == true,
            Models = Base.Id == AiProviders.TokenHarbor ? Base.Models : AiProviders.ParseModels(Models.Text),
            Vision = Vision.IsChecked == true,
            JsonMode = Mode.SelectedIndex >= 0 ? Modes[Mode.SelectedIndex] : Base.JsonMode,
            UseForDecisions = Decisions.IsChecked == true,
            UseForGeneral = General.IsChecked == true,
            Calibrate = Calibrate.IsChecked == true,
        };
    }

    /// <summary>
    /// Provedores gratuitos depois do principal: ligar, ordem, chave, modelos, imagem e formato de JSON, com um botão Testar que faz uma chamada
    /// mínima ao provedor (e, se marcado, uma com imagem). Os limites são os da predefinição, mostrados só para leitura.
    /// </summary>
    private Control BuildProviders(TabState state, IReadOnlyDictionary<string, string> values)
    {
        values.TryGetValue(AiProviders.SettingKey, out var stored);
        values.TryGetValue("tokenharbor_fallback_models", out var harborModels);
        var rows = new List<ProviderRow>();
        var list = new StackPanel { Spacing = 8 };
        Entry? providersEntry = null;
        void Changed() { if (providersEntry is not null && _refreshers.TryGetValue(providersEntry, out var refresh)) refresh(); }

        foreach (var provider in AiProviders.Load(stored, harborModels))
        {
            var enabled = new CheckBox { Content = provider.Name, IsChecked = provider.Enabled, FontWeight = FontWeight.SemiBold };
            var models = new TextBox { Text = string.Join(", ", provider.Models), MinWidth = 320, TextWrapping = TextWrapping.Wrap };
            var vision = new CheckBox { Content = "Aceita imagem (captcha e resgate)", IsChecked = provider.Vision };
            var modeIndex = Math.Max(0, Array.IndexOf(ProviderRow.Modes, provider.JsonMode));
            var mode = new ComboBox { ItemsSource = new[] { "JSON estrito (schema)", "JSON simples + schema no texto", "Só o texto" }, SelectedIndex = modeIndex, MinWidth = 260 };
            var decisions = new CheckBox { Content = "Triagem e resgate", IsChecked = provider.UseForDecisions };
            ToolTip.SetTip(decisions, "Decide quais vagas valem a pena e destrava candidaturas. Os modelos de reserva vêm desligados aqui: só o Gemini e o TokenHarbor decidem, até um teste mostrar que o modelo concorda com o Gemini.");
            var general = new CheckBox { Content = "Demais funções", IsChecked = provider.UseForGeneral };
            ToolTip.SetTip(general, "Assistente, cartas, filtros, análise de currículo e preenchimento de formulários.");
            var calibrate = new CheckBox { Content = "Calibrar a triagem", IsChecked = provider.Calibrate };
            ToolTip.SetTip(calibrate, "Acrescenta regras de auditoria ao pedido de triagem (obrigatório é o que está em Requisitos, listar cada requisito uma vez, não hesitar em parcial) e recusa respostas com lista repetida ou parcial demais. Medido contra o Gemini; ligue nos modelos que ficam abaixo ou 'fora de calibre'.");
            var row = new ProviderRow(provider, enabled, models, vision, mode, decisions, general, calibrate);
            rows.Add(row);
            foreach (var control in new Control[] { enabled, models, vision, mode, decisions, general, calibrate }) Ui.OnEdited(control, Changed);

            var up = new Button { Content = "▲", Classes = { "quiet" } };
            var down = new Button { Content = "▼", Classes = { "quiet" } };
            var moves = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            moves.Children.Add(up); moves.Children.Add(down);
            var header = new DockPanel();
            DockPanel.SetDock(moves, Dock.Right);
            header.Children.Add(moves);
            header.Children.Add(enabled);

            var card = new StackPanel { Spacing = 6 };
            card.Children.Add(header);
            var scope = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
            scope.Children.Add(decisions); scope.Children.Add(general); scope.Children.Add(calibrate);
            card.Children.Add(scope);
            card.Children.Add(new TextBlock { Text = "Limites gratuitos: " + AiProviders.Describe(provider.Limits, provider.Local), Classes = { "muted" }, FontSize = 11, TextWrapping = TextWrapping.Wrap });
            if (provider.Id == AiProviders.TokenHarbor)
                card.Children.Add(new TextBlock { Text = "A chave e os modelos ficam na seção TokenHarbor, logo abaixo.", Classes = { "muted" }, FontSize = 11 });
            else
            {
                if (provider.Cli)
                    card.Children.Add(new TextBlock { Text = "Usa o app do ChatGPT/Codex instalado neste computador e a conta que ele já tem: não precisa de chave. Conta no limite da sua conta do ChatGPT; cada chamada abre o agente (alguns segundos a mais). Para a triagem, ligue só depois do teste de concordância com o Gemini.", Classes = { "muted" }, FontSize = 11, TextWrapping = TextWrapping.Wrap });
                else if (!provider.Local)
                {
                    var (keyControl, keyEntry) = BuildField(new SettingField(AiProviders.KeyFieldPrefix + provider.Id, "Chave", FieldKind.Secret, Secret: AiProviders.SecretName(provider.Id)), values);
                    row.Key = keyEntry;
                    if (keyEntry is not null) state.Entries.Add(keyEntry);
                    card.Children.Add(keyControl);
                }
                else card.Children.Add(new TextBlock { Text = "Roda neste computador (Ollama): não usa chave. Entra no teste e na lista só depois de ligado.", Classes = { "muted" }, FontSize = 11, TextWrapping = TextWrapping.Wrap });
                card.Children.Add(Ui.Labeled("Modelos (em ordem)", models));
                var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
                options.Children.Add(vision);
                options.Children.Add(Ui.Labeled("Formato de JSON", mode));
                card.Children.Add(options);
            }

            var image = new CheckBox { Content = "Testar também com imagem", IsEnabled = provider.Vision || provider.Id == AiProviders.TokenHarbor };
            var test = new Button { Content = "Testar" };
            var result = new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 520 };
            vision.PropertyChanged += (_, e) => { if (e.Property == ToggleButton.IsCheckedProperty) image.IsEnabled = vision.IsChecked == true; };
            test.Click += async (_, _) =>
            {
                var current = row.Current();
                var typed = row.Key?.Read().Trim() ?? "";
                var key = typed.Length > 0 ? typed : SecretStore.Get(AiProviders.SecretName(current.Id));
                var withImage = image.IsChecked == true && image.IsEnabled; // lido na thread da interface: dentro do Task.Run o controle não pode ser acessado
                var runtime = new AiProviderRuntime(current with { Enabled = true }, key);
                test.IsEnabled = false; result.Text = "Testando…";
                try
                {
                    var outcome = await Task.Run(() => Program.Engines.Ai.TestAsync(runtime, withImage));
                    result.Text = $"{(outcome.Ok ? "✓" : "✗")} {outcome.Message}" + (outcome.Elapsed > TimeSpan.Zero ? $" ({outcome.Elapsed.TotalSeconds:0.0} s)" : "");
                }
                catch (Exception ex) { result.Text = "✗ " + ex.Message; }
                finally { test.IsEnabled = true; }
            };
            var testBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            testBar.Children.Add(test);
            if (provider.Local)
            {
                // O modelo local ocupa RAM e placa de vídeo: o app o descarrega sozinho depois de alguns minutos parado, e este botão faz na hora.
                var unload = new Button { Content = "Descarregar da memória" };
                ToolTip.SetTip(unload, "Tira o modelo da RAM e da placa de vídeo agora. O app já faz isso sozinho depois de 5 minutos sem uso e ao fechar.");
                unload.Click += async (_, _) =>
                {
                    unload.IsEnabled = false; result.Text = "Descarregando…";
                    try { result.Text = (await Task.Run(() => Program.Engines.Ai.UnloadLocalAsync())).Message; }
                    catch (Exception ex) { result.Text = "✗ " + ex.Message; }
                    finally { unload.IsEnabled = true; }
                };
                testBar.Children.Add(unload);
            }
            testBar.Children.Add(image); testBar.Children.Add(result);
            card.Children.Add(testBar);

            var view = Ui.Card(card);
            list.Children.Add(view);
            void Move(int delta)
            {
                var from = rows.IndexOf(row);
                var to = from + delta;
                if (to < 0 || to >= rows.Count) return;
                (rows[from], rows[to]) = (rows[to], rows[from]);
                list.Children.Move(from, to);
                Changed();
            }
            up.Click += (_, _) => Move(-1);
            down.Click += (_, _) => Move(1);
        }

        string Read() => AiProviders.Serialize(rows.Select(r => r.Current()));
        var field = new SettingField(AiProviders.SettingKey, "", FieldKind.Providers);
        providersEntry = new Entry(field, Read, _ => { });
        state.Entries.Add(providersEntry);
        return list;
    }

    /// <summary>Um cartão da lista de actors: o que a tela deixa mudar, sobre o JSON original (que guarda os campos que ela não mostra).</summary>
    private sealed class ActorRow(JsonObject original, CheckBox enabled, TextBox label, TextBox id, TextBox count, ComboBox mode, TextBox template)
    {
        public JsonObject Original { get; } = original;
        public CheckBox Enabled { get; } = enabled;
        public TextBox Label { get; } = label;
        public TextBox Id { get; } = id;
        public TextBox Count { get; } = count;
        public ComboBox Mode { get; } = mode;
        public TextBox Template { get; } = template;
        public Control? View { get; set; }

        public JsonObject Current() => ApifyActors.WithEdits(Original, Enabled.IsChecked == true, Label.Text ?? "", Id.Text ?? "", Count.Text ?? "", Mode.SelectedIndex == 1, Template.Text ?? "");
    }

    private static readonly System.Text.Json.JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Actors do Apify, um cartão por actor: ligar, desligar, remover, mudar a ordem e adicionar (de uma lista pronta ou em branco). Cada cartão tem os
    /// seus campos; ao salvar, <see cref="ApifyActors.Merge"/> junta todos em uma só lista, que é o que a coleta lê.
    /// </summary>
    private Control BuildActors(TabState state, SettingField field, IReadOnlyDictionary<string, string> values)
    {
        values.TryGetValue(field.Key, out var stored);
        var parsed = ApifyActors.ParseStored(stored);
        var rows = new List<ActorRow>();
        var list = new StackPanel { Spacing = 8 };
        Entry? entry = null;
        void Changed() { if (entry is not null && _refreshers.TryGetValue(entry, out var refresh)) refresh(); }
        var empty = new TextBlock { Text = "Nenhum actor na lista. Adicione um abaixo: a lista precisa de pelo menos um para salvar.", Classes = { "muted" }, TextWrapping = TextWrapping.Wrap };
        void ShowEmpty() => empty.IsVisible = rows.Count == 0;

        void AddRow(JsonObject actor)
        {
            var enabled = new CheckBox { Content = "Ativo", IsChecked = actor["enabled"] is null || Text.Truthy(actor["enabled"]) };
            ToolTip.SetTip(enabled, "Desligado, o actor fica guardado aqui e a coleta o pula (não gasta créditos). Ligue de novo quando quiser usá-lo.");
            var label = new TextBox { Text = Text.PyStr(actor["label"]), MinWidth = 220, Watermark = "Nome nos Logs" };
            var id = new TextBox { Text = Text.PyStr(actor["id"]), MinWidth = 340, Watermark = "dono~nome-do-actor" };
            var count = new TextBox { Text = actor["count"] is null ? "" : Text.PyStr(actor["count"]), Width = 90, Watermark = "padrão" };
            ToolTip.SetTip(count, "Vagas deste actor por coleta (1 a 100). Vazio usa “Vagas por busca (padrão)”.");
            var custom = Text.PyStr(actor["input_mode"]).ToLowerInvariant() != "linkedin_search";
            var mode = new ComboBox { ItemsSource = new[] { "Busca do LinkedIn (endereços)", "Personalizado (modelo JSON)" }, SelectedIndex = custom ? 1 : 0, MinWidth = 260 };
            var templateNode = actor["input_template"] ?? actor["input"];
            var template = new TextBox
            {
                Text = templateNode is JsonObject or JsonArray ? templateNode.ToJsonString(Indented) : Text.PyStr(templateNode),
                AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, MinHeight = 90, MaxHeight = 240, FontFamily = new FontFamily("Consolas"), MinWidth = 320,
            };
            var row = new ActorRow(actor, enabled, label, id, count, mode, template);
            rows.Add(row);

            var templateBox = Ui.Labeled("Entrada do actor (modelo JSON)", template,
                "O que o actor recebe. Troque os campos pelos do actor (na Apify Store, aba Input › JSON). Marcadores: {{keyword}}, {{location}}, {{country_code}}, {{city}}, {{work_modality}}, {{count_number}} (número), {{count}}, {{keywords}}, {{locations}}, {{max_age_days}}.");
            void Sync() => templateBox.IsVisible = mode.SelectedIndex == 1;
            mode.SelectionChanged += (_, _) => Sync();
            Sync();
            foreach (var control in new Control[] { enabled, label, id, count, mode, template }) Ui.OnEdited(control, Changed);

            var up = new Button { Content = "▲", Classes = { "quiet" } };
            var down = new Button { Content = "▼", Classes = { "quiet" } };
            var remove = new Button { Content = "Remover", Classes = { "quiet" } };
            var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            tools.Children.Add(up); tools.Children.Add(down); tools.Children.Add(remove);
            var header = new DockPanel();
            DockPanel.SetDock(tools, Dock.Right);
            header.Children.Add(tools);
            var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            title.Children.Add(enabled); title.Children.Add(label);
            header.Children.Add(title);

            var details = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            details.Children.Add(Ui.Labeled("ID do actor", id));
            details.Children.Add(Ui.Labeled("Vagas", count));
            var card = new StackPanel { Spacing = 6 };
            card.Children.Add(header); card.Children.Add(details); card.Children.Add(Ui.Labeled("Modo", mode)); card.Children.Add(templateBox);
            var view = Ui.Card(card);
            row.View = view;
            list.Children.Add(view);

            void Move(int delta)
            {
                var from = rows.IndexOf(row);
                var to = from + delta;
                if (to < 0 || to >= rows.Count) return;
                (rows[from], rows[to]) = (rows[to], rows[from]);
                list.Children.Move(from, to);
                Changed();
            }
            up.Click += (_, _) => Move(-1);
            down.Click += (_, _) => Move(1);
            remove.Click += (_, _) => { rows.Remove(row); list.Children.Remove(view); ShowEmpty(); Changed(); };
            ShowEmpty();
        }

        var container = new StackPanel { Spacing = 8 };
        if (parsed is null)
        {
            container.Children.Add(new TextBlock { Text = "A lista salva não é um JSON de actors válido; os actors padrão aparecem no lugar. Salvar troca a lista pela mostrada aqui.", Classes = { "muted" }, TextWrapping = TextWrapping.Wrap });
            parsed = ApifyActors.Defaults();
        }
        foreach (var actor in parsed) AddRow(actor);
        container.Children.Add(empty);
        container.Children.Add(list);

        var presets = ApifyActors.Presets();
        var choice = new ComboBox { ItemsSource = presets.Select(p => p.Label).ToList(), SelectedIndex = 0, MinWidth = 260 };
        var add = new Button { Content = "Adicionar actor" };
        add.Click += (_, _) => { AddRow(presets[Math.Max(0, choice.SelectedIndex)].Create()); Changed(); };
        var addBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        addBar.Children.Add(choice); addBar.Children.Add(add);
        container.Children.Add(Ui.Labeled("Adicionar", addBar));

        entry = new Entry(field, () => ApifyActors.Merge(rows.Select(r => r.Current())), _ => { });
        state.Entries.Add(entry);
        return container;
    }

    private readonly Dictionary<Entry, Action> _refreshers = [];
    private readonly Dictionary<Entry, Action> _secretViews = []; // atualiza o selo de cada chave (depois de digitar, de trocar o provedor e de salvar)
    private Func<string>? _providerRead;
    private readonly Dictionary<string, SelectableTextBlock> _filterTexts = [];
    private readonly Dictionary<string, Button> _filterButtons = [];
    private readonly HashSet<string> _generating = []; // filtros sendo gerados agora; sobrevive à reconstrução das abas (sair e voltar da tela)

    /// <summary>
    /// "Gerar com IA": salva as edições não salvas da aba (menos segredos) e substitui só o filtro deste campo. A geração roda fora da tela:
    /// sair de Configurações não a interrompe, e ao voltar o botão novo já aparece "Gerando…" e recebe o resultado quando ela termina.
    /// </summary>
    private Control BuildFilterAction(TabState state, SettingField field, IReadOnlyDictionary<string, string> values)
    {
        var slot = field.Key == LinkedInFilters.MainKey ? "main" : "secondary";
        var label = values.TryGetValue(field.Key, out var current) && current.Trim().Length > 0 ? "Gerar de novo com IA" : "Gerar com IA";
        var button = Ui.Button(label, () => { });
        button.HorizontalAlignment = HorizontalAlignment.Left;
        _filterButtons[field.Key] = button;
        if (_generating.Contains(field.Key)) { button.IsEnabled = false; button.Content = "Gerando…"; }
        button.Click += async (_, _) =>
        {
            if (!_generating.Add(field.Key)) return; // já tem uma geração deste filtro em andamento
            var changed = state.Entries.Where(e => e.Dirty && e.Field.Kind != FieldKind.Secret).ToList();
            var form = changed.ToDictionary(e => e.Field.Key, e => e.Read());
            var idleLabel = label;
            button.IsEnabled = false; button.Content = "Gerando…";
            var done = false;
            try
            {
                var filter = await Task.Run(() => Program.Engines.Filters.GenerateAndSaveAsync(form, slot));
                foreach (var entry in changed) entry.Baseline = entry.Read();
                // As abas podem ter sido reconstruídas enquanto a IA trabalhava: o resultado vai para o texto que está na tela agora.
                if (_filterTexts.TryGetValue(field.Key, out var shown))
                    shown.Text = SettingsLayout.Display(field, new Dictionary<string, string> { [field.Key] = PyJson.Serialize(filter) });
                done = true;
                notify($"Filtro {(slot == "main" ? "principal" : "secundário")} gerado e salvo.", false);
            }
            catch (ActionException ex) { notify(ex.Message, true); }
            catch (Exception ex) { notify($"Não foi possível gerar o filtro: {ex.Message}", true); }
            finally
            {
                _generating.Remove(field.Key);
                if (_filterButtons.TryGetValue(field.Key, out var visible)) { visible.IsEnabled = true; visible.Content = done ? "Gerar de novo com IA" : idleLabel; }
                Refresh(state);
            }
        };
        return button;
    }

    private void Attach(Control control, Entry entry) => Ui.OnEdited(control, () => { if (_refreshers.TryGetValue(entry, out var refresh)) refresh(); });

    private void Refresh(TabState state)
    {
        foreach (var entry in state.Entries)
        {
            _refreshers[entry] = () => Refresh(state);
            if (_secretViews.TryGetValue(entry, out var updateBadge)) updateBadge();
        }
        var dirty = state.Entries.Any(e => e.Dirty);
        state.State.Text = dirty ? "Alterações não salvas" : "";
        state.Save.IsEnabled = dirty;
        state.Item.Header = state.Tab.Label + (dirty ? " •" : "");
    }

    private async Task SaveAsync(TabState state)
    {
        var changed = state.Entries.Where(e => e.Dirty).ToList();
        if (changed.Count == 0) return;
        var data = changed.ToDictionary(e => e.Field.Key, e => e.Read());
        state.Save.IsEnabled = false;
        try
        {
            var notice = await Task.Run(() => new SettingsActions(db).Save(data));
            try { Program.Engines.Ai.ResetProviderCache(); } catch (Exception) { } // chave, ordem ou modelo novos valem na próxima chamada
            foreach (var entry in changed)
            {
                if (entry.Field.Kind == FieldKind.Secret) { entry.Reset(""); continue; }
                entry.Baseline = entry.Read();
            }
            notify(notice, false);
        }
        catch (ActionException ex) { notify(ex.Message, true); }
        catch (Exception ex) { notify($"Não foi possível salvar: {ex.Message}", true); }
        Refresh(state);
    }

    private Control BuildExtension()
    {
        var actions = new ExtensionTokenActions(db);
        var panel = new StackPanel { Spacing = 6 };
        var status = new TextBlock { Opacity = 0.7 };
        var token = new SelectableTextBlock { FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap, IsVisible = false };
        void ShowStatus()
        {
            var (configured, created) = actions.Status();
            status.Text = configured ? $"Token configurado (criado em {Format.Date(created, true)})." : "Nenhum token gerado.";
        }
        ShowStatus();
        var generate = Ui.Button("Gerar novo token", () => { });
        generate.Click += async (_, _) =>
        {
            var value = await Task.Run(actions.Issue);
            token.Text = value; token.IsVisible = true; ShowStatus();
            notify("Token gerado. Copie agora: ele não será exibido de novo.", false);
        };
        var revoke = Ui.Button("Revogar", () => { });
        revoke.Click += async (_, _) => { await Task.Run(actions.Revoke); token.IsVisible = false; ShowStatus(); notify("Token revogado.", false); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(generate); buttons.Children.Add(revoke);
        panel.Children.Add(ExtensionInstallPanel.Build(notify));
        // O caminho de antes, para quando o "Conectar ao Odradek" da extensão não servir.
        var manual = new StackPanel { Spacing = 6 };
        manual.Children.Add(Ui.Labeled("URL do painel (“Backend URL” na extensão)",new SelectableTextBlock { Text = "http://127.0.0.1:8765" }));
        manual.Children.Add(status);
        manual.Children.Add(buttons);
        manual.Children.Add(token);
        panel.Children.Add(new Expander { Header = ManualPairingHeader, Content = manual, HorizontalAlignment = HorizontalAlignment.Stretch });

        // O Qpid (assistente do desktop) usa as rotas /api/qpid/* com um token próprio, guardado no Cofre do Windows: aqui só se copia para colar lá.
        var qpid = new StackPanel { Spacing = 6, Margin = new Thickness(0, 12, 0, 0) };
        qpid.Children.Add(Ui.WithHelp(new TextBlock { Text = "Token do Qpid", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
            "No Qpid, abra Integrações › Odradek, cole o token e salve. O Qpid se conecta em http://127.0.0.1:8765 com o Odradek aberto."));
        var copyQpid = Ui.Button("Copiar token do Qpid", () => { });
        copyQpid.HorizontalAlignment = HorizontalAlignment.Left;
        copyQpid.Click += async (_, _) =>
        {
            try
            {
                var value = await Task.Run(() => Program.QpidApiToken);
                if (TopLevel.GetTopLevel(copyQpid)?.Clipboard is not { } clipboard) { notify("Não foi possível acessar a área de transferência.", true); return; }
                await clipboard.SetTextAsync(value);
                notify("Token do Qpid copiado. Cole em Integrações › Odradek no Qpid.", false);
            }
            catch (Exception ex) { notify($"Não foi possível obter o token do Qpid: {ex.Message}", true); }
        };
        qpid.Children.Add(copyQpid);
        panel.Children.Add(qpid);
        ExtensionCard = panel;
        return panel;
    }

    public const string ManualPairingHeader = "Conectar manualmente (token)";

    /// <summary>O cartão da extensão da última montagem das abas, para a tela rolar até ele.</summary>
    public Control? ExtensionCard { get; private set; }
}
