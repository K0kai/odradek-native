using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Odradek.Core.Actions;
using Odradek.Core.Engines;

namespace Odradek.App;

/// <summary>Prévia editável do currículo para uma vaga: gera (ou abre o já gerado), mostra o que conferir e salva o PDF.</summary>
internal sealed class TailoredResumeWindow : Window
{
    private readonly long _jobId;
    private readonly Action<string, bool> _notify;
    private readonly TextBox _body = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _notes = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ScrollViewer _notesScroll;
    private readonly Button _generate = new() { Content = "Gerar de novo" };
    private readonly Button _save = new() { Content = "Salvar PDF…", Classes = { "primary" } };
    private bool _edited, _confirming; // há texto seu, que "Gerar de novo" apagaria
    private string _stored = ""; // texto gravado: só o que foi editado é regravado

    public TailoredResumeWindow(long jobId, string jobTitle, Action<string, bool> notify)
    {
        _jobId = jobId;
        _notify = notify;
        Title = $"Odradek: currículo para {jobTitle}";
        Width = 760;
        Height = 780;
        MinWidth = 520;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _notesScroll = new ScrollViewer { Content = _notes, MaxHeight = 130, IsVisible = false };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(_generate);
        buttons.Children.Add(_save);

        var hint = new TextBlock { Text = "Revise antes de salvar: a redação é da IA.", TextWrapping = TextWrapping.Wrap };
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), Margin = new Thickness(16), RowSpacing = 10 };
        Control[] rows = [hint, _notesScroll, _body, buttons];
        for (var i = 0; i < rows.Length; i++) { Grid.SetRow(rows[i], i); root.Children.Add(rows[i]); }
        Content = root;

        _generate.Click += async (_, _) =>
        {
            if ((_edited || (_body.Text ?? "") != _stored) && !_confirming) { _confirming = true; _generate.Content = "Apagar edições e gerar?"; return; }
            _confirming = false;
            await GenerateAsync();
        };
        _save.Click += async (_, _) => await SavePdfAsync();
        Opened += async (_, _) => await LoadAsync();
        Closing += (_, _) => Persist();
    }

    private async Task LoadAsync()
    {
        try
        {
            if (await Task.Run(() => Program.Engines.Triage.LoadTailoredResume(_jobId)) is { } saved) { Present(saved); _edited = true; } // gravado antes: pode ter edições
            else await GenerateAsync();
        }
        catch (Exception ex) { _notify($"Não foi possível abrir o currículo: {ex.Message}", true); }
    }

    private void Present(TriageService.SavedResume resume)
    {
        _body.Text = _stored = resume.Body;
        _notesScroll.IsVisible = resume.Notes.Count > 0;
        _notes.Text = "Para conferir:\n" + string.Join('\n', resume.Notes.Select((note, i) => $"{i + 1}. {note}"));
    }

    private async Task GenerateAsync()
    {
        _generate.IsEnabled = _save.IsEnabled = _body.IsEnabled = false;
        _generate.Content = "Gerando…";
        try
        {
            Present(await Task.Run(() => Program.Engines.Triage.CreateTailoredResumeAsync(_jobId)));
            _edited = false;
        }
        catch (Exception ex)
        {
            _notesScroll.IsVisible = true;
            _notes.Text = $"Não foi possível gerar o currículo: {ex.Message}";
        }
        finally
        {
            _generate.Content = "Gerar de novo";
            _generate.IsEnabled = _body.IsEnabled = true;
            _save.IsEnabled = !string.IsNullOrWhiteSpace(_body.Text);
        }
    }

    private void Persist()
    {
        var text = _body.Text ?? "";
        if (text == _stored || string.IsNullOrWhiteSpace(text)) return;
        try { Program.Engines.Triage.SaveTailoredResume(_jobId, text); _stored = text; _edited = true; }
        catch (Exception ex) { _notify($"A edição do currículo não foi gravada: {ex.Message}", true); }
    }

    private async Task SavePdfAsync()
    {
        var text = _body.Text ?? "";
        if (string.IsNullOrWhiteSpace(text)) return;
        Persist();
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Salvar currículo", SuggestedFileName = $"resume-{_jobId}.pdf", DefaultExtension = "pdf",
                FileTypeChoices = [new FilePickerFileType("PDF") { Patterns = ["*.pdf"] }],
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            stream.SetLength(0);
            await stream.WriteAsync(LetterExport.ResumePdf(text));
            _notify($"Currículo salvo em {file.Name}.", false);
        }
        catch (Exception ex) { _notify($"Não foi possível salvar o PDF: {ex.Message}", true); }
    }
}
