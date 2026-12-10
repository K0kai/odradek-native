using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Odradek.Core.Data;

namespace Odradek.App;

/// <summary>
/// Detalhe de um item da fila de IA em blocos: resumo (assunto, situação, datas), decisão da IA, resultado, "Por que esta nota" e o histórico do
/// processamento numa linha do tempo recolhível. Substitui o texto corrido, que repetia o último passo três vezes e misturava tudo na mesma fonte.
/// </summary>
internal static class QueueDetailView
{
    private static readonly Regex Stamp = new(@"^(\d{2}:\d{2}:\d{2}) (.*)$", RegexOptions.Compiled);

    private static (string Background, string Foreground) StatusStyle(string status) => status switch
    {
        "succeeded" => ("SuccessSoft", "Success"),
        "failed" => ("DangerSoft", "Danger"),
        "running" => ("AccentSoft", "Accent"),
        "pending" or "retry_wait" => ("WarningSoft", "Warning"),
        _ => ("NeutralSoft", "Muted"),
    };

    /// <summary>
    /// Separa o andamento em passos: cada linha que começa com a hora abre um passo; as que não começam (mensagens de várias linhas) continuam o anterior.
    /// </summary>
    internal static IReadOnlyList<(string Time, string Message)> ParseSteps(string progress)
    {
        var steps = new List<(string Time, string Message)>();
        foreach (var raw in progress.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;
            var match = Stamp.Match(line);
            if (match.Success) steps.Add((match.Groups[1].Value, match.Groups[2].Value.Trim()));
            else if (steps.Count > 0) steps[^1] = (steps[^1].Time, steps[^1].Message + "\n" + line.Trim());
            else steps.Add(("", line.Trim()));
        }
        return steps;
    }

    private static readonly Regex ChainFailure = new(
        @"^(?<lead>(?:retry em ~\d+s|falhou): )?(?:Ai\w+Error: )?(?<head>IA indisponível: nenhum modelo respondeu) \((?<list>.*)$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>
    /// "IA indisponível: nenhum modelo respondeu (modelo: motivo; modelo: motivo)" em título e uma linha por modelo tentado. O nome do modelo vai até o
    /// primeiro ": " (um ":free" no fim do nome não tem espaço); o motivo é o resto. Texto que não segue esse formato volta como está.
    /// </summary>
    internal static bool TryParseChainFailure(string message, out string title, out IReadOnlyList<(string Model, string Reason)> tried, out bool cut)
    {
        title = ""; tried = []; cut = false;
        var match = ChainFailure.Match(message);
        if (!match.Success) return false;
        var list = match.Groups["list"].Value.TrimEnd();
        if (list.EndsWith(").", StringComparison.Ordinal)) list = list[..^2];
        else cut = true; // o texto antigo foi cortado em 180 caracteres: a lista acaba no meio
        var items = new List<(string, string)>();
        foreach (var part in list.Split("; ", StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = part.IndexOf(": ", StringComparison.Ordinal);
            items.Add(colon > 0 ? (part[..colon].Trim(), part[(colon + 2)..].Trim()) : (part.Trim(), ""));
        }
        if (items.Count == 0) return false;
        title = (match.Groups["lead"].Success ? match.Groups["lead"].Value.TrimEnd(' ', ':').Replace("retry em", "Nova tentativa em").Replace("falhou", "Falhou") + " · " : "") + match.Groups["head"].Value;
        tried = items;
        return true;
    }

    private static Control Message(string message)
    {
        if (!TryParseChainFailure(message, out var title, out var tried, out var cut))
            return AssessmentView.Text(message, 13, message.StartsWith("Decisão:", StringComparison.Ordinal) ? FontWeight.SemiBold : null);
        var box = new StackPanel { Spacing = 4 };
        title = Regex.Replace(title, @"Nova tentativa em ~(\d+)s", m => "Nova tentativa em " + Format.WaitText(int.Parse(m.Groups[1].Value)));
        box.Children.Add(AssessmentView.Text(title, 13, FontWeight.SemiBold));
        box.Children.Add(AssessmentView.Text(tried.Count == 1 ? "O modelo não respondeu." : $"Os {tried.Count} modelos tentados não responderam. O app tenta de novo sozinho.", 12.5, foreground: "Muted"));
        foreach (var (model, rawReason) in tried)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10, Margin = new Thickness(10, 0, 0, 0) };
            row.Children.Add(AssessmentView.Text(model, 12.5, wrap: false));
            var reason = rawReason.Length > 0 ? Format.ProviderReason(rawReason) : "";
            var why = AssessmentView.Text(reason.Length > 0 ? reason : "—", 12.5, foreground: reason.StartsWith("pulado", StringComparison.Ordinal) ? "Muted" : rawReason.Contains("429") ? "Warning" : "Danger");
            Grid.SetColumn(why, 1);
            row.Children.Add(why);
            box.Children.Add(row);
        }
        if (cut) box.Children.Add(AssessmentView.Text("… (registro antigo, cortado: faltam os últimos modelos)", 12, foreground: "Muted"));
        return box;
    }

    private static Control Fact(string label, string value)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("130,*") };
        grid.Children.Add(AssessmentView.Text(label, 12, foreground: "Muted"));
        var text = AssessmentView.Text(value, 13);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    private static Control Box(Control content) => new Border { Classes = { "notice" }, Padding = new Thickness(12, 10), Child = content };

    private static Control Summary(QueueItem item, string subject, string place, string statusLabel, IReadOnlyList<(string Label, string Value)> facts)
    {
        var box = new StackPanel { Spacing = 8 };
        box.Children.Add(AssessmentView.Text(subject, 15, FontWeight.SemiBold));
        if (place.Length > 0) box.Children.Add(AssessmentView.Text(place, 12.5, foreground: "Muted"));
        var (background, foreground) = StatusStyle(item.Status);
        var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        badges.Children.Add(AssessmentView.Badge(statusLabel, background, foreground));
        badges.Children.Add(AssessmentView.Badge($"tentativa {item.Attempts} de {item.MaxAttempts}", "NeutralSoft", "Muted"));
        box.Children.Add(badges);
        foreach (var (label, value) in facts) box.Children.Add(Fact(label, value));
        return Box(box);
    }

    private static Control Decision(QueueDecision d)
    {
        var box = new StackPanel { Spacing = 8 };
        box.Children.Add(AssessmentView.Text("Decisão da IA", 15, FontWeight.SemiBold, wrap: false));
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        head.Children.Add(d.Approved ? AssessmentView.Badge("Aprovada", "SuccessSoft", "Success") : AssessmentView.Badge("Descartada", "DangerSoft", "Danger"));
        if (d.Score is { } score) head.Children.Add(AssessmentView.Text($"{score}/100", 15, FontWeight.SemiBold, wrap: false));
        box.Children.Add(head);
        var source = string.Join(" · ", new[]
        {
            d.Model.Length > 0 ? (d.Provider.Length > 0 ? d.Provider + "/" : "") + d.Model : "",
            d.DecidedAt.Length > 0 ? "decidido " + Format.Date(d.DecidedAt, true) : "",
        }.Where(s => s.Length > 0));
        if (source.Length > 0) box.Children.Add(AssessmentView.Text(source, 12, foreground: "Muted"));
        if (d.Reason.Length > 0)
        {
            box.Children.Add(AssessmentView.Text("RACIOCÍNIO DA IA", 10, FontWeight.SemiBold, "Muted"));
            box.Children.Add(AssessmentView.Text(d.Reason, 13));
        }
        return Box(box);
    }

    private static Control History(IReadOnlyList<(string Time, string Message)> steps, bool partial, bool expanded)
    {
        var list = new StackPanel { Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
        foreach (var (time, message) in steps)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("64,*") };
            grid.Children.Add(AssessmentView.Text(time, 12, foreground: "Muted", wrap: false));
            var text = Message(message);
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            list.Children.Add(grid);
        }
        var title = $"Histórico do processamento · {steps.Count} {(steps.Count == 1 ? "etapa" : "etapas")}" + (partial ? " (parcial)" : "");
        return new Expander
        {
            Header = AssessmentView.Text(title, 15, FontWeight.SemiBold, wrap: false),
            Content = list,
            IsExpanded = expanded,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
    }

    /// <summary>
    /// Os blocos do detalhe, na ordem em que se lê. <paramref name="progress"/> já vem com a hora de Brasília; <paramref name="audit"/> é o checklist da
    /// decisão (nulo enquanto carrega ou quando não há).
    /// </summary>
    public static IEnumerable<Control> Build(QueueItem item, string subject, string place, string statusLabel, IReadOnlyList<(string Label, string Value)> facts,
        string progress, bool progressPartial, Assessment? audit, bool auditPending)
    {
        yield return Summary(item, subject, place, statusLabel, facts);
        if (item.Decision is { } decision) yield return Decision(decision);
        if (item.Outcome.Length > 0)
        {
            var (background, foreground) = StatusStyle(item.Status);
            yield return AssessmentView.Callout("Resultado", foreground, item.Outcome, background);
        }
        if (audit is not null) yield return AssessmentView.Build(audit);
        else if (item.Decision is not null && !auditPending)
            yield return AssessmentView.Text("Sem checklist detalhado para esta decisão.", 12.5, foreground: "Muted");

        var steps = ParseSteps(progress.Length > 0 ? progress : item.LastStep);
        // Com a decisão tomada o que importa é ela e o checklist: o histórico fica recolhido. Em andamento ou com falha, fica aberto.
        if (steps.Count > 0) yield return History(steps, progressPartial, expanded: item.Decision is null);
    }
}
