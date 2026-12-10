using Dapper;
using Odradek.Core.Data;

namespace Odradek.Core.Apply;

/// <summary>
/// Uma coisa que o agente fez e deu certo, descrita pelo que a página é e não por onde estava: site, tipo do controle, rótulo normalizado,
/// operação e de onde veio o valor. Nunca o id do elemento, a posição, o valor digitado nem o envio.
/// </summary>
/// <param name="Source"><c>fact:&lt;id&gt;</c>, <c>answer</c> (resposta do usuário ou do Assistente), <c>ask</c> (sempre vai para o usuário), <c>nav</c>, <c>consent</c>, <c>resume</c>, <c>cover_letter</c>.</param>
public sealed record RecipeObservation(string Domain, string Kind, string Label, string Op, string Source, string PageKind);

/// <summary>Uma receita gravada. Só vale (<see cref="Trusted"/>) depois de funcionar em vagas diferentes que chegaram à aprovação ou ao envio.</summary>
public sealed record Recipe(long Id, string Domain, string Kind, string Label, string Op, string Source, string PageKind, int Confirmations, int Failures, bool Active)
{
    public const int Needed = 2, MaxFailures = 3;
    public bool Trusted => Active && Confirmations >= Needed && Failures < MaxFailures;
}

/// <summary>
/// O livro de receitas: o sistema anota o que a IA decidiu e funcionou, por site e por campo, e propõe o mesmo numa página parecida.
/// Na versão atual só grava e compara (modo sombra): a proposta passa pelo mesmo <see cref="ActionValidator"/> da IA, mas nada é executado por ela.
/// </summary>
public sealed class ApplyRecipes(Database db)
{
    private sealed class Row
    {
        public long Id { get; set; }
        public string Domain { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Label { get; set; } = "";
        public string Op { get; set; } = "";
        public string Source { get; set; } = "";
        public string PageKind { get; set; } = "";
        public string JobIds { get; set; } = "";
        public long Confirmations { get; set; }
        public long Failures { get; set; }
        public long Active { get; set; }
        public Recipe ToRecipe() => new(Id, Domain, Kind, Label, Op, Source, PageKind, (int)Confirmations, (int)Failures, Active != 0);
    }

    private const string Columns = "id AS Id, domain AS Domain, kind AS Kind, label_key AS Label, op AS Op, source AS Source, page_kind AS PageKind, job_ids AS JobIds, confirmations AS Confirmations, failures AS Failures, active AS Active";
    private const string KeyWhere = "domain=@Domain AND kind=@Kind AND label_key=@Label AND op=@Op AND source=@Source";

    /// <summary>O rótulo como chave: sem acento, caixa, asterisco ou pontuação ("First name *" e "first name" são o mesmo campo).</summary>
    public static string LabelKey(string label) => Text.Take(ActionValidator.Fold(label), 120);

    /// <summary>
    /// O que vale anotar de uma ação executada, ou <c>null</c>. Salário, anos de experiência e autorização de trabalho só anotam que a
    /// pergunta vai para o usuário. Cliques só em botões de navegação; o envio nunca.
    /// </summary>
    public static RecipeObservation? Observe(ApplyAction action, PageElement? element, string url, string pageKind)
    {
        if (element is null || LabelKey(element.Label).Length == 0) return null;
        var label = LabelKey(element.Label);
        var domain = PageDetectors.RegistrableDomain(url);
        if (domain.Length == 0) return null;
        RecipeObservation Make(string op, string source) => new(domain, element.Kind, label, op, source, pageKind);

        switch (action.Op)
        {
            case "fill" or "choose":
                if (SensitiveFields.NeedsOwnAnswer(element) || ActionValidator.IsWorkAuthorization(element.Label)) return Make("answer", "ask");
                if (action.Source.StartsWith("fact:", StringComparison.Ordinal)) return Make(action.Op, action.Source);
                return action.Source is "user" or "assistant" ? Make("answer", "answer") : null;
            case "click":
                return element.Kind is "button" or "link" && !ActionValidator.LooksLikeSubmit(element.Label) && label is not ("yes" or "no" or "sim" or "nao")
                    ? Make("click", "nav") : null;
            case "check":
                return action.Source == "consent" ? Make("check", "consent") : null;
            // No site que guarda os currículos o campo de envio está sempre vazio: uma receita de envio mandaria o arquivo de novo a cada vaga.
            case "upload":
                return action.Source is "resume" or "cover_letter" && !StoredResumes.Applies(url) ? Make("upload", action.Source) : null;
            default:
                return null;
        }
    }

    // ------------------------------------------------------------ banco

    /// <summary>A execução da vaga chegou à aprovação ou ao envio: tudo o que ela fez e funcionou ganha mais uma vaga confirmando.</summary>
    public void Confirm(long jobId, IEnumerable<RecipeObservation> observed)
    {
        var now = Clock.NowIso();
        using var connection = db.Open();
        using var tx = connection.BeginTransaction();
        foreach (var item in observed.DistinctBy(o => (o.Domain, o.Kind, o.Label, o.Op, o.Source)))
        {
            var found = connection.QueryFirstOrDefault<Row>($"SELECT {Columns} FROM apply_recipes WHERE {KeyWhere}", item, tx);
            if (found is null)
            {
                connection.Execute("""
                    INSERT INTO apply_recipes(domain,kind,label_key,op,source,page_kind,job_ids,confirmations,created_at,last_seen_at)
                    VALUES(@Domain,@Kind,@Label,@Op,@Source,@PageKind,@jobs,1,@now,@now)
                    """, new { item.Domain, item.Kind, item.Label, item.Op, item.Source, item.PageKind, jobs = jobId.ToString(), now }, tx);
                continue;
            }
            var jobs = found.JobIds.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (!jobs.Contains(jobId.ToString())) jobs.Add(jobId.ToString());
            connection.Execute("UPDATE apply_recipes SET job_ids=@jobs, confirmations=@n, failures=0, active=1, page_kind=@PageKind, last_seen_at=@now WHERE id=@Id",
                new { jobs = string.Join(',', jobs), n = jobs.Count, item.PageKind, now, found.Id }, tx);
        }
        tx.Commit();
    }

    /// <summary>Uma receita conhecida foi tentada e falhou; a terceira falha seguida a desliga até uma vaga confirmá-la de novo.</summary>
    public void Fail(RecipeObservation item)
    {
        using var connection = db.Open();
        connection.Execute($"UPDATE apply_recipes SET failures=failures+1, active=CASE WHEN failures+1>=@max THEN 0 ELSE active END WHERE {KeyWhere}",
            new { item.Domain, item.Kind, item.Label, item.Op, item.Source, max = Recipe.MaxFailures });
    }

    public List<Recipe> TrustedFor(string domain)
    {
        using var connection = db.Open();
        return connection.Query<Row>($"SELECT {Columns} FROM apply_recipes WHERE domain=@domain AND active=1 AND confirmations>=@needed AND failures<@max ORDER BY confirmations DESC, id",
            new { domain, needed = Recipe.Needed, max = Recipe.MaxFailures }).Select(r => r.ToRecipe()).ToList();
    }

    public List<Recipe> All(int limit = 500)
    {
        using var connection = db.Open();
        return connection.Query<Row>($"SELECT {Columns} FROM apply_recipes ORDER BY domain, confirmations DESC, id LIMIT @limit", new { limit }).Select(r => r.ToRecipe()).ToList();
    }

    // ------------------------------------------------------------ proposta e comparação

    /// <summary>
    /// O que as receitas confiáveis do site fariam nesta página, no mesmo formato da resposta da IA (para passar pelo mesmo validador).
    /// Só o que falta fazer: campo já preenchido, caixa já marcada e arquivo já enviado ficam de fora. Nunca propõe envio.
    /// </summary>
    public static AgentStep Propose(IReadOnlyList<Recipe> trusted, PageSnapshot page, IReadOnlyList<CandidateFact> facts)
    {
        var actions = new List<ApplyAction>();
        var kind = "form";
        if (trusted.Count > 0)
        {
            var byKey = trusted.GroupBy(r => (r.Kind, r.Label)).ToDictionary(g => g.Key, g => g.First());
            foreach (var element in page.Elements)
            {
                if (element.Disabled || element.Covered || !byKey.TryGetValue((element.Kind, LabelKey(element.Label)), out var recipe)) continue;
                var empty = element.Value.Length == 0 && !element.Checked;
                switch (recipe.Op)
                {
                    case "fill" or "choose" when empty && recipe.Source.StartsWith("fact:", StringComparison.Ordinal) && facts.Any(f => f.Id == recipe.Source[5..]):
                        actions.Add(new ApplyAction(recipe.Op, element.Id, "", recipe.Source[5..]));
                        break;
                    case "answer" when empty: actions.Add(new ApplyAction("answer", element.Id)); break;
                    case "click" when !ActionValidator.LooksLikeSubmit(element.Label): actions.Add(new ApplyAction("click", element.Id)); break;
                    case "check" when empty: actions.Add(new ApplyAction("check", element.Id)); break;
                    case "upload" when empty: actions.Add(new ApplyAction("upload", element.Id, recipe.Source)); break;
                    default: continue;
                }
                if (recipe.PageKind.Length > 0) kind = recipe.PageKind;
            }
        }
        return new AgentStep(kind, actions, "recipes");
    }

    /// <summary>
    /// O único passo que a receita executa sem a IA: um clique de navegação confiável numa página de vaga ("Candidatar-se"). Só quando
    /// não há janela aberta, nenhum campo obrigatório vazio (a página não é um formulário) e todos os alvos na tela são o mesmo botão.
    /// Qualquer dúvida devolve <c>null</c> e a IA decide.
    /// </summary>
    public static (ApplyAction Action, Recipe Recipe)? PostingClick(IReadOnlyList<Recipe> trusted, PageSnapshot page)
    {
        var posting = trusted.Where(r => r is { Op: "click", Source: "nav", PageKind: "posting" }).ToList();
        if (posting.Count == 0 || page.Overlay.Length > 0 || page.HasPasswordField) return null;
        if (page.Elements.Any(e => !e.Disabled && e.Required && e.Value.Length == 0 && !e.Checked && e.Kind is not ("button" or "link"))) return null;
        var hits = page.Elements
            .Where(e => !e.Disabled && !e.Covered && !ActionValidator.LooksLikeSubmit(e.Label))
            .Select(e => (Element: e, Recipe: posting.FirstOrDefault(r => r.Kind == e.Kind && r.Label == LabelKey(e.Label))))
            .Where(h => h.Recipe is not null)
            .ToList();
        if (hits.Count == 0 || hits.Select(h => h.Recipe!.Id).Distinct().Count() > 1) return null;
        return (new ApplyAction("click", hits[0].Element.Id, "", "recipe", hits[0].Element.Label), hits[0].Recipe!);
    }

    /// <summary>As ações de um passo validado como assinaturas comparáveis (<c>operação|rótulo</c>); perguntas viram <c>answer</c>. O envio fica de fora.</summary>
    public static HashSet<string> Signature(ActionValidator.Result step, PageSnapshot page)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in step.Ready)
            if (page.Find(action.Id) is { } element) set.Add($"{(action.Op == "choose" ? "fill" : action.Op)}|{LabelKey(element.Label)}");
        foreach (var element in step.ToAnswer) set.Add($"answer|{LabelKey(element.Label)}");
        return set;
    }

    /// <param name="OnlyAi">O que a IA decidiu e a receita não faria.</param>
    /// <param name="OnlyRecipe">O que a receita faria e a IA não decidiu.</param>
    public sealed record Comparison(int Ai, int Recipe, IReadOnlyList<string> OnlyAi, IReadOnlyList<string> OnlyRecipe)
    {
        /// <summary>A receita faria tudo o que a IA decidiu (e a IA decidiu alguma coisa): este passo dispensaria a chamada.</summary>
        public bool Covers => Ai > 0 && OnlyAi.Count == 0;
        public bool Diverges => OnlyAi.Count > 0 || OnlyRecipe.Count > 0;
    }

    public static Comparison Compare(HashSet<string> ai, HashSet<string> recipe) =>
        new(ai.Count, recipe.Count, ai.Except(recipe).Order().ToList(), recipe.Except(ai).Order().ToList());
}
