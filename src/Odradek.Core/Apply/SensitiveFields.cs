using System.Text.RegularExpressions;

namespace Odradek.Core.Apply;

/// <summary>
/// Campos em que um valor errado é uma declaração falsa em nome do candidato: nunca vêm de um fato nem do que o site já trouxe
/// preenchido (o LinkedIn repete respostas antigas). Pretensão salarial só com a resposta do usuário para aquela vaga; anos de
/// experiência são respondidos de novo (resposta salva, Assistente ou usuário).
/// </summary>
public static partial class SensitiveFields
{
    [GeneratedRegex(@"\b(pretens[ãa]o|sal[áa]ri\w*|remunera[çc][ãa]o|valor[- ]hora|salary|salaries|compensation|(expected|desired) (pay|rate|ctc)|pay expectations?|hourly rate|rate expectations?)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex SalaryLabel();

    // "A qual tipo de contrato essa remuneração se refere?" pergunta o contrato, não o valor.
    [GeneratedRegex(@"\b(tipo de contrat\w+|contract type|type of contract)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ContractQuestion();

    [GeneratedRegex(@"\b(quantos anos|anos de experi[êe]ncia|quanto tempo (voc[êe] )?((tem|possui) )?(de )?experi[êe]ncia|how long .{0,30}experience|h[áa] quanto tempo (voc[êe] )?(trabalha|usa|atua|programa|desenvolve)|how many years|years of( \S+){0,3} experience)\b", RegexOptions.IgnoreCase)]
    private static partial Regex YearsLabel();

    // "Quantos anos você tem?" é idade, não experiência.
    [GeneratedRegex(@"\bde idade\b|\bhow old\b|quantos anos (voc[êe] )?tem\W*$", RegexOptions.IgnoreCase)]
    private static partial Regex AgeLabel();

    // Perguntas pessoais de cadastro de diversidade: a resposta é declaração do próprio candidato, então só ele a dá (uma vez, e fica salva).
    // Só o começo do rótulo conta: alguns sites colam as opções nele ("Qual o seu gênero? Opcional Selecione... Cisgênero ...").
    [GeneratedRegex(@"orienta[çc][ãa]o sexual|sexual orientation", RegexOptions.IgnoreCase)]
    private static partial Regex OrientationLabel();

    [GeneratedRegex(@"\b(sexo|sex)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SexLabel();

    [GeneratedRegex(@"\b(g[êe]nero|gender)\b", RegexOptions.IgnoreCase)]
    private static partial Regex GenderLabel();

    // "Gênero textual" e "gender pay gap" não perguntam quem o candidato é.
    [GeneratedRegex(@"g[êe]nero textual|gender (pay|gap)", RegexOptions.IgnoreCase)]
    private static partial Regex NotGenderLabel();

    [GeneratedRegex(@"\b(ra[çc]a|cor/ra[çc]a|etnia|ethnic\w*|race)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RaceLabel();

    // "América Latina" é região, não a declaração de quem o candidato é.
    [GeneratedRegex(@"\b(hispanic|hisp[âa]nic[oa]|latinx)\b|(?<!am[ée]rica )\blatin[oa]\b", RegexOptions.IgnoreCase)]
    private static partial Regex HispanicText();

    [GeneratedRegex(@"\b(are you|voc[êe] [ée]|se (considera|identifica como))\b.{0,20}\b(hispanic|hisp[âa]nic[oa]|latin[oax])", RegexOptions.IgnoreCase)]
    private static partial Regex HispanicQuestion();

    [GeneratedRegex(@"\b(religi[ãa]o|religion|religious)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ReligionLabel();

    [GeneratedRegex(@"\b(defici[êe]ncia|disabilit\w+|pcd)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DisabilityLabel();

    // Como uma declaração (do perfil, "male", ou já dada pelo usuário, "Homem Cisgênero ...") aparece nas listas dos sites, do mais
    // específico ao mais geral. "male" sozinho não diz cis nem trans: numa lista com os dois, não há opção única e a pergunta é do usuário.
    private static readonly (string[] Keys, string[] Aliases)[] Declarations =
    [
        (["homem cisgenero", "homem cis", "cisgender man", "cis man"], ["homem cisgenero", "homem cis", "cisgender man", "cis man", "masculino", "male", "man", "homem"]),
        (["mulher cisgenero", "mulher cis", "cisgender woman", "cis woman"], ["mulher cisgenero", "mulher cis", "cisgender woman", "cis woman", "feminino", "female", "woman", "mulher"]),
        (["homem transgenero", "homem trans", "transgender man", "trans man"], ["homem transgenero", "homem trans", "transgender man", "trans man"]),
        (["mulher transgenero", "mulher trans", "transgender woman", "trans woman"], ["mulher transgenero", "mulher trans", "transgender woman", "trans woman"]),
        (["nao binario", "nao binarie", "non binary", "nonbinary"], ["nao binario", "nao binarie", "non binary", "nonbinary"]),
        (["male", "masculino", "homem", "man"], ["masculino", "male", "homem", "man"]),
        (["female", "feminino", "mulher", "woman"], ["feminino", "female", "mulher", "woman"]),
        (["white", "branca", "branco"], ["branca", "branco", "white"]),
        (["black", "preta", "preto", "negra", "negro"], ["preta", "preto", "negra", "negro", "black"]),
        (["brown", "parda", "pardo", "mixed"], ["parda", "pardo", "brown", "mixed"]),
        (["asian", "amarela", "amarelo", "asiatica", "asiatico"], ["amarela", "amarelo", "asian", "asiatica", "asiatico"]),
        (["indigenous", "indigena"], ["indigena", "indigenous"]),
        (["yes", "sim", "true"], ["sim", "yes"]),
        (["no", "nao", "false"], ["nao", "no"]),
    ];

    private static bool StartsWithWords(string text, string start) => text == start || text.StartsWith(start + " ", StringComparison.Ordinal);

    /// <summary>
    /// A única opção da lista que corresponde à declaração, ou <c>null</c>. Nunca chuta: com duas opções possíveis (homem cis e homem trans
    /// para "male"), ou nenhuma, a pergunta vai para o usuário. "Prefiro não responder" nunca é escolhido por aqui.
    /// </summary>
    public static string? DeclaredOption(IReadOnlyList<string> options, string declared)
    {
        var value = ActionValidator.Fold(declared);
        if (value.Length == 0 || options.Count == 0) return null;
        // Lista que separa hispânico/latino: "white" não diz se o candidato é, e "White (Not Hispanic or Latino)" declara que não é.
        if (UndeclaredHispanic(options, declared)) return null;
        if (options.FirstOrDefault(o => ActionValidator.Fold(o) == value) is { } exact) return exact;
        var folded = options.Select(o => (Option: o, Fold: ActionValidator.Fold(o))).ToList();
        foreach (var (keys, aliases) in Declarations)
        {
            if (!keys.Any(k => StartsWithWords(value, k))) continue;
            foreach (var alias in aliases)
            {
                var hits = folded.Where(o => StartsWithWords(o.Fold, alias)).Select(o => o.Option).Distinct().ToList();
                if (hits.Count == 1) return hits[0];
                if (hits.Count > 1) return null; // ambíguo: o usuário escolhe
            }
            return null;
        }
        // Declaração já com o texto do site (resposta salva do usuário): a opção que começa por ela.
        var same = folded.Where(o => StartsWithWords(o.Fold, value) || StartsWithWords(value, o.Fold)).Select(o => o.Option).Distinct().ToList();
        return same.Count == 1 ? same[0] : null;
    }

    /// <summary>A lista trata de hispânico/latino e a declaração não diz nada sobre isso.</summary>
    public static bool UndeclaredHispanic(IReadOnlyList<string> options, string declared) =>
        options.Any(o => HispanicText().IsMatch(o)) && !HispanicText().IsMatch(declared);

    /// <summary>O campo do perfil com a declaração de cada categoria pessoal.</summary>
    public static string? ProfileFact(string category) => category switch
    {
        "gender" or "sex" => "cfg:candidate_gender",
        "race" => "cfg:candidate_race",
        "disability" => "cfg:candidate_pcd",
        _ => null,
    };

    [GeneratedRegex(@"\r?\nVaga #\d+:.*$", RegexOptions.Singleline)]
    private static partial Regex JobContext();

    /// <summary><c>sexual_orientation</c>, <c>sex</c>, <c>gender</c>, <c>race</c>, <c>hispanic</c>, <c>religion</c>, <c>disability</c> ou <c>null</c>: a pergunta pessoal que o rótulo faz.</summary>
    public static string? PersonalCategory(string label)
    {
        // A pergunta de salário leva a vaga no texto ("Vaga #2503: ... COM DEFICIÊNCIA"): o título da vaga não é a pergunta (candidatura 160).
        var head = Text.Take(JobContext().Replace(label, ""), 140);
        if (OrientationLabel().IsMatch(head)) return "sexual_orientation";
        if (SexLabel().IsMatch(head)) return "sex";
        if (GenderLabel().IsMatch(head) && !NotGenderLabel().IsMatch(head)) return "gender";
        if (HispanicQuestion().IsMatch(head)) return "hispanic";
        if (RaceLabel().IsMatch(head)) return "race";
        if (HispanicText().IsMatch(head)) return "hispanic";
        if (ReligionLabel().IsMatch(head)) return "religion";
        if (DisabilityLabel().IsMatch(head)) return "disability";
        return null;
    }

    // Perguntas incomuns de uma vaga só: número de RG e nome dos pais (documentos e filiação) e o salário e os benefícios que o candidato tem hoje.
    // Para essas, "salvar para as próximas vagas" começa desmarcado (o usuário pode marcar).
    [GeneratedRegex(@"\b(rg|registro geral|filia[çc][ãa]o)\b|n[úu]mero (do|de) (rg|documento|identidade)|nome (completo )?(d[ao]|de) (m[ãa]e|pai)|\b(m[ãa]e|pai) e (pai|m[ãa]e)\b|(mother|father)'?s (full )?name",
        RegexOptions.IgnoreCase)]
    private static partial Regex IdentityLabel();

    [GeneratedRegex(@"(sal[áa]rio|remunera[çc][ãa]o|salary|compensation|pay)\s+(atual|actual|current)\b|\bcurrent\s+(salary|compensation|pay|ctc)\b|\be\s+benef[íi]cios\b|\bbenef[íi]cios\s*\(",
        RegexOptions.IgnoreCase)]
    private static partial Regex CurrentPayLabel();

    // Benefícios que o candidato tem hoje ou teve no último emprego, ou o pacote que espera: fato dele, que nenhum contexto traz.
    [GeneratedRegex(@"pacote de benef[íi]cios|benefits package|\bbenef[íi]cios\b.{0,40}\b(atua(l|is)|[úu]ltimos?|anterior(es)?|recebe|possui|espera|deseja)\b|\b(current|previous|last|expected|desired) benefits\b|\bbenefits\b.{0,40}\b(current|previous|last|receive|expect)\w*",
        RegexOptions.IgnoreCase)]
    private static partial Regex BenefitsLabel();

    /// <summary>Salário ou benefícios que o candidato tem/teve ou espera: só ele responde (como a pretensão salarial).</summary>
    public static bool IsOwnCompensation(string label)
    {
        var head = Text.Take(label, 600);
        return BenefitsLabel().IsMatch(head) || CurrentPayLabel().IsMatch(head);
    }

    // Disponibilidade e modelo de trabalho (remoto, presencial, híbrido, início, viagem, mudança): decisão do candidato, nunca do Assistente.
    [GeneratedRegex(@"\bdisponibilidade\b|\bdispon[íi]vel\b|\bavailab(le|ility)\b|modelo (de trabalho|remoto|h[íi]brido|presencial)|regime (de trabalho|remoto|h[íi]brido|presencial)|\bwork (model|arrangement|setup|location preference)\b|trabalhar (de forma |em regime |no modelo |de modo )?(remot|presencial|h[íi]brid)|\b(remote|hybrid|on-?site|in-office)\b.{0,30}\b(work|working|position|role|basis)\b|willing to (relocate|travel|work (remotely|on-?site|in))|\b(relocat\w+|mudan[çc]a de (cidade|estado)|viagens?|travel)\b|(quando|when) (voc[êe] )?(pode|poderia|can|could) (come[çc]ar|iniciar|start)|\bwhen (can|could|would) you (be able to )?start\b|\bstart date\b|data de in[íi]cio|\bwill you (be )?work(ing)? from\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex AvailabilityLabel();

    [GeneratedRegex(@"^(remot[oa]|presencial|h[íi]brid[oa]|remote|hybrid|on-?site|home ?office)$", RegexOptions.IgnoreCase)]
    private static partial Regex WorkModelOption();

    /// <summary>Pergunta de disponibilidade ou modelo de trabalho (pelo rótulo, ou por opções do tipo Remota/Presencial/Híbrida): só o usuário responde.</summary>
    public static bool IsAvailability(PageElement element) =>
        AvailabilityLabel().IsMatch(Text.Take(element.Label, 400))
        || element.OptionList.Count(o => WorkModelOption().IsMatch(o.Trim())) >= 2
        || element.Kind == "checkbox" && element.Label.Split('—').Last().Trim() is var option && WorkModelOption().IsMatch(option);

    // "Você está trabalhando atualmente?": depende de quando se responde e o perfil envelhece (empresa atual esquecida, projeto "atual"):
    // o Assistente respondia "Sim" por um projeto pessoal marcado como atual. Só o usuário responde, e a resposta não fica salva.
    [GeneratedRegex(@"(est[áa]|esta)\s+(trabalhando|empregad[oa])|(trabalha|trabalhando|empregad[oa])\s+atualmente|atualmente\s+(trabalha|empregad[oa])|\b(are you|do you)\s+(currently |now )?(employed|work)|\bcurrently\s+(employed|working)|employment status|situa[çc][ãa]o (atual )?(de )?(emprego|trabalho)",
        RegexOptions.IgnoreCase)]
    private static partial Regex EmploymentStatusLabel();

    // "Onde/qual empresa você trabalha atualmente" pede o nome da empresa, que é um fato do perfil, não a situação.
    [GeneratedRegex(@"\b(onde|qual|quais|where|which|what|empresa|company|employer|empregador|cargo|nome)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NamesTheEmployer();

    /// <summary>Pergunta se o candidato está empregado agora (sim/não): só o usuário responde.</summary>
    public static bool IsEmploymentStatus(string label)
    {
        var head = Text.Take(label, 400);
        return EmploymentStatusLabel().IsMatch(head) && !NamesTheEmployer().IsMatch(head);
    }

    // Parentes na empresa e indicação por funcionário: fato da vida do candidato que nenhum contexto traz; o Assistente inventava "não tenho".
    [GeneratedRegex(@"\b(parentes?|parentesco|familiares|(algum|um|de|possui|tem) familiar|c[ôo]njuge|relatives?|family members?)\b|indicad[oa] por|foi indicad[oa]|referred by|referral from|conhece algu[ée]m (que trabalha|na empresa|aqui)|know (anyone|someone) (who works|at|here)",
        RegexOptions.IgnoreCase)]
    private static partial Regex PersonalTiesLabel();

    /// <summary>Parentes ou conhecidos na empresa, indicação: só o usuário responde.</summary>
    public static bool IsPersonalTies(string label) => PersonalTiesLabel().IsMatch(Text.Take(label, 400));

    // "Como soube da vaga?": a resposta é o site de onde a vaga veio, que o app sabe; o Assistente chutava.
    [GeneratedRegex(@"como (voc[êe] )?(soube|ficou sabendo|conheceu|chegou|encontrou)|onde (voc[êe] )?(viu|soube|encontrou)|how did you (hear|find|learn|come across)|where did you (hear|find|see)|(fonte|origem) da (vaga|candidatura)|\breferral source\b|\bsource of (application|referral)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex HeardFromLabel();

    public static bool IsHeardFrom(string label) => HeardFromLabel().IsMatch(Text.Take(label, 300));

    private static readonly (string Host, string Name)[] Sources =
    [
        ("indeed.", "Indeed"), ("linkedin.", "LinkedIn"), ("glassdoor.", "Glassdoor"), ("catho.", "Catho"), ("infojobs.", "InfoJobs"),
        ("vagas.com", "Vagas.com"), ("programathor.", "ProgramaThor"), ("remotar.", "Remotar"), ("trampos.", "Trampos"),
    ];

    /// <summary>O nome do site de vagas de onde a candidatura partiu (pelo endereço da vaga), ou vazio se não for um site conhecido.</summary>
    public static string SourceName(string url)
    {
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host.ToLowerInvariant() : "";
        return Sources.FirstOrDefault(s => host.Contains(s.Host, StringComparison.Ordinal)).Name ?? "";
    }

    /// <summary>A pergunta é incomum e de uma vaga só: a resposta não é salva por padrão.</summary>
    public static bool IsOneOff(string label)
    {
        var head = Text.Take(label, 600);
        return IdentityLabel().IsMatch(head) || CurrentPayLabel().IsMatch(head) || IsEmploymentStatus(head);
    }

    private static bool Fillable(PageElement element) => element.Kind is "text" or "textarea" or "select" or "radio" or "combobox";

    /// <summary>A escolha PJ/CLT que acompanha a pretensão: é respondida junto dela, por você, vaga a vaga.</summary>
    public static bool IsContractChoice(PageElement element) =>
        element.Kind is "radio" or "select" or "combobox" && ContractQuestion().IsMatch(element.Label);
    public static bool IsSalaryQuestion(string label) => SalaryLabel().IsMatch(label) && !ContractQuestion().IsMatch(label);
    public static bool IsSalary(PageElement element) => Fillable(element) && IsSalaryQuestion(element.Label);
    // Só o rótulo do próprio campo: "anos de experiência no cargo pretendido?" ou "por que o cargo pretendido?" são outras perguntas.
    [GeneratedRegex(@"^\s*((qual|informe|what is|what's)\s+)?((é|e)\s+)?((o|a|seu|sua|your|the)\s+)*((cargo|fun[cç][aã]o|posi[cç][aã]o|t[ií]tulo|vaga) (pretendid[oa]|desejad[oa]|de interesse)|desired (position|role|title|job)( title)?|target (position|role|title|job)( title)?)\s*[*?:\s]*$", RegexOptions.IgnoreCase)]
    private static partial Regex DesiredPositionLabel();

    [GeneratedRegex(@"\b(resumo (das? )?(qualifica[cç][õo]es|profissional|do perfil)|perfil profissional|professional (summary|profile)|(summary|statement) of qualifications|sobre (voc[êe]|mim)|about (you|yourself)|apresente-se)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SummaryLabel();

    // Listas da Quickin sem asterisco que o envio recusa vazias ("Deve ser igual a um dos valores permitidos").
    [GeneratedRegex(@"^\s*(n[ií]vel de experi[êe]ncia|categoria profissional|experience level|professional category)\s*[*:]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex UsefulOptionalList();

    [GeneratedRegex(@"\b(conhecimentos?|experi[êe]ncia|profici[êe]ncia|proficiente|dom[ií]nio|viv[êe]ncia|familiaridade|knowledge|experience|experienced|proficiency|proficient|familiar(ity)?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SkillLabel();

    /// <summary>"Possui conhecimento sólido em Docker?": o "não" elimina da vaga, então só você o declara.</summary>
    public static bool IsSkillQuestion(string label) => SkillLabel().IsMatch(Text.Take(label, 300));

    /// <summary>"Cargo pretendido": nenhum fato do candidato responde (a IA pôs a empresa atual, vaga 2897); quem responde conhece a vaga.</summary>
    public static bool IsDesiredPosition(string label) => DesiredPositionLabel().IsMatch(Text.Take(label, 300));

    /// <summary>Resumo das qualificações: é um texto a escrever, não um dado que pode faltar.</summary>
    public static bool IsSummary(string label) => SummaryLabel().IsMatch(Text.Take(label, 300));

    /// <summary>
    /// Campo opcional e vazio que vale preencher: o cargo pretendido e o resumo das qualificações dão ao recrutador o que o currículo já diz.
    /// Só texto, sem erro, e a pergunta não pode ser de salário ou de anos (essas têm regra própria).
    /// </summary>
    public static bool IsUsefulOptional(PageElement element) =>
        !element.Required && !element.Disabled && element.Value.Length == 0 && element.Error.Length == 0 && !NeedsOwnAnswer(element)
        && (element.Kind is "text" or "textarea" && (IsDesiredPosition(element.Label) || IsSummary(element.Label))
            || element.Kind is "select" or "combobox" && UsefulOptionalList().IsMatch(element.Label));

    [GeneratedRegex(@"\b(?:experi[êe]ncia|experience)\b.*?\b(?:com|with|em|in|using|utilizando|usando)\s+(?<list>[^?*\n(]{2,120})", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SkillsAfterExperience();

    // "Há quantos anos você já usa C (linguagem de programação) no trabalho?" / "How many years have you used SQL at work?"
    [GeneratedRegex(@"\b(?:usa|usou|utiliza|utilizou|trabalha com|trabalhou com|programa em|used?|works? with|worked with)\s+(?<list>[^?*\n(]{1,80}?)\s*(?:\(|no trabalho|na sua rotina|at work|professionally|profissionalmente|[?*]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex SkillsAfterUse();

    [GeneratedRegex(@"\s*(?:,|;|/|\+|\be\b|\bou\b|\band\b|\bor\b)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex SkillSeparator();

    /// <summary>
    /// As tecnologias de uma pergunta de anos de experiência ("… você possui com Ionic e Cordova ou Capacitor?" → Ionic, Cordova, Capacitor);
    /// vazio quando a pergunta não nomeia nenhuma.
    /// </summary>
    public static IReadOnlyList<string> SkillsAsked(string question)
    {
        var head = Text.Take(question, 400);
        var match = SkillsAfterExperience().Match(head);
        if (!match.Success) match = SkillsAfterUse().Match(head);
        if (!match.Success) return [];
        return SkillSeparator().Split(match.Groups["list"].Value.Trim().TrimEnd('.', ':'))
            .Select(t => t.Trim()).Where(t => t.Length >= 1).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool IsYears(PageElement element) => Fillable(element) && YearsLabel().IsMatch(element.Label) && !AgeLabel().IsMatch(element.Label);
    // "Declaro que as respostas são minhas, sem IA": só o candidato pode afirmar isso; o Assistente marcava "Yes" no que ele mesmo escreveu.
    [GeneratedRegex(@"\b(only (my|your) own words|(my|your) own words only)\b|\b(agree|confirm|declare|certify|attest)\b.{0,80}\b(my|your) own words\b|\bplagiari|\b(without|no) (the )?((use|help|assistance) of )?(ai\b|artificial intelligence|generative ai)|\buse of (ai\b|artificial intelligence|generative ai).{0,80}(disqualif|not (be )?(allowed|permitted|accepted)|prohibited)|\b(concordo|confirmo|declaro|atesto)\b.{0,80}(minhas|suas) pr[óo]prias palavras|\bpl[áa]gio\b|\bsem (o )?((uso|aux[íi]lio|ajuda) de )?(ia\b|intelig[êe]ncia artificial)",
        RegexOptions.IgnoreCase)]
    private static partial Regex AuthorshipLabel();

    public static bool IsAuthorshipDeclaration(string label) => AuthorshipLabel().IsMatch(Text.Take(label, 600));

    public static bool NeedsOwnAnswer(PageElement element) => IsSalary(element) || IsYears(element) || IsSkillLevel(element)
        || (Fillable(element) || element.Kind == "checkbox") && IsAuthorshipDeclaration(element.Label)
        || Fillable(element) && (IsParentName(element.Label) || IsSecurityClearance(element.Label))
        || (Fillable(element) || element.Kind == "checkbox") && IsPersonalLife(element.Label);

    // Filiação ("Sobrenome da mãe", "Nome do pai", "mother's maiden name"): o nome do candidato nunca é a resposta, nem em parte.
    [GeneratedRegex(@"\b(sobrenome|nome)( completo)? (d[ao]|de) (m[ãa]e|pai)\b|\b(sobrenome|nome) materno\b|\b(mother|father)('?s)? ((maiden|full|first|last|family) )?(name|surname)\b|\bmaiden name\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex ParentNameLabel();

    [GeneratedRegex(@"\bsecurity clearance\b|\bclearance (level|status|type)\b|(credencial|habilita[çc][ãa]o) de seguran[çc]a", RegexOptions.IgnoreCase)]
    private static partial Regex ClearanceLabel();

    public static bool IsSecurityClearance(string label) => ClearanceLabel().IsMatch(Text.Take(label, 300));

    // Vida pessoal (saúde, estado civil, filhos, onde nasceu, com quem mora): o perfil não traz, e o Assistente respondeu
    // "não possuo nenhuma enfermidade" sem perguntar; a cidade e o estado atuais entravam em "cidade natal" e "estado civil".
    [GeneratedRegex(@"\b(estado civil|marital status|(tem|possui|quantos) filhos|filhos\?|(have|any|many) children|number of children|enfermidade|doen[çc]as?|medica[çc][ãa]o|(problema|condi[çc][ãa]o) de sa[úu]de|health (condition|issue|problem)s?|medication|gr[áa]vida|gravidez|pregnan(t|cy)|fumante|do you smoke|voc[êe] fuma|religi[ãa]o|religion|antecedentes criminais|criminal record|naturalidade|natural de|cidade natal|hometown|onde (voc[êe] )?nasceu|(cidade|estado|pa[íi]s|local) (onde |em que |que )?(voc[êe] )?(nasceu|de nascimento|de origem)|(place|city|country|state) of (birth|origin)|birth ?(place|city|country|state)|com quem (voc[êe] )?(mora|reside)|who do you live with)", RegexOptions.IgnoreCase)]
    private static partial Regex PersonalLifeLabel();

    public static bool IsPersonalLife(string label) => PersonalLifeLabel().IsMatch(Text.Take(label, 300));

    public static bool IsParentName(string label) => ParentNameLabel().IsMatch(Text.Take(label, 200));

    /// <summary>Nível de uma habilidade (Sólides, "Habilidades para a vaga"): autoavaliação eliminatória, gravada no currículo. Só você.</summary>
    public static bool IsSkillLevel(PageElement element) => element.Kind is "radio" or "select"
        && element.OptionList.Select(ActionValidator.Fold).SequenceEqual(["nenhum", "basico", "intermediario", "avancado"]);

    private static readonly (string Name, Regex Pattern)[] Levels =
    [
        ("Estágio", Word(@"est[áa]gio|estagi[áa]ri[oa]|intern(ship)?")),
        ("Trainee", Word("trainee")),
        ("Júnior", Word(@"j[úu]nior|jr")),
        ("Pleno", Word(@"pleno|mid[- ]level|mid[- ]senior")),
        ("Sênior", Word(@"s[êe]nior|sr")),
        ("Especialista", Word(@"especialista|specialist|staff|principal")),
        ("Liderança", Word(@"tech lead|team lead|l[íi]der|lead")),
    ];

    private static readonly (string Name, Regex Pattern)[] Contracts =
    [
        ("CLT", Word("clt")),
        ("PJ", Word(@"pj|pessoa jur[íi]dica")),
        ("Estágio", Word(@"est[áa]gio|internship")),
        ("Freelance/contractor", Word(@"freelancer?|contractor")),
        ("Cooperado", Word("cooperad[oa]")),
    ];

    private static readonly (string Name, Regex Pattern)[] Currencies =
    [
        ("BRL (R$)", new Regex(@"R\$|\bBRL\b|\breais\b", RegexOptions.IgnoreCase)),
        ("USD (US$)", new Regex(@"US\$|\bUSD\b|\bd[óo]lar(es)?\b|\bdollars?\b|(?<![RAC])\$\s?\d", RegexOptions.IgnoreCase)),
        ("EUR (€)", new Regex(@"€|\bEUR\b|\beuros?\b", RegexOptions.IgnoreCase)),
        ("GBP (£)", new Regex(@"£|\bGBP\b", RegexOptions.IgnoreCase)),
        ("CAD", new Regex(@"\bCAD\b|C\$", RegexOptions.IgnoreCase)),
    ];

    private static Regex Word(string pattern) => new($@"(?<![\p{{L}}\p{{N}}])(?:{pattern})(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase);

    private static string Found((string Name, Regex Pattern)[] table, params string[] texts)
    {
        // O primeiro texto que disser alguma coisa vale: o campo antes do título, o título antes da descrição.
        foreach (var text in texts)
        {
            var names = table.Where(entry => entry.Pattern.IsMatch(text)).Select(entry => entry.Name).ToList();
            if (names.Count > 0) return string.Join(" ou ", names);
        }
        return "";
    }

    // Na descrição, o nível só conta colado no cargo: "você vai aprender com os seniores" não diz o nível da vaga.
    [GeneratedRegex(@"(?:desenvolvedora?|developer|engenheir[oa]|engineer|analista|vaga|n[íi]vel|level|senioridade|perfil)\s*(?:\([ao]\))?\s*[:\-–]?\s*(est[áa]gio|trainee|j[úu]nior|jr\b|pleno|mid[- ]level|mid[- ]senior|s[êe]nior|sr\b|especialista)",
        RegexOptions.IgnoreCase)]
    private static partial Regex LevelInDescription();

    /// <summary>O que o usuário precisa para dizer o valor: de qual vaga, senioridade, tipo de contratação e moeda.</summary>
    public static string SalaryContext(ApplyJob job, string label, IReadOnlyList<string>? formContracts = null)
    {
        var level = Found(Levels, label, job.Title, string.Join(' ', LevelInDescription().Matches(job.Description).Select(m => m.Groups[1].Value)));
        // O formulário pergunta o contrato à parte: vale o que ele oferece, não o que a descrição diz.
        var contract = formContracts is { Count: > 0 }
            ? $"escolha na pergunta do contrato ({string.Join(" ou ", formContracts)})"
            : Found(Contracts, label, job.Title, job.Description);
        var currency = Found(Currencies, label, job.Title, job.Description);
        static string Or(string value) => value.Length > 0 ? value : "não informada na vaga";
        return $"Vaga #{job.JobId}: {Text.Take(job.Title, 120)} — {Text.Take(job.Company, 80)} · senioridade: {Or(level)} · contratação: {(contract.Length > 0 ? contract : "não informada na vaga")} · moeda: {Or(currency)}";
    }
}
