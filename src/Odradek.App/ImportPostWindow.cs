using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Odradek.Core;
using Odradek.Core.Actions;
using Odradek.Core.Collector;
using Odradek.Core.Data;

namespace Odradek.App;

/// <summary>Cola o texto de um anúncio (post, mensagem), confere os campos lidos pela IA e grava a vaga. O envio continua no detalhe da vaga.</summary>
internal sealed class ImportPostWindow : Window
{
    private readonly TextBox _text = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, PlaceholderText = "Cole aqui o texto do anúncio" };
    private readonly TextBox _title = new() { PlaceholderText = "Título da vaga" };
    private readonly TextBox _company = new() { PlaceholderText = "Empresa (quem recebe o currículo)" };
    private readonly TextBox _location = new() { PlaceholderText = "Local ou modelo de trabalho" };
    private readonly ComboBox _language = new() { ItemsSource = new[] { "Português", "Inglês" }, SelectedIndex = 0 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _read = new() { Content = "Ler o anúncio" };
    private readonly Button _import = new() { Content = "Importar e gerar carta", Classes = { "primary" } };

    public ImportPostWindow(Database database, Action<long, bool> imported)
    {
        Title = "Odradek: importar post";
        Width = 640;
        Height = 720;
        MinWidth = 480;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var fields = new StackPanel { Spacing = 8 };
        foreach (Control field in new Control[] { _title, _company, _location, _language }) fields.Children.Add(field);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(_read);
        buttons.Children.Add(_import);
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto,Auto"), Margin = new Thickness(16), RowSpacing = 10 };
        Control[] rows = [_text, fields, _status, buttons];
        for (var i = 0; i < rows.Length; i++) { Grid.SetRow(rows[i], i); root.Children.Add(rows[i]); }
        Content = root;

        _text.TextChanged += (_, _) => ShowContacts();
        _read.Click += async (_, _) =>
        {
            var text = _text.Text ?? "";
            if (text.Trim().Length == 0) { _status.Text = "Cole o texto do anúncio."; return; }
            _read.IsEnabled = _import.IsEnabled = false; _read.Content = "Lendo…";
            try
            {
                var draft = await Task.Run(() => Program.Engines.Triage.ReadPostAsync(text));
                _title.Text = draft.Title; _company.Text = draft.Company; _location.Text = draft.Location;
                _language.SelectedIndex = draft.Language == "en" ? 1 : 0;
                ShowContacts();
            }
            catch (Exception ex) { _status.Text = $"A IA não leu o anúncio; preencha os campos à mão. {ex.Message}"; }
            finally { _read.IsEnabled = _import.IsEnabled = true; _read.Content = "Ler o anúncio"; }
        };
        _import.Click += async (_, _) =>
        {
            var text = _text.Text ?? "";
            var draft = new PostDraft(_title.Text ?? "", _company.Text ?? "", _location.Text ?? "", _language.SelectedIndex == 1 ? "en" : "pt");
            _import.IsEnabled = false;
            try
            {
                var (id, existing) = await Task.Run(() => PostImport.Save(database, text, draft));
                Close();
                imported(id, existing);
            }
            catch (ActionException ex) { _status.Text = ex.Message; _import.IsEnabled = true; }
            catch (Exception ex) { _status.Text = $"Não foi possível importar: {ex.Message}"; _import.IsEnabled = true; }
        };
    }

    private void ShowContacts()
    {
        var emails = Emails.Extract(_text.Text);
        _status.Text = (_text.Text ?? "").Trim().Length == 0 ? ""
            : emails.Count > 0 ? "E-mail detectado: " + string.Join(", ", emails.Take(3))
            : "Nenhum e-mail no texto: a vaga será gravada, mas não haverá envio por e-mail.";
    }
}
