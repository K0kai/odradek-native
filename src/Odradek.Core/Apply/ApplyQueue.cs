using Odradek.Core.Data;

namespace Odradek.Core.Apply;

/// <summary>As divisões da aba Candidaturas: primeiro o que depende de você (os quatro primeiros), depois o resto.</summary>
public enum ApplyGroup { Answer, Approve, SignIn, Finish, Queued, Sent, Closed }

/// <summary>Em que divisão cada candidatura aparece e por que uma "Na fila" ainda não começou.</summary>
public static class ApplyQueue
{
    public static bool NeedsUser(ApplyGroup group) => group is ApplyGroup.Answer or ApplyGroup.Approve or ApplyGroup.SignIn or ApplyGroup.Finish;

    /// <summary>A ordem da lista: o que depende de você, depois a fila, depois o que já terminou.</summary>
    public static int Rank(ApplyGroup group) => NeedsUser(group) ? 0 : group == ApplyGroup.Queued ? 1 : 2;

    public static Dictionary<long, ApplyGroup> Groups(IReadOnlyList<ApplyRun> runs)
    {
        var latest = runs.GroupBy(r => r.JobId).ToDictionary(g => g.Key, g => g.Max(r => r.Id));
        return runs.ToDictionary(r => r.Id, r => GroupOf(r, superseded: r.Id != latest[r.JobId]));
    }

    /// <param name="superseded">Há uma execução mais nova da mesma vaga: o que esta pedia não vale mais.</param>
    public static ApplyGroup GroupOf(ApplyRun run, bool superseded = false)
    {
        if (run.State == ApplyStates.Submitted) return ApplyGroup.Sent;
        if (superseded) return ApplyGroup.Closed;
        if (run.JobStatus == "applied") return ApplyGroup.Sent; // você terminou à mão: não há mais o que fazer
        return run.State switch
        {
            ApplyStates.Question => ApplyGroup.Answer,
            ApplyStates.ConfirmSubmit or ApplyStates.AwaitingApproval => ApplyGroup.Approve,
            ApplyStates.NeedsLogin or ApplyStates.NeedsCaptcha => ApplyGroup.SignIn,
            ApplyStates.Stalled or ApplyStates.Manual or ApplyStates.Failed => run.JobStatus == "ignored" ? ApplyGroup.Closed : ApplyGroup.Finish,
            ApplyStates.Pending or ApplyStates.Running => ApplyGroup.Queued,
            _ => ApplyGroup.Closed,
        };
    }

    /// <summary>As situações do "Cancelar em lote" das candidaturas (as enviadas e as encerradas não entram).</summary>
    public static readonly (string Key, string Label)[] CancelOptions =
    [
        ("queued", "Na fila"), ("running", "Em andamento"), ("stopped", "Paradas por você"), ("answer", "Responder"), ("approve", "Aprovar"),
        ("signin", "Login ou captcha"), ("finish", "Terminar à mão"),
    ];

    /// <summary>A situação da candidatura para o cancelamento (vazio = não há o que cancelar).</summary>
    public static string CancelKey(ApplyRun run, ApplyGroup group) => group switch
    {
        ApplyGroup.Queued => run.State == ApplyStates.Running ? "running" : QueuePause.IsHeld(run.NextRunAt) ? "stopped" : "queued",
        ApplyGroup.Answer => "answer",
        ApplyGroup.Approve => "approve",
        ApplyGroup.SignIn => "signin",
        ApplyGroup.Finish => "finish",
        _ => "",
    };

    public static List<ApplyRun> Cancellable(IReadOnlyList<ApplyRun> runs, IReadOnlyCollection<string> situations)
    {
        var groups = Groups(runs);
        return runs.Where(r => situations.Contains(CancelKey(r, groups[r.Id]))).ToList();
    }

    /// <summary>Vazio quando não há o que esperar (é a vez dela) ou ela não está na fila. Os horários são locais.</summary>
    public static string WaitReason(ApplyRun run, IReadOnlyList<ApplyRun> runs, DateTime? lastSubmitted, int gapMinutes, DateTime utcNow, bool paused = false,
        bool released = false)
    {
        if (run.State != ApplyStates.Pending) return "";
        if (QueuePause.IsHeld(run.NextRunAt)) return "parada por você";
        if (paused && !released) return "fila parada por você";
        if (Clock.TryParse(run.NextRunAt, out var due) && due > utcNow) return $"começa {At(due, utcNow)}";
        // Um navegador só: a que está em andamento (inclusive esperando você com a página aberta) segura as outras.
        var busy = runs.FirstOrDefault(r => r.Id != run.Id
            && (r.State is ApplyStates.Running or ApplyStates.NeedsCaptcha or ApplyStates.ConfirmSubmit
                || r.State == ApplyStates.Question && ApplyRuntime.IsWaitingAnswers(r.Id)));
        if (busy is not null)
        {
            var waiting = busy.State == ApplyStates.ConfirmSubmit ? ", que aguarda a sua aprovação"
                : busy.State == ApplyStates.Question ? ", que aguarda a sua resposta" : "";
            return $"espera terminar \"{Text.Take(busy.Title.Length > 0 ? busy.Title : $"vaga #{busy.JobId}", 60)}\"{waiting}";
        }
        if (run.Priority == 0 && lastSubmitted is { } last && last.AddMinutes(gapMinutes) is var free && free > utcNow)
            return $"intervalo entre envios: começa {At(free, utcNow)}";
        return "";
    }

    private static string At(DateTime utc, DateTime utcNow)
    {
        var local = DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();
        return local.Date == DateTime.SpecifyKind(utcNow, DateTimeKind.Utc).ToLocalTime().Date ? $"às {local:HH:mm}" : $"em {local:dd/MM} às {local:HH:mm}";
    }
}
