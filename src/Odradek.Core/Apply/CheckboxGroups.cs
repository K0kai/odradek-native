using System.Text.RegularExpressions;

namespace Odradek.Core.Apply;

/// <summary>
/// Caixas de marcar que são as opções de uma mesma pergunta ("2. Você já trabalhou aqui? * — Sim" e "… — Não", como o Gupy desenha):
/// sozinhas, cada uma vira uma pergunta solta, a resposta "Não" à caixa "Sim" não muda nada e a caixa "Não" nunca é marcada. Juntas
/// elas viram uma escolha única (o id começa com <see cref="Prefix"/>), e a opção escolhida vira "marcar a caixa dela".
/// Funciona com o rótulo que o snapshot.js monta ("pergunta — opção"), seja qual for o HTML do site.
/// </summary>
public static partial class CheckboxGroups
{
    public const string Prefix = "grp:";
    /// <summary>Tipo da pergunta de múltipla escolha montada com as caixas.</summary>
    public const string Multi = "checkboxes";
    public const string Separator = "; ";

    [GeneratedRegex(@"\s*(?:;|\n|\||,(?=\s*\p{Lu}))\s*")]
    private static partial Regex Parts();

    /// <summary>As opções de uma resposta de múltipla escolha ("Remota; Híbrida"), como estão na lista; vazio se nenhuma bate.</summary>
    public static List<string> Picked(IReadOnlyList<string> options, string answer)
    {
        // A opção pode ter os próprios separadores ("EU | Milan", "US | SF, NYC and Boston"): a escrita igual vale antes de partir o texto.
        string? Same(string text) => options.FirstOrDefault(o => ActionValidator.Fold(o) == ActionValidator.Fold(text));
        if (Same(answer) is { } whole) return [whole];
        return answer.Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SelectMany(piece => Same(piece) is { } exact
                ? [exact]
                : Parts().Split(piece).Select(p => p.Trim()).Where(p => p.Length > 0)
                    .Select(p => ActionValidator.PickOption(options, p)).OfType<string>())
            .Distinct().ToList();
    }

    [GeneratedRegex(@"\*\s*$")]
    private static partial Regex Starred();

    public sealed record Group(string Question, IReadOnlyList<(PageElement Box, string Option)> Boxes)
    {
        public string Id => Prefix + Boxes[0].Box.Id;
        public bool Required => Starred().IsMatch(Question);
        public bool AnyChecked => Boxes.Any(b => b.Box.Checked);

        /// <summary>Sim/Não (e Yes/No) é escolha única; as outras caixas são múltipla escolha (Remota, Presencial, Híbrida).</summary>
        public bool Single => Boxes.All(b => ActionValidator.Fold(b.Option) is "sim" or "nao" or "yes" or "no");

        public PageElement AsChoice()
        {
            var chosen = Boxes.Where(b => b.Box.Checked).Select(b => b.Option).ToList();
            var kind = Single ? "radio" : Multi;
            return new PageElement(Id, kind, Question, kind, Required, Single ? (chosen.Count == 1 ? chosen[0] : "") : string.Join(Separator, chosen),
                Boxes.Select(b => b.Option).ToList(), Boxes.Select(b => b.Box.Error).FirstOrDefault(e => e.Length > 0) ?? "");
        }
    }

    /// <summary>As perguntas com duas ou mais caixas na página.</summary>
    public static List<Group> Find(PageSnapshot page) =>
        page.Elements
            .Where(e => e.Kind == "checkbox" && !e.Disabled && e.Label.Contains('—'))
            .Select(e => (Box: e, Question: e.Label[..e.Label.LastIndexOf('—')].Trim(), Option: e.Label[(e.Label.LastIndexOf('—') + 1)..].Trim()))
            .Where(x => x.Question.Length > 0 && x.Option.Length > 0)
            .GroupBy(x => x.Question, StringComparer.Ordinal)
            .Where(g => g.Count() >= 2)
            .Select(g => new Group(g.Key, g.Select(x => (x.Box, x.Option)).ToList()))
            .ToList();

    /// <summary>
    /// Troca, na lista de perguntas, as caixas de cada grupo pela escolha única do grupo; acrescenta o grupo obrigatório sem nada marcado
    /// (as caixas dele não são obrigatórias uma a uma, e a IA costuma citar só uma delas).
    /// </summary>
    public static void Collapse(List<PageElement> toAnswer, IReadOnlyList<Group> groups)
    {
        foreach (var group in groups)
        {
            var ids = group.Boxes.Select(b => b.Box.Id).ToHashSet(StringComparer.Ordinal);
            var cited = toAnswer.RemoveAll(e => ids.Contains(e.Id)) > 0;
            if ((cited && !(group.AnyChecked && group.Boxes.All(b => b.Box.Error.Length == 0))) || group.Required && !group.AnyChecked)
                if (!toAnswer.Any(e => e.Id == group.Id)) toAnswer.Add(group.AsChoice());
        }
    }

    /// <summary>
    /// A escolha feita no grupo vira marcar as caixas escolhidas e desmarcar as outras que estiverem marcadas. Vazio quando a página já
    /// está assim ou nenhuma opção bate.
    /// </summary>
    public static List<ApplyAction> ToChecks(ApplyAction choose, IReadOnlyList<Group> groups)
    {
        if (groups.FirstOrDefault(g => g.Id == choose.Id) is not { } group) return [];
        var options = group.Boxes.Select(b => b.Option).ToList();
        var wanted = group.Single
            ? (ActionValidator.PickOption(options, choose.Value) is { } one ? [one] : [])
            : Picked(options, choose.Value);
        if (wanted.Count == 0) return [];
        var actions = new List<ApplyAction>();
        foreach (var (box, option) in group.Boxes)
        {
            var want = wanted.Contains(option);
            if (want && !box.Checked) actions.Add(new ApplyAction("check", box.Id, "", choose.Source, box.Label));
            else if (!want && box.Checked) actions.Add(new ApplyAction("uncheck", box.Id, "", choose.Source, box.Label));
        }
        // Desmarca antes de marcar: numa caixa que age como rádio, marcar primeiro e desmarcar depois apagaria a escolha.
        return actions.OrderBy(a => a.Op == "check").ToList();
    }
}
