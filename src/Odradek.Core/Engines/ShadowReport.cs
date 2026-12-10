using Dapper;
using Odradek.Core.Data;

namespace Odradek.Core.Engines;

/// <summary>Quanto um provedor de reserva concorda com o principal nas vagas que os dois avaliaram (a medição em sombra, <see cref="ShadowService"/>).</summary>
public sealed record ShadowStats(string Provider, int Jobs, int Answered, int Errors, int ReferenceApproved, int ReferenceDiscarded,
    double Agreement, int ApprovedKept, int FalseApprovals, double OffsetOnApproved, double OffsetOnDiscarded, double Separation, int ApprovedBelowFloor, double MeanSeconds,
    IReadOnlyList<ShadowCut> Cuts);

/// <summary>Com o corte de nota <paramref name="Cut"/>, quantas das aprovadas pelo principal e quantas das descartadas o provedor aprovaria.</summary>
public sealed record ShadowCut(int Cut, int ApprovedKept, int ReferenceApproved, int DiscardedPassed, int ReferenceDiscarded);

public static class ShadowReport
{
    private static readonly int[] Cuts = [50, 55, 60, 65, 70, 75];

    public static List<ShadowStats> Build(Database db, int floor = 40)
    {
        List<(string Provider, double Seconds, int? Score, int? Apply, int RefScore, int RefApply, string Error)> rows;
        using (var connection = db.Open())
            rows = connection.Query<(string, double, int?, int?, int, int, string)>(
                "SELECT provider, seconds, match_score, should_apply, reference_score, reference_apply, error FROM ai_shadow").ToList();
        return rows.GroupBy(r => r.Provider).OrderBy(g => g.Key).Select(group => Of(group.Key, group.ToList(), floor)).ToList();
    }

    private static ShadowStats Of(string provider, List<(string Provider, double Seconds, int? Score, int? Apply, int RefScore, int RefApply, string Error)> all, int floor)
    {
        var ok = all.Where(r => r.Score is not null && r.Error.Length == 0).ToList();
        var approved = ok.Where(r => r.RefApply == 1).ToList();
        var discarded = ok.Where(r => r.RefApply == 0).ToList();
        var agree = ok.Count(r => (r.Apply == 1) == (r.RefApply == 1));
        // Chance de uma vaga aprovada pelo principal ter nota maior que uma descartada (0,5 = não separa nada; 1 = separa tudo).
        var pairs = approved.SelectMany(a => discarded.Select(d => a.Score > d.Score ? 1.0 : a.Score == d.Score ? 0.5 : 0.0)).ToList();
        return new ShadowStats(provider, all.Count, ok.Count, all.Count - ok.Count, approved.Count, discarded.Count,
            ok.Count == 0 ? 0 : (double)agree / ok.Count,
            approved.Count(r => r.Apply == 1), discarded.Count(r => r.Apply == 1),
            approved.Count == 0 ? 0 : approved.Average(r => (double)(r.Score!.Value - r.RefScore)),
            discarded.Count == 0 ? 0 : discarded.Average(r => (double)(r.Score!.Value - r.RefScore)),
            pairs.Count == 0 ? 0 : pairs.Average(), approved.Count(r => r.Score < floor),
            ok.Count == 0 ? 0 : ok.Average(r => r.Seconds),
            Cuts.Select(cut => new ShadowCut(cut, approved.Count(r => r.Score >= cut), approved.Count, discarded.Count(r => r.Score >= cut), discarded.Count)).ToList());
    }

    /// <summary>Uma linha por provedor, para o registro de eventos.</summary>
    public static string Line(ShadowStats s) =>
        $"Sombra {s.Provider}: {s.Answered} vagas julgadas ({s.Errors} erros), concordância {s.Agreement:P0}, boas mantidas {s.ApprovedKept}/{s.ReferenceApproved}, " +
        $"aprovações a mais {s.FalseApprovals}/{s.ReferenceDiscarded}, nota {s.OffsetOnApproved:+0.0;-0.0} nas boas e {s.OffsetOnDiscarded:+0.0;-0.0} nas descartadas, " +
        $"separação {s.Separation:0.00}, boas com nota abaixo do piso {s.ApprovedBelowFloor}, {s.MeanSeconds:0}s por vaga";
}
