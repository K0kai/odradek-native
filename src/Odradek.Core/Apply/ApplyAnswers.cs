using System.Text.RegularExpressions;

namespace Odradek.Core.Apply;

/// <summary>
/// Responde as perguntas do formulário que nenhum fato cobre. Ordem: resposta já dada pelo usuário à mesma pergunta; senão o Assistente
/// (as mesmas regras do painel: dados do candidato só do contexto, "FALTA:"/"MISSING:" quando não há). Sem resposta confiável, a pergunta
/// vai para o usuário (<see cref="OpenQuestion"/>); nunca há palpite.
/// </summary>
/// <param name="allowConsent">Consentimento (privacidade, termos) respondido pelo Assistente; desligado, vai para o usuário.</param>
public sealed partial class ApplyAnswers(Func<string, CancellationToken, Task<(string Text, string Model)>> ask, IReadOnlyList<(long Id, string Question, string Answer)> userAnswers,
    bool allowConsent = false)
{
    public sealed record Answered(ApplyAction Action, string Question, string Answer, string Source);

    [GeneratedRegex(@"^\s*(FALTA|MISSING)\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex Missing();

    [GeneratedRegex(@"\*\s*(—|$)")]
    private static partial Regex RequiredGroup();

    private readonly Dictionary<string, string> _cache = userAnswers
        .GroupBy(a => ApplyStore.NormalizeQuestion(a.Question)).ToDictionary(g => g.Key, g => g.First().Answer, StringComparer.Ordinal);

    /// <summary>Respostas que o usuário acabou de dar (a candidatura continua na mesma página com elas).</summary>
    public void AddUserAnswers(IReadOnlyDictionary<string, string> answers)
    {
        foreach (var (question, answer) in answers)
        {
            if (answer.Trim().Length == 0) continue;
            _cache[ApplyStore.NormalizeQuestion(question)] = answer.Trim();
            if (SensitiveFields.PersonalCategory(question) is { } category) _cache[ApplyStore.NormalizeQuestion(ApplyStore.PersonalKey(category))] = answer.Trim();
        }
    }

    /// <summary>As declarações do perfil (gênero, raça, deficiência), pelo id do fato (<c>cfg:candidate_gender</c>).</summary>
    public IReadOnlyDictionary<string, string> Declared { get; set; } = new Dictionary<string, string>();

    /// <summary>A declaração como opção do campo; só com opção única (lista fechada sem opções lidas não é escolhida às cegas).</summary>
    private static ApplyAction? DeclaredAction(PageElement element, string declared) =>
        element.Kind is "select" or "radio" or "combobox" && SensitiveFields.DeclaredOption(element.OptionList, declared) is { } option
            ? new ApplyAction("choose", element.Id, option, "answer", element.Label) : null;

    /// <summary>A vaga da candidatura em curso: acompanha a pergunta de salário.</summary>
    public ApplyJob? Job { get; set; }

    /// <summary>Pergunta como o usuário a vê: o rótulo do campo e, no salário, a vaga com senioridade, contratação e moeda.</summary>
    public string QuestionText(PageElement element)
    {
        var label = Text.Take(element.Label.Trim(), 600);
        // A vaga entra na própria pergunta: assim a resposta salva vale só para ela, nunca para a próxima.
        return Job is { } job && label.Length > 0 && SensitiveFields.IsSalary(element) ? $"{label}\n{SensitiveFields.SalaryContext(job, label)}" : label;
    }

    public async Task<(List<Answered> Answered, List<OpenQuestion> Open)> ResolveAsync(IReadOnlyList<PageElement> elements, string jobBlock, CancellationToken ct)
    {
        var answered = new List<Answered>();
        var open = new List<OpenQuestion>();
        foreach (var element in elements)
        {
            var question = QuestionText(element);
            if (question.Length == 0)
            {
                if (element.Required) open.Add(new OpenQuestion(element.Id, "(campo obrigatório sem rótulo)", element.OptionList, true));
                continue;
            }
            if (_cache.TryGetValue(ApplyStore.NormalizeQuestion(question), out var saved) && ToAction(element, saved) is { } fromUser)
            {
                answered.Add(new Answered(fromUser, question, saved, "user"));
                continue;
            }
            if (SensitiveFields.PersonalCategory(question) is { } category)
            {
                // Gênero, sexo, orientação, raça, religião, deficiência: só você responde, uma vez. A resposta salva vale em qualquer site
                // (se ela cabe nas opções deste); senão a pergunta é sua, com as opções daqui. O Assistente não opina.
                // Ordem: a sua resposta salva (só se ela está entre as opções daqui: "Masculino" não vira "Homem"); depois a declaração do
                // perfil ("male", "white", "no"), só com opção única; senão a pergunta é sua.
                if (_cache.TryGetValue(ApplyStore.NormalizeQuestion(ApplyStore.PersonalKey(category)), out var general)
                    && ToAction(element, general) is { } fromSaved)
                    answered.Add(new Answered(fromSaved, question, general, "user"));
                else if (SensitiveFields.ProfileFact(category) is { } factId && Declared.TryGetValue(factId, out var declared)
                    && DeclaredAction(element, declared) is { } fromProfile)
                    answered.Add(new Answered(fromProfile, question, fromProfile.Value, "profile"));
                else
                    open.Add(new OpenQuestion(element.Id, question, element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, true));
                continue;
            }
            if (SensitiveFields.IsSalary(element) || SensitiveFields.IsOwnCompensation(question))
            {
                // Pretensão salarial, salário e benefícios atuais ou do último emprego: sempre você, vaga a vaga.
                open.Add(new OpenQuestion(element.Id, question, element.OptionList, true));
                continue;
            }
            if (ActionValidator.UnreadableQuestion(element))
            {
                // A página não deu a pergunta, só uma das opções ("Não", "Remota"): o Assistente responderia a outra coisa.
                open.Add(new OpenQuestion(element.Id, $"{question} (a página não mostrou a pergunta deste campo; confira na janela da candidatura)",
                    element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, element.Required));
                continue;
            }
            if (SensitiveFields.IsHeardFrom(question))
            {
                // De onde a vaga veio o app sabe; se o site não tiver essa opção (ou a vaga veio de outro lugar), a pergunta é sua.
                var source = Job is { } job ? SensitiveFields.SourceName(job.Url) : "";
                if (source.Length > 0 && element.Kind is not "checkbox" && ToAction(element, source) is { } fromSource)
                    answered.Add(new Answered(fromSource, question, source, "job-source"));
                else
                    open.Add(new OpenQuestion(element.Id, question, element.OptionList, element.Required));
                continue;
            }
            // Um valor que o site trouxe e ninguém conferiu não pode seguir: sem resposta, a pergunta é sua mesmo em campo opcional.
            var required = element.Required || SensitiveFields.IsYears(element) && element.Value.Length > 0;
            if (ActionValidator.IsWorkAuthorization(question))
            {
                // Visto e autorização de trabalho: só a sua resposta (que fica salva); o Assistente não opina.
                open.Add(new OpenQuestion(element.Id, question, element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, element.Required));
                continue;
            }
            if (SensitiveFields.IsPersonalTies(question))
            {
                // Parentes ou conhecidos na empresa, indicação: só a sua resposta, que fica salva.
                open.Add(new OpenQuestion(element.Id, question, element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, element.Required));
                continue;
            }
            if (SensitiveFields.IsAvailability(element))
            {
                // Disponibilidade e modelo de trabalho (remoto, presencial, híbrido, início, viagem): só a sua resposta, que fica salva.
                // Caixa de uma pergunta de várias escolhas: a obrigatoriedade é da pergunta ("Disponibilidade * — Remota"), não da caixa.
                var mandatory = element.Required || element.Error.Length > 0 || RequiredGroup().IsMatch(element.Label);
                open.Add(new OpenQuestion(element.Id, question, element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, mandatory));
                continue;
            }
            if (!allowConsent && ActionValidator.IsConsent(question) && element.Kind is "checkbox" or "radio" or "select" or "combobox")
            {
                // Consentimento (política de privacidade, termos, LGPD) é decisão do usuário, em qualquer formato: a resposta dele fica salva.
                open.Add(new OpenQuestion(element.Id, question, element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, element.Required));
                continue;
            }
            var prompt = BuildQuestion(element, question, jobBlock);
            (string Text, string Model) reply;
            try { reply = await ask(prompt, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException and not Odradek.Core.Ai.AiUnavailableException)
            {
                open.Add(new OpenQuestion(element.Id, question, element.OptionList, required));
                continue;
            }
            var text = (reply.Text ?? "").Trim().Trim('"');
            if (text.Length == 0 || Missing().IsMatch(text) || ToAction(element, text) is not { } action)
            {
                if (required || element.Kind is "textarea" || element.OptionList.Count > 0) open.Add(new OpenQuestion(element.Id, question, element.OptionList, required));
                continue;
            }
            answered.Add(new Answered(action, question, text, $"assistant:{reply.Model}"));
        }
        // Caixas de uma pergunta de múltipla escolha: quem responde pode marcar várias.
        var multiple = elements.Where(e => e.Kind == CheckboxGroups.Multi).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        if (multiple.Count > 0) open = open.Select(q => multiple.Contains(q.ElementId) ? q with { Multiple = true } : q).ToList();
        return (answered, open);
    }

    private const int MaxListedChoices = 60;

    /// <summary>A pergunta para o Assistente: com opções, ele tem de devolver exatamente uma delas.</summary>
    public static string BuildQuestion(PageElement element, string question, string jobBlock)
    {
        IReadOnlyList<string> choices = element.Kind == "checkbox" ? ["Yes", "No"] : element.OptionList;
        var options = element.Kind == CheckboxGroups.Multi
            ? $"\n\nThis is a multiple-choice field: reply with every option that applies, each copied verbatim, separated by \"; \", and nothing else: {string.Join(" | ", choices)}"
            : choices.Count > MaxListedChoices
            ? "\n\nThis is a choice field with a long list (countries, states, cities...). Reply with the name of the one option only, as such lists write it in English."
            : choices.Count > 0
            ? $"\n\nThis is a choice field. Reply with exactly one of these options, copied verbatim, and nothing else: {string.Join(" | ", choices)}"
            : element.Kind == "textarea"
                ? "\n\nThis is a free-text answer field of a job application (motivation, how they work, a case, experience): write the answer the question asks for, in the candidate's voice, using the candidate context. Answer it — only reply FALTA/MISSING if it really asks for data, a document or a past event that the context does not have."
                : "\n\nThis is a short single-line field: reply with the value only.";
        if (choices.Count == 0 && AsksNumber(element))
            options += " It takes a number only: reply with digits, with no words or units.";
        if (SensitiveFields.IsYears(element))
            options += "\n\nUse the dated experience with that specific skill in the context, and always round UP to the next whole year: any months of use count as at least 1, and 1 year 8 months is 2. If the context does not date that skill, reply MISSING.";
        // Sem isto a mesma resposta recusada volta igual.
        if (element.Error.Length > 0 && element.Value.Length > 0)
            options += $"\n\nThe form rejected the value \"{Text.Take(element.Value, 200)}\" with the message \"{element.Error}\". Reply with the same information in the format the field accepts (often digits only).";
        return $"{jobBlock}\n\n{question}{options}";
    }

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*\+?\s*(?:anos?|years?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex YearsPart();

    [GeneratedRegex(@"(\d+)\s*(?:m[eê]s(?:es)?|months?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex MonthsPart();

    [GeneratedRegex(@"^\s*\d+[.,]\d+\s*$")]
    private static partial Regex DecimalYears();

    /// <summary>
    /// Tempo de experiência num campo de número: sempre o ano inteiro de cima ("6 meses" é 1; "1 ano e 8 meses" é 2).
    /// Texto sem duração reconhecível volta como veio.
    /// </summary>
    public static string WholeYears(string answer)
    {
        static double Number(string text) => double.Parse(text.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture);
        var years = YearsPart().Match(answer);
        var months = MonthsPart().Match(answer);
        double total;
        if (years.Success || months.Success)
            total = (years.Success ? Number(years.Groups[1].Value) * 12 : 0) + (months.Success ? Number(months.Groups[1].Value) : 0);
        else if (DecimalYears().IsMatch(answer)) total = Number(answer.Trim()) * 12;
        else return answer;
        return ((int)Math.Ceiling(total / 12 - 1e-9)).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Um número com a unidade em volta ("cerca de 2 anos", "3+ years"): o dado é só o número.</summary>
    [GeneratedRegex(@"^\s*(?:(?:cerca de|aproximadamente|about|approximately|around)\s+)?(\d+)\s*\+?\s*(?:anos?|years?)?(?:\s+(?:de experi[êe]ncia|of experience))?\s*\.?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex NumberWithUnit();

    private static bool AsksNumber(PageElement element) => element.Kind == "text" && (element.Type == "number" || SensitiveFields.IsYears(element));

    /// <summary>Transforma a resposta em ação para o campo; <c>null</c> se ela não cabe (opção que não existe).</summary>
    public static ApplyAction? ToAction(PageElement element, string answer)
    {
        switch (element.Kind)
        {
            case "checkbox":
                var yes = ActionValidator.Fold(answer) is "yes" or "sim" or "true" or "y" or "s";
                var no = ActionValidator.Fold(answer) is "no" or "nao" or "false" or "n";
                if (!yes && !no) return null;
                return new ApplyAction(yes ? "check" : "uncheck", element.Id, "", "answer", element.Label);
            case CheckboxGroups.Multi:
                var picked = CheckboxGroups.Picked(element.OptionList, answer);
                return picked.Count > 0 ? new ApplyAction("choose", element.Id, string.Join(CheckboxGroups.Separator, picked), "answer", element.Label) : null;
            case "select" or "radio":
                return ActionValidator.MatchOption(element, answer) is { } option ? new ApplyAction("choose", element.Id, option, "answer", element.Label) : null;
            case "combobox":
                var match = element.OptionList.Count > 0 ? ActionValidator.MatchOption(element, answer) : answer.Trim();
                return match is { Length: > 0 } ? new ApplyAction("choose", element.Id, match, "answer", element.Label) : null;
            case "text" or "textarea":
                var value = element.Kind == "text" ? answer.Split('\n')[0].Trim() : answer.Trim();
                if (element.Kind == "text" && SensitiveFields.IsYears(element)) value = WholeYears(value);
                if (AsksNumber(element) && NumberWithUnit().Match(value) is { Success: true } number) value = number.Groups[1].Value;
                return value.Length > 0 ? new ApplyAction("fill", element.Id, value, "answer", element.Label) : null;
            default:
                return null;
        }
    }
}
