using System.Text.RegularExpressions;

namespace Odradek.Core.Apply;

/// <summary>Um passo de uma tentativa: o que a IA viu na página e o que aconteceu nele.</summary>
public sealed record ApplyLogStep(int Number, string Time, string PageKind, string Notes, IReadOnlyList<ApplyLogLine> Lines);

/// <summary>Uma linha do histórico com o horário.</summary>
public sealed record ApplyLogLine(string Time, string Text);

/// <summary>Uma tentativa: o que veio antes do primeiro passo (abrir a vaga, login), os passos e como terminou.</summary>
public sealed record ApplyLogAttempt(int Number, string Time, IReadOnlyList<ApplyLogLine> Setup, IReadOnlyList<ApplyLogStep> Steps, ApplyLogLine? Outcome,
    IReadOnlyList<ApplyLogLine> After)
{
    /// <summary>"Passo 5 · formulário" do último passo (vazio se nenhum passo começou).</summary>
    public string CurrentStep => Steps.Count == 0 ? "" : $"passo {Steps[^1].Number} · {ApplyLog.PageKindLabel(Steps[^1].PageKind)}";
}

/// <summary>
/// Lê o histórico de uma candidatura (as linhas "HH:mm:ss texto" que o executor grava) e o organiza por tentativa e passo.
/// As linhas seguem o formato do próprio <see cref="ApplyAgent"/> e do <see cref="ApplyRunner"/>; o que não se encaixa fica no passo corrente.
/// </summary>
public static partial class ApplyLog
{
    [GeneratedRegex(@"^(\d{2}:\d{2}:\d{2}) (.*)$")]
    private static partial Regex Line();

    [GeneratedRegex(@"^Tentativa (\d+)")]
    private static partial Regex AttemptStart();

    [GeneratedRegex(@"^Passo (\d+) \(([a-z_]+)\):\s*(.*)$")]
    private static partial Regex StepStart();

    private static readonly string[] OutcomeStates =
    [
        ApplyStates.Submitted, ApplyStates.Manual, ApplyStates.NeedsLogin, ApplyStates.Question, ApplyStates.AwaitingApproval, ApplyStates.Stalled,
        ApplyStates.Failed, ApplyStates.Cancelled,
    ];

    public static string PageKindLabel(string kind) => kind switch
    {
        "posting" => "página da vaga",
        "form" => "formulário",
        "review" => "revisão antes do envio",
        "login" => "login",
        "captcha" => "captcha",
        "confirmation" => "confirmação",
        "no_online_apply" => "sem candidatura online",
        "closed" => "vaga encerrada",
        "error" => "erro na página",
        _ => "outra página",
    };

    /// <summary>A linha encerra a tentativa? ("Enviada: …", "Aplicar manualmente: …", "Erro: …").</summary>
    public static bool IsOutcome(string text) =>
        text.StartsWith("Erro:", StringComparison.Ordinal) || OutcomeStates.Any(state => text.StartsWith(ApplyStates.Label(state) + ":", StringComparison.Ordinal));

    /// <summary>As tentativas na ordem em que aconteceram.</summary>
    public static List<ApplyLogAttempt> Parse(string log)
    {
        var attempts = new List<(int Number, string Time, List<ApplyLogLine> Setup, List<(int N, string T, string Kind, string Notes, List<ApplyLogLine> Lines)> Steps, ApplyLogLine? Outcome, List<ApplyLogLine> After)>();
        foreach (var raw in (log ?? "").Split('\n'))
        {
            var match = Line().Match(raw.TrimEnd('\r'));
            if (!match.Success) continue;
            var (time, text) = (match.Groups[1].Value, match.Groups[2].Value);
            if (AttemptStart().Match(text) is { Success: true } start)
            {
                attempts.Add((int.Parse(start.Groups[1].Value), time, [], [], null, []));
                continue;
            }
            if (attempts.Count == 0) attempts.Add((1, time, [], [], null, [])); // histórico de antes deste formato
            var current = attempts[^1];
            if (current.Outcome is not null)
            {
                current.After.Add(new ApplyLogLine(time, text)); // "sessão recebida; recomeçando" e afins, entre uma tentativa e a próxima
                continue;
            }
            if (StepStart().Match(text) is { Success: true } step)
            {
                current.Steps.Add((int.Parse(step.Groups[1].Value), time, step.Groups[2].Value, step.Groups[3].Value, []));
                continue;
            }
            if (IsOutcome(text))
            {
                attempts[^1] = current with { Outcome = new ApplyLogLine(time, text) };
                continue;
            }
            if (current.Steps.Count == 0) current.Setup.Add(new ApplyLogLine(time, text));
            else current.Steps[^1].Lines.Add(new ApplyLogLine(time, text));
        }
        return attempts.Select(a => new ApplyLogAttempt(a.Number, a.Time, a.Setup,
            a.Steps.Select(s => new ApplyLogStep(s.N, s.T, s.Kind, s.Notes, s.Lines)).ToList(), a.Outcome, a.After)).ToList();
    }
}
