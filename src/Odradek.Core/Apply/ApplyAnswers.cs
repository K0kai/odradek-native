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
    [GeneratedRegex(@"\btime ?zone\b|fuso hor[áa]rio|\bwhere are you (currently )?(based|located)\b|onde voc[êe] (mora|reside)|\bcountry of residence\b|pa[íi]s (de|onde) resid", RegexOptions.IgnoreCase)]
    private static partial Regex ResidenceQuestion();

    public sealed record Answered(ApplyAction Action, string Question, string Answer, string Source);

    [GeneratedRegex(@"^\s*(FALTA|MISSING)\s*(:|[.!]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Missing();

    [GeneratedRegex(@"\*\s*(—|$)")]
    private static partial Regex RequiredGroup();

    /// <summary>Marca da pergunta que a página não mostrou: a resposta a ela nunca fica salva (o campo pode ser outro na próxima).</summary>
    public const string UnseenQuestion = "a página não mostrou a pergunta deste campo";

    private readonly Dictionary<string, string> _cache = userAnswers
        .GroupBy(a => ApplyStore.NormalizeQuestion(a.Question)).ToDictionary(g => g.Key, g => g.First().Answer, StringComparer.Ordinal);

    /// <summary>Respostas que o usuário acabou de dar (a candidatura continua na mesma página com elas).</summary>
    public void AddUserAnswers(IReadOnlyDictionary<string, string> answers)
    {
        foreach (var (question, answer) in answers)
        {
            if (answer.Trim().Length == 0) continue;
            _givenNow.Add(ApplyStore.NormalizeQuestion(question));
            if (SensitiveFields.PersonalCategory(question) is { } given) _givenNow.Add(ApplyStore.NormalizeQuestion(ApplyStore.PersonalKey(given)));
            _cache[ApplyStore.NormalizeQuestion(question)] = answer.Trim();
            if (SensitiveFields.PersonalCategory(question) is { } category) _cache[ApplyStore.NormalizeQuestion(ApplyStore.PersonalKey(category))] = answer.Trim();
        }
    }

    private readonly HashSet<string> _givenNow = new(StringComparer.Ordinal);

    private bool Reusable(PageElement element, string question, string saved) =>
        _givenNow.Contains(ApplyStore.NormalizeQuestion(question)) || !SensitiveFields.UndeclaredHispanic(element.OptionList, saved);

    /// <summary>As declarações do perfil (gênero, raça, deficiência), pelo id do fato (<c>cfg:candidate_gender</c>).</summary>
    public IReadOnlyDictionary<string, string> Declared { get; set; } = new Dictionary<string, string>();

    /// <summary>A declaração como opção do campo; só com opção única (lista fechada sem opções lidas não é escolhida às cegas).</summary>
    private static ApplyAction? DeclaredAction(PageElement element, string declared) =>
        element.Kind is "select" or "radio" or "combobox" && SensitiveFields.DeclaredOption(element.OptionList, declared) is { } option
            ? new ApplyAction("choose", element.Id, option, "answer", element.Label) : null;

    /// <summary>Alguma destas tecnologias aparece nos dados do candidato (para a pergunta dada)? Sem isto a resposta de anos não é conferida.</summary>
    public Func<string, IReadOnlyList<string>, bool>? Mentions { get; set; }

    /// <summary>
    /// As tecnologias aparecem no texto: cada termo vale se todas as suas palavras (3 letras ou mais) estão nele, como palavras inteiras.
    /// "Ionic" só vale se "Ionic" está lá; "desenvolvimento backend" vale com as duas palavras em qualquer lugar.
    /// </summary>
    public static bool MentionsAny(string context, IReadOnlyList<string> skills) =>
        skills.Any(skill =>
        {
            var words = Regex.Split(skill, @"\s+").Where(w => w.Length >= 3 || skill.Trim().Split(' ').Length == 1).ToList();
            return words.Count > 0 && words.All(w => Regex.IsMatch(context, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(w)}(?![\p{{L}}\p{{N}}#+])", RegexOptions.IgnoreCase));
        });

    /// <summary>A vaga da candidatura em curso: acompanha a pergunta de salário.</summary>
    public ApplyJob? Job { get; set; }

    /// <summary>Onde o candidato mora (cidade, estado, país). <see cref="HomeCities"/> não serve: inclui as cidades de busca.</summary>
    public string Residence { get; set; } = "";

    private IReadOnlyList<string>? _formContracts;
    private bool _ownWords;

    /// <summary>A página tem a declaração de texto próprio (mesmo que ela já esteja respondida): redações vão para você.</summary>
    public void Observe(PageSnapshot page) => _ownWords |= page.Elements.Any(e => SensitiveFields.IsAuthorshipDeclaration(e.Label));

    /// <summary>País e cidades do candidato, para saber se a vaga é no exterior. Sem país, nenhuma é.</summary>
    public string HomeCountry { get; set; } = "";
    public IReadOnlyList<string> HomeCities { get; set; } = [];

    // Na dúvida (local sem o país, como "Austin, TX" ou "Remote") conta como exterior: o custo é só perguntar de novo.
    private bool Abroad(ApplyJob job) =>
        HomeCountry.Length > 0 && !Geo.LocationInCountries(job.Location, [HomeCountry]) && !Geo.InArea(job.Location, HomeCities);

    /// <summary>Pergunta como o usuário a vê: o rótulo do campo e, no salário, a vaga com senioridade, contratação e moeda.</summary>
    public string QuestionText(PageElement element)
    {
        var label = Text.Take(element.Label.Trim(), 600);
        // A vaga entra na própria pergunta: assim a resposta salva vale só para ela, nunca para a próxima.
        if (Job is not { } job || label.Length == 0) return label;
        // "Autorizado a trabalhar no país da vaga?" tem resposta diferente em cada país: no exterior a resposta salva vale só para a vaga.
        if (ActionValidator.IsWorkAuthorization(label) && Abroad(job))
            return $"{label}\nVaga #{job.JobId}: {Text.Take(job.Title, 120)} — {Text.Take(job.Company, 80)} ({Text.Take(job.Location, 80)})";
        // Afirmar que o texto é seu vale para o que foi escrito nesta vaga: o "Yes" salvo não vai para a próxima.
        if (SensitiveFields.IsContractChoice(element) || SensitiveFields.IsAuthorshipDeclaration(label)) return $"{label}\nVaga #{job.JobId}: {Text.Take(job.Title, 120)} — {Text.Take(job.Company, 80)}";
        return SensitiveFields.IsSalary(element) ? $"{label}\n{SensitiveFields.SalaryContext(job, label, _formContracts)}" : label;
    }

    public async Task<(List<Answered> Answered, List<OpenQuestion> Open)> ResolveAsync(IReadOnlyList<PageElement> elements, string jobBlock, CancellationToken ct)
    {
        var answered = new List<Answered>();
        var open = new List<OpenQuestion>();
        _ownWords |= elements.Any(e => SensitiveFields.IsAuthorshipDeclaration(e.Label));
        _formContracts = elements.FirstOrDefault(SensitiveFields.IsContractChoice)?.OptionList;
        foreach (var element in elements)
        {
            // Obrigatório para o site ou com o erro dele na tela: o campo que o site não marca ('* obrigatório' no fim do rótulo) e recusa continua segurando a página.
            var needed = element.Required || element.Error.Length > 0;
            var question = QuestionText(element);
            // Grupos de escolha diferentes com o mesmo rótulo: o rótulo é o título da seção ("3.Questions"), não a pergunta. Só você responde,
            // olhando a janela; o campo e a vaga vão no texto para a resposta salva não valer para outro.
            var sameLabel = element.Kind == "radio" && elements.Count(e => e.Kind == "radio" && e.Label == element.Label) > 1;
            if (sameLabel) question = $"{question} ({UnseenQuestion}; confira na janela da candidatura: {Job?.JobId}/{element.Id})";
            if (question.Length == 0)
            {
                if (needed) open.Add(new OpenQuestion(element.Id, "(campo obrigatório sem rótulo)", element.OptionList, true));
                continue;
            }
            if (_cache.TryGetValue(ApplyStore.NormalizeQuestion(question), out var saved) && Reusable(element, question, saved) && ToAction(element, saved) is { } fromUser)
            {
                answered.Add(new Answered(fromUser, question, Shown(element, fromUser, saved), "user"));
                continue;
            }
            // A sua resposta não cabe no campo: volta para você encurtar, em vez de a IA escrever outra no lugar.
            if (saved is not null && element.Kind is "text" or "textarea" && element.MaxLength > 0 && saved.Length > element.MaxLength)
            {
                open.Add(new OpenQuestion(element.Id, question, element.OptionList, needed));
                continue;
            }
            if (sameLabel)
            {
                open.Add(new OpenQuestion(element.Id, question, element.OptionList, needed));
                continue;
            }
            if (SensitiveFields.IsSalary(element) || SensitiveFields.IsContractChoice(element) || SensitiveFields.IsOwnCompensation(question)
                || SensitiveFields.IsSkillLevel(element))
            {
                // Pretensão salarial, salário e benefícios atuais ou do último emprego: sempre você, vaga a vaga. O nível de cada habilidade
                // também: eliminatório, o Assistente respondia "Avançado" (vaga 3007). A sua resposta, já salva, vale antes daqui.
                open.Add(new OpenQuestion(element.Id, question, element.OptionList, true));
                continue;
            }
            if (SensitiveFields.PersonalCategory(question) is { } category)
            {
                // Gênero, sexo, orientação, raça, religião, deficiência: só você responde, uma vez. A resposta salva vale em qualquer site
                // (se ela cabe nas opções deste); senão a pergunta é sua, com as opções daqui. O Assistente não opina.
                // Ordem: a sua resposta salva (só se ela está entre as opções daqui: "Masculino" não vira "Homem"); depois a declaração do
                // perfil ("male", "white", "no"), só com opção única; senão a pergunta é sua.
                if (_cache.TryGetValue(ApplyStore.NormalizeQuestion(ApplyStore.PersonalKey(category)), out var general)
                    && Reusable(element, ApplyStore.PersonalKey(category), general) && ToAction(element, general) is { } fromSaved)
                    answered.Add(new Answered(fromSaved, question, general, "user"));
                else if (SensitiveFields.ProfileFact(category) is { } factId && Declared.TryGetValue(factId, out var declared)
                    && DeclaredAction(element, declared) is { } fromProfile)
                    answered.Add(new Answered(fromProfile, question, fromProfile.Value, "profile"));
                else
                    open.Add(new OpenQuestion(element.Id, question, element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, true));
                continue;
            }
            if (ActionValidator.UnreadableQuestion(element))
            {
                // A página não deu a pergunta, só uma das opções ("Não", "Remota"): o Assistente responderia a outra coisa.
                open.Add(new OpenQuestion(element.Id, $"{question} ({UnseenQuestion}; confira na janela da candidatura)",
                    element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, needed));
                continue;
            }
            if (SensitiveFields.IsHeardFrom(question))
            {
                // De onde a vaga veio o app sabe; se o site não tiver essa opção (ou a vaga veio de outro lugar), a pergunta é sua.
                var source = Job is { } job ? SensitiveFields.SourceName(job.Url) : "";
                if (source.Length > 0 && element.Kind is not "checkbox" && ToAction(element, source) is { } fromSource)
                    answered.Add(new Answered(fromSource, question, source, "job-source"));
                else
                    open.Add(new OpenQuestion(element.Id, question, element.OptionList, needed));
                continue;
            }
            // Um valor que o site trouxe e ninguém conferiu não pode seguir: sem resposta, a pergunta é sua mesmo em campo opcional.
            var required = needed || SensitiveFields.IsYears(element) && element.Value.Length > 0;
            if (ActionValidator.IsWorkAuthorization(question))
            {
                // Visto e autorização de trabalho: só a sua resposta (que fica salva); o Assistente não opina.
                open.Add(new OpenQuestion(element.Id, question, element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, needed));
                continue;
            }
            if (SensitiveFields.IsSecurityClearance(question))
            {
                // Credencial de segurança é declaração legal que o perfil não traz: só a sua resposta, que fica salva.
                open.Add(new OpenQuestion(element.Id, question, element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, needed));
                continue;
            }
            if (SensitiveFields.IsPersonalTies(question) || SensitiveFields.IsParentName(question) || SensitiveFields.IsPersonalLife(question))
            {
                // Parentes ou conhecidos na empresa, indicação, nome dos pais: só a sua resposta, que fica salva.
                open.Add(new OpenQuestion(element.Id, question, element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, needed));
                continue;
            }
            if (SensitiveFields.IsAuthorshipDeclaration(question))
            {
                open.Add(new OpenQuestion(element.Id, question, element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, needed));
                continue;
            }
            if (SensitiveFields.IsEmploymentStatus(question))
            {
                // Empregado agora ou não: só a sua resposta, vaga a vaga (o perfil traz projetos "atuais" e uma empresa atual que pode estar velha).
                open.Add(new OpenQuestion(element.Id, question, element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, needed));
                continue;
            }
            if (SensitiveFields.IsAvailability(element))
            {
                // Disponibilidade e modelo de trabalho (remoto, presencial, híbrido, início, viagem): só a sua resposta, que fica salva.
                // Caixa de uma pergunta de várias escolhas: a obrigatoriedade é da pergunta ("Disponibilidade * — Remota"), não da caixa.
                var mandatory = needed || element.Error.Length > 0 || RequiredGroup().IsMatch(element.Label);
                open.Add(new OpenQuestion(element.Id, question, element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, mandatory));
                continue;
            }
            if (!allowConsent && ActionValidator.IsConsent(question) && element.Kind is "checkbox" or "radio" or "select" or "combobox")
            {
                // Consentimento (política de privacidade, termos, LGPD) é decisão do usuário, em qualquer formato: a resposta dele fica salva.
                open.Add(new OpenQuestion(element.Id, question, element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, needed));
                continue;
            }
            // Formulário que exige texto do próprio candidato: redação não é do Assistente, senão a declaração fica falsa.
            if (_ownWords && element.Kind == "textarea")
            {
                open.Add(new OpenQuestion(element.Id, question, element.OptionList, needed));
                continue;
            }
            var prompt = BuildQuestion(element, question, jobBlock);
            // Fuso e onde o candidato está: a vaga de "Europa, Oriente Médio e África" puxava a resposta para a região dela.
            if (Residence.Length > 0 && ResidenceQuestion().IsMatch(element.Label))
                prompt += $"\n\nThis is about where the candidate lives and works from ({Residence}), never where the job is.";
            (string Text, string Model) reply;
            try { reply = await ask(prompt, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException and not Odradek.Core.Ai.AiUnavailableException)
            {
                open.Add(new OpenQuestion(element.Id, question, element.OptionList, required));
                continue;
            }
            var text = (reply.Text ?? "").Trim().Trim('"');
            // Passou do tamanho do campo: uma segunda redação, já sabendo por quanto, antes de cortar ou perguntar.
            if (element.MaxLength > 0 && element.Kind is "text" or "textarea" && text.Length > element.MaxLength && !Missing().IsMatch(text))
            {
                try
                {
                    reply = await ask($"{prompt}\n\nYour previous answer had {text.Length} characters and would be cut off. Rewrite it in at most {element.MaxLength * 8 / 10} characters.", ct);
                    text = (reply.Text ?? "").Trim().Trim('"');
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not Odradek.Core.Ai.AiUnavailableException) { }
            }
            // Anos de uma tecnologia que o perfil nem cita: o modelo pequeno inventava "2 anos" (Ionic, Cordova e Capacitor, vaga 2159).
            // Número de anos só vale quando alguma das tecnologias da pergunta aparece nos dados do candidato; senão a pergunta é sua.
            if (text.Length > 0 && !Missing().IsMatch(text) && SensitiveFields.IsYears(element) && Mentions is not null
                && SensitiveFields.SkillsAsked(question) is { Count: > 0 } skills && !Mentions(question, skills))
            {
                open.Add(new OpenQuestion(element.Id, question, element.OptionList, required));
                continue;
            }
            // Cargo pretendido sem resposta: o da própria vaga, em vez de perguntar.
            if ((text.Length == 0 || Missing().IsMatch(text)) && element.Kind is "text" && SensitiveFields.IsDesiredPosition(question) && Job is { Title.Length: > 0 } target)
                text = target.Title;
            // A IA nem sempre obedece ao limite pedido: o que passou dele é cortado na última frase inteira.
            if (ActionValidator.LengthLimit(element.Error) is { } cap) text = ActionValidator.FitLength(text, cap);
            if (text.Length == 0 || Missing().IsMatch(text) || ToAction(element, text) is not { } action)
            {
                open.Add(new OpenQuestion(element.Id, question, element.OptionList, required)); // opcional também: quem decide deixar em branco é você
                continue;
            }
            // "Não" a conhecimento ou experiência nunca é preenchido sozinho: o modelo negava React e Docker que o currículo cita (HST, vaga 2957).
            if (IsYesNo(element) && SensitiveFields.IsSkillQuestion(question) && ActionValidator.Fold(text) is "no" or "nao")
            {
                open.Add(new OpenQuestion(element.Id, question, element.Kind == "checkbox" ? ["Sim", "Não"] : element.OptionList, needed));
                continue;
            }
            answered.Add(new Answered(action, question, Shown(element, action, text), $"assistant:{reply.Model}"));
        }
        // Caixas de uma pergunta de múltipla escolha: quem responde pode marcar várias.
        var multiple = elements.Where(e => e.Kind == CheckboxGroups.Multi).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        if (multiple.Count > 0) open = open.Select(q => multiple.Contains(q.ElementId) ? q with { Multiple = true } : q).ToList();
        // A caixa da resposta aceita o mesmo tanto que o campo do site.
        var limits = elements.Where(e => e.Kind is "text" or "textarea" && e.MaxLength > 0).ToDictionary(e => e.Id, e => e.MaxLength, StringComparer.Ordinal);
        if (limits.Count > 0) open = open.Select(q => limits.TryGetValue(q.ElementId, out var max) ? q with { MaxLength = max } : q).ToList();
        return (answered, open);
    }

    /// <summary>O que a lista de aprovação mostra: num campo com tamanho máximo, o texto que entra nele, não o anterior ao corte.</summary>
    private static string Shown(PageElement element, ApplyAction action, string answer) =>
        element.MaxLength > 0 && action.Op == "fill" ? action.Value : answer;

    private static bool IsYesNo(PageElement element)
    {
        if (element.Kind == "checkbox") return true;
        var options = element.OptionList.Where(o => ActionValidator.WithoutPlaceholder("select", o).Length > 0).Select(ActionValidator.Fold).ToList();
        return options.Count == 2 && options.All(o => o is "yes" or "no" or "sim" or "nao");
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
        // Resposta em frases (sem opção a copiar): no idioma da pergunta, não no do contexto (BEON: pergunta em inglês respondida em português). Só o rótulo decide, não a vaga.
        if (choices.Count == 0 && element.Kind != "checkbox" && !AsksNumber(element) && Odradek.Core.Engines.Assistant.LanguageRule(element.Label.Length > 0 ? element.Label : question) is { Length: > 0 } language)
            options += $"\n\n{language}";
        if (choices.Count == 0 && AsksNumber(element))
            options += " It takes a number only: reply with digits, with no words or units.";
        if (SensitiveFields.IsYears(element))
            options += "\n\nUse the dated experience with that specific skill in the context, and always round UP to the next whole year: any months of use count as at least 1, and 1 year 8 months is 2. If the context does not date that skill, reply MISSING.";
        if (element.Kind == "text" && SensitiveFields.IsDesiredPosition(element.Label))
            options += "\n\nThis asks which position the candidate is applying for: reply with the title of the job above, without location, company or codes. Never reply with an employer name.";
        if (element.Kind == "textarea" && SensitiveFields.IsSummary(element.Label))
            options += "\n\nThis asks for a written summary of qualifications (category C, not a specific fact): write 3 to 5 sentences in the candidate's voice, only with experience, skills and education stated in the context, most relevant to this job first. Do not reply FALTA/MISSING.";
        if (IsYesNo(element) && SensitiveFields.IsSkillQuestion(element.Label) && !SensitiveFields.IsYears(element))
            options += "\n\nReply Yes when the context shows the candidate used what is asked (listed skills, jobs and projects count; adjectives such as \"solid\" or \"sólido\" need no literal statement; for a list of technologies, most of them are enough). If the context does not show it, reply MISSING instead of an option. Never reply No.";
        // Sem isto a mesma resposta recusada volta igual.
        if (element.Error.Length > 0 && element.Value.Length > 0)
            options += $"\n\nThe form rejected the value \"{Text.Take(element.Value, 200)}\" with the message \"{element.Error}\". Reply with the same information in the format the field accepts (often digits only).";
        // Limite de tamanho recusado: a mesma resposta, mais curta, com folga sob o limite.
        if (ActionValidator.LengthLimit(element.Error) is { } limit)
            options += $"\n\nThe answer was too long: the field accepts at most {limit} characters. Write a shorter answer of at most {limit * 9 / 10} characters, keeping the most relevant points, and end it on a complete sentence.";
        if (choices.Count == 0 && element.MaxLength > 0 && element.Kind is "text" or "textarea")
            options += $"\n\nThe field holds at most {element.MaxLength} characters and cuts off the rest. Keep the answer under {element.MaxLength * 9 / 10} characters, in complete sentences.";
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

    /// <summary>
    /// A resposta num campo de uma linha. Frase quebrada em várias linhas ou texto em parágrafos entra inteiro ("A great virtual
    /// assistant\ncombines..." chegava só até a quebra); depois de um valor curto, o resto é explicação do modelo e fica de fora.
    /// </summary>
    private static string SingleLine(string answer)
    {
        var lines = answer.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2) return lines.FirstOrDefault() ?? "";
        var first = lines[0];
        var prose = char.IsLower(lines[1][0]) && !".!?:".Contains(first[^1])
            || ".!?".Contains(first[^1]) && first.Split(' ').Length >= 6;
        return prose ? string.Join(' ', lines) : first;
    }

    /// <summary>Transforma a resposta em ação para o campo; <c>null</c> se ela não cabe (opção que não existe).</summary>
    public static ApplyAction? ToAction(PageElement element, string answer)
    {
        // "Please Select" devolvido como resposta não é escolha: o campo ficava vazio e ninguém perguntava.
        if (element.Kind is "select" or "radio" or "combobox" && ActionValidator.WithoutPlaceholder("select", answer.Trim()).Length == 0) return null;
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
                var value = element.Kind == "text" ? SingleLine(answer) : answer.Trim();
                if (element.Kind == "text" && SensitiveFields.IsYears(element)) value = WholeYears(value);
                if (AsksNumber(element) && NumberWithUnit().Match(value) is { Success: true } number) value = number.Groups[1].Value;
                if (ActionValidator.FitMaxLength(element, value) is not { } fits) return null;
                value = fits;
                return value.Length > 0 ? new ApplyAction("fill", element.Id, value, "answer", element.Label) : null;
            default:
                return null;
        }
    }
}
