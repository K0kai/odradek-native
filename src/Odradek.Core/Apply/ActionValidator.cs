using System.Globalization;
using System.Text.RegularExpressions;

namespace Odradek.Core.Apply;

/// <summary>
/// Confere as ações da IA contra a página e os fatos antes de qualquer coisa chegar ao formulário. Regras:
/// o valor de fill/choose sai do fato citado (a IA só pode reformatar o mesmo dado); o botão que envia vira sempre "submit";
/// consentimento só com a opção ligada; qualquer outra pergunta vira "answer" (respondida pelo cache do usuário ou pelo Assistente,
/// e, se faltar dado, perguntada ao usuário).
/// </summary>
public static partial class ActionValidator
{
    public sealed record Result(List<ApplyAction> Ready, List<PageElement> ToAnswer, List<string> Rejected, ApplyAction? Submit = null);

    [GeneratedRegex(@"^\s*(submit|send|enviar|finalizar|concluir|confirmar)\s*$|\b(submit( (my|your))? application|send application|complete application|finish application|enviar\s+((a\s+)?(sua|minha)\s+|a\s+)?candidatura|finalizar\s+((a\s+)?(sua|minha)\s+|a\s+)?candidatura|concluir\s+((a\s+)?(sua|minha)\s+|a\s+)?candidatura|salvar\s+e\s+finalizar|confirmar\s+((a\s+)?(sua|minha)\s+|a\s+)?candidatura|enviar\s+((a\s+)?(sua|minha)\s+|a\s+)?inscri[çc][ãa]o|finalizar\s+((a\s+)?(sua|minha)\s+|a\s+)?inscri[çc][ãa]o)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex SubmitLabel();

    [GeneratedRegex(@"\b(consent|privacy|terms|agree|authoriz|autoriz|concordo|aceito|privacidade|termos|lgpd|gdpr|marketing|newsletter|pol[íi]tica)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ConsentLabel();

    private static readonly HashSet<string> TextKinds = ["text", "textarea"];
    private static readonly HashSet<string> ChoiceKinds = ["select", "radio", "combobox"];

    [GeneratedRegex(@"\b(sponsorship|visas?|immigration|work (authori[sz]ation|permit)|(authori[sz]ed|eligible|permitted|allowed|legally able) to work|right to work|autoriza[çc][ãa]o (de|para) trabalh\w*|autorizad[oa] a trabalhar|permiss[ãa]o (de|para) trabalh\w*|visto de trabalho|patroc[íi]nio de visto|(maintain|obtain)\b[^.?!]{0,30}\bauthori[sz]ation)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex WorkAuthorizationLabel();

    [GeneratedRegex(@"pronunci|pron[úu]ncia|phonetic|fon[ée]tic", RegexOptions.IgnoreCase)]
    private static partial Regex PronunciationLabel();

    [GeneratedRegex(@"cover[\s_-]*letter|carta", RegexOptions.IgnoreCase)]
    private static partial Regex CoverLetterSlot();

    [GeneratedRegex(@"resum[eé]|curr[íi]cul|(?<![a-z])cv(?![a-z])", RegexOptions.IgnoreCase)]
    private static partial Regex ResumeSlot();

    // Anexo que pede outra coisa que não currículo nem carta. As extensões aceitas não servem de sinal: o Indeed lista JPG e PNG em todos.
    [GeneratedRegex(@"imagem|\bfoto|photo|picture|headshot|avatar|certificad|certificate|diploma|hist[óo]rico escolar|transcript|comprovante|portf[óo]li|\blaudo\b|identidade|identification|\brg\b|\bcpf\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex OtherFileSlot();

    [GeneratedRegex(@"documentos? (de apoio|adicionais|complementares)|outros (documentos|anexos)|supporting documents?|additional (documents?|files?)", RegexOptions.IgnoreCase)]
    private static partial Regex SupportingSlot();

    public static bool SocialLink(PageElement element) =>
        element.Kind == "link" && Fold(element.Label).Trim() is "linkedin" or "facebook" or "instagram" or "youtube" or "twitter" or "x";

    public static bool LooksLikeSubmit(string label) => SubmitLabel().IsMatch(label);
    public static bool IsConsent(string label) => ConsentLabel().IsMatch(label);

    /// <summary>Visto, patrocínio e autorização de trabalho: uma resposta errada é uma declaração falsa, então nunca é deduzida.</summary>
    public static bool IsWorkAuthorization(string label) => WorkAuthorizationLabel().IsMatch(label);

    /// <param name="failed">Campos em que uma escrita já falhou nesta candidatura: o fato não serve, vira pergunta.</param>
    public static Result Validate(AgentStep step, PageSnapshot page, IReadOnlyList<CandidateFact> facts, bool allowConsent, IReadOnlySet<string>? failed = null)
    {
        var ready = new List<ApplyAction>();
        var toAnswer = new List<PageElement>();
        var rejected = new List<string>();
        var byId = facts.ToDictionary(f => f.Id, StringComparer.Ordinal);
        var touched = new HashSet<string>(StringComparer.Ordinal);
        var submit = (ApplyAction?)null;

        foreach (var action in step.Actions)
        {
            if (action.Op == "wait") { ready.Add(action); continue; }
            var element = page.Find(action.Id);
            if (element is null) { rejected.Add($"{action.Op} {action.Id}: elemento não existe na página"); continue; }
            if (element.Disabled) { rejected.Add($"{action.Op} {action.Id}: elemento desativado"); continue; }
            // Uma janela/sobreposição está por cima: o clique morre nela e o passo se repete até a candidatura travar.
            if (element.Covered && action.Op is "click" or "submit" or "check" or "uncheck" or "choose")
            {
                rejected.Add($"{action.Op} {action.Id}: \"{Text.Take(element.Label, 40)}\" {CoveredReason}");
                continue;
            }
            if (action.Op is not ("click" or "submit") && !touched.Add(element.Id)) continue; // um campo, uma ação
            // Autorização de trabalho só com resposta do usuário; salário e anos de experiência nunca saem de um fato; e um campo onde
            // o fato já não entrou não é tentado igual de novo.
            if (action.Op is "fill" or "choose" or "check" or "uncheck" or "answer" && element.Kind is not ("button" or "link" or "file")
                && (IsWorkAuthorization(element.Label) || SensitiveFields.NeedsOwnAnswer(element) || SensitiveFields.IsDesiredPosition(element.Label) || failed?.Contains(element.Id) == true
                    // Gênero, raça, deficiência...: o valor do perfil ("male") não é opção de site nenhum; quem traduz é ApplyAnswers.
                    || SensitiveFields.PersonalCategory(element.Label) is not null))
            {
                if (!Answered(element)) toAnswer.Add(element);
                continue;
            }
            // "Como se pronuncia o seu nome" não é o nome.
            if (action.Op is "fill" && PronunciationLabel().IsMatch(element.Label))
            {
                if (element.Required && !Answered(element)) toAnswer.Add(element);
                continue;
            }

            switch (action.Op)
            {
                case "click" or "submit" when element.Kind is "button" or "link" && page.Overlay.Length == 0 && Fold(element.Label) is "yes" or "no" or "sim" or "nao":
                    // Um "No" solto responde uma pergunta que ninguém conferiu qual é: não é clicado.
                    rejected.Add($"{action.Op} {action.Id}: \"{element.Label}\" responde uma pergunta que a leitura da página não identificou");
                    break;
                case "click" or "submit" when SocialLink(element):
                    // O "LinkedIn" do rodapé não é a resposta de "como ficou sabendo": leva embora da candidatura (vaga 3027).
                    rejected.Add($"{action.Op} {action.Id}: \"{element.Label}\" é o link da rede social da empresa, não uma opção do formulário");
                    break;
                case "click" or "submit" when ApplyRescue.LooksLikeOverwrite(element.Label):
                    rejected.Add($"{action.Op} {action.Id}: \"{Text.Take(element.Label, 40)}\" substitui os dados guardados no site: use Cancelar");
                    break;
                case "click" when element.Kind is "button" or "link":
                    if (LooksLikeSubmit(element.Label)) submit ??= action with { Op = "submit" };
                    else ready.Add(action with { Value = "", Source = "" });
                    break;
                case "submit" when element.Kind is "button" or "link":
                    submit ??= action with { Value = "", Source = "" };
                    break;
                case "click" or "submit":
                    rejected.Add($"{action.Op} {action.Id}: não é botão nem link");
                    break;

                case "fill" when TextKinds.Contains(element.Kind):
                    if (!byId.TryGetValue(action.Source, out var fact) || (fact = FitAddress(element, fact, facts)) is null) // sem fato citado = pergunta
                    {
                        if (!Answered(element)) toAnswer.Add(element);
                        else rejected.Add($"fill {action.Id}: \"{Text.Take(element.Label, 40)}\" já está preenchido");
                        break;
                    }
                    var written = FitPrefix(element, FitPhone(element, FitDate(element, SameData(action.Value, fact.Value) ? action.Value : fact.Value), facts));
                    if (FitMaxLength(element, written) is not { } fits) { toAnswer.Add(element); break; }
                    written = fits;
                    // Regravar um campo certo pode desfazer o formato que já tinha passado (o celular com o código do país, vaga 1090).
                    if (element.Error.Length == 0 && Holds(element.Value, written)) { rejected.Add($"fill {action.Id}: \"{Text.Take(element.Label, 40)}\" já está preenchido"); break; }
                    ready.Add(action with { Value = written, Source = $"fact:{fact.Id}", Reason = element.Label });
                    break;

                // Campo de busca com lista (cargo, instituição): a IA manda "fill", mas o valor só vale quando a sugestão é escolhida na lista.
                // Sem fato citado é pergunta; com fato, escolhe digitando e clicando na sugestão.
                case "fill" when element.Kind == "combobox":
                    if (!byId.TryGetValue(action.Source, out var comboFact) || (comboFact = FitAddress(element, comboFact, facts)) is null) { if (!Answered(element)) toAnswer.Add(element); else rejected.Add($"fill {action.Id}: \"{Text.Take(element.Label, 40)}\" já está preenchido"); break; }
                    var comboValue = MatchOption(element, action.Value) ?? MatchOption(element, comboFact.Value) ?? (element.OptionList.Count == 0 ? comboFact.Value : null);
                    if (comboValue is null) { toAnswer.Add(element); break; }
                    if (AlreadyChosen(element, comboValue)) { rejected.Add($"fill {action.Id}: \"{Text.Take(comboValue, 40)}\" já está escolhido"); break; }
                    ready.Add(new ApplyAction("choose", element.Id, comboValue, $"fact:{comboFact.Id}", element.Label));
                    break;

                case "choose" when ChoiceKinds.Contains(element.Kind):
                    if (!byId.TryGetValue(action.Source, out var chosenFact) || (chosenFact = FitAddress(element, chosenFact, facts)) is null) { if (!Answered(element)) toAnswer.Add(element); break; }
                    var option = MatchOption(element, action.Value) ?? MatchOption(element, chosenFact.Value);
                    if (option is null && element.Kind == "combobox" && element.OptionList.Count == 0)
                        option = SameData(action.Value, chosenFact.Value) && action.Value.Length > 0 ? action.Value : chosenFact.Value; // lista só aparece ao digitar
                    if (option is null) { toAnswer.Add(element); break; }
                    if (AlreadyChosen(element, option)) { rejected.Add($"choose {action.Id}: \"{Text.Take(option, 40)}\" já está escolhido"); break; }
                    ready.Add(new ApplyAction("choose", element.Id, option, $"fact:{chosenFact.Id}", element.Label));
                    break;

                case "check" when element.Kind == "checkbox":
                    if (element.Checked) break;
                    if (IsConsent(element.Label) && allowConsent) ready.Add(action with { Value = "", Source = "consent", Reason = element.Label });
                    else toAnswer.Add(element); // consentimento sem permissão ou caixa que é na verdade uma pergunta
                    break;

                case "answer":
                    if (element.Kind is "button" or "link" or "file") { rejected.Add($"answer {action.Id}: não é um campo"); break; }
                    // Já respondido; fica no log, senão a IA "corrigindo" um campo que a leitura julga certo trava sem explicação.
                    if (Answered(element)) { rejected.Add($"answer {action.Id}: \"{Text.Take(element.Label, 40)}\" já está preenchido"); break; }
                    toAnswer.Add(element);
                    break;

                case "upload" when element.Kind == "file" && PageDetectors.OptionalImport(page.Url, element.Label):
                    rejected.Add($"upload {action.Id}: a importação de currículo é opcional e substituiria os dados guardados no site");
                    break;

                case "upload" when element.Kind == "file":
                    var file = UploadSlot(element.Label, action.Value);
                    if (file.Length == 0)
                    {
                        rejected.Add($"upload {action.Id}: \"{Text.Take(element.Label, 60)}\" não pede currículo nem carta");
                        break;
                    }
                    ready.Add(new ApplyAction("upload", element.Id, file, file, element.Label));
                    break;

                case "fill" or "choose" when element.Kind == "checkbox":
                    toAnswer.Add(element);
                    break;

                default:
                    rejected.Add($"{action.Op} {action.Id}: ação não combina com o campo ({element.Kind})");
                    break;
            }
        }
        // Envio por último, só um, e só se a página não mostrar campo obrigatório vazio fora do que está sendo preenchido agora.
        if (submit is not null)
        {
            var pending = page.Elements.Where(e => e.Required && !e.Disabled && e.Kind is "text" or "textarea" or "select" or "combobox" or "radio"
                && (e.Kind == "radio" ? e.Value.Length == 0 && !e.Checked : e.Value.Trim().Length == 0) && !touched.Contains(e.Id)).ToList();
            if (pending.Count > 0)
            {
                rejected.Add($"envio adiado: {pending.Count} campo(s) obrigatório(s) vazio(s) ({string.Join(", ", pending.Take(3).Select(e => Text.Take(e.Label, 40)))})");
                foreach (var element in pending.Where(e => !toAnswer.Contains(e))) toAnswer.Add(element);
                submit = null;
            }
        }
        // O envio vai à parte: o agente só o acrescenta depois de responder todas as perguntas obrigatórias.
        return new Result(ready, toAnswer, rejected, submit);
    }

    /// <summary>
    /// Qual arquivo vai neste anexo. O que a seção diz ("Cover Letter", "Resume/CV") vale mais que a escolha da IA; só quando
    /// ela não diz (ou diz os dois) vale o pedido. Vazio = nenhum arquivo vai ali (foto, certificado, documento; ou documentos de
    /// apoio, onde só a carta entra).
    /// </summary>
    public static string UploadSlot(string label, string proposed)
    {
        var cover = CoverLetterSlot().IsMatch(label);
        var resume = ResumeSlot().IsMatch(label);
        if (cover != resume) return cover ? "cover_letter" : "resume";
        var letter = proposed.Equals("cover_letter", StringComparison.OrdinalIgnoreCase);
        if (!cover && !resume)
        {
            if (OtherFileSlot().IsMatch(label)) return "";
            if (SupportingSlot().IsMatch(label)) return letter ? "cover_letter" : "";
        }
        return letter ? "cover_letter" : "resume";
    }

    /// <summary>
    /// O que impede o envio na página como ela está agora: campo obrigatório vazio ou com erro. Conferido depois de preencher,
    /// numa leitura nova da página: uma ação tentada não é uma ação que deu certo.
    /// </summary>
    public static List<PageElement> Blockers(PageSnapshot page) => page.Elements.Where(e =>
    {
        // Coberto só conta com uma janela aberta (o que fica atrás dela não é deste formulário); uma barra fixa por cima não dispensa o campo.
        if (e.Disabled || e.Covered && page.Overlay.Length > 0 || e.Kind is not ("text" or "textarea" or "select" or "combobox" or "radio")) return false;
        // Um erro à vista segura o envio mesmo no campo sem asterisco: há sites que só mostram que o campo é obrigatório pela mensagem.
        if (e.Error.Length > 0) return true;
        return e.Required && e.Value.Trim().Length == 0 && !(e.Kind == "radio" && e.Checked);
    }).ToList();

    /// <summary>O texto e as outras grafias dele (o perfil diz "Brasil", a lista do site diz "Brazil").</summary>
    public static IReadOnlyList<string> Aliases(string value)
    {
        var folded = Fold(value);
        return [value, .. Geo.CountryNames(value).Where(name => Fold(name) != folded)];
    }

    public const string CoveredReason = "está coberto por outra coisa na página";

    /// <summary>
    /// A opção que corresponde ao texto, ou <c>null</c>: igual; o país com o código de discagem ("Brazil +55"); a única que contém
    /// o texto como palavras inteiras; e, para textos longos (cidades numa busca), a primeira que começa por ele.
    /// </summary>
    public static string? PickOption(IReadOnlyList<string> options, string wanted)
    {
        var targets = Aliases(wanted).Select(Fold).Where(t => t.Length > 0).Distinct().ToList();
        foreach (var target in targets)
            if (options.FirstOrDefault(o => Fold(o) == target) is { } exact) return exact;
        foreach (var target in targets)
            if (options.FirstOrDefault(o => IsWithDialCode(Fold(o), target)) is { } dial) return dial;
        foreach (var target in targets)
        {
            var holding = options.Where(o => $" {Fold(o)} ".Contains($" {target} ", StringComparison.Ordinal)).ToList();
            if (holding.Count == 1) return holding[0];
            if (target.Length >= 4 && holding.FirstOrDefault(o => Fold(o).StartsWith(target + " ", StringComparison.Ordinal)) is { } first) return first;
        }
        return null;
    }

    [GeneratedRegex(@"\d{1,3}(?:[.,]\d{3})+|\d+")]
    private static partial Regex AmountPart();

    [GeneratedRegex(@"\b(BRL|USD|EUR|GBP|CAD|MXN|ARS|CLP|COP|AUD|CHF|INR)\b|R\$")]
    private static partial Regex CurrencyMark();

    private static string Currency(string text) => CurrencyMark().Match(text.ToUpperInvariant()) is { Success: true } m ? m.Value == "R$" ? "BRL" : m.Value : "";

    /// <summary>
    /// Lista de faixas ("BRL $35,000 - $40,000") para um valor digitado ("36000", "BRL 36000", "R$ 36.000"): a faixa que o contém. Só de mil
    /// para cima e só sobre a lista inteira: num pedaço filtrado pelo site podia sobrar uma moeda só, a errada.
    /// </summary>
    public static string? RangeHolding(IReadOnlyList<string> options, string wanted)
    {
        static long Number(string text) => long.TryParse(text.Replace(".", "").Replace(",", ""), out var n) ? n : -1;
        var currency = Currency(wanted);
        var typed = CurrencyMark().Replace(wanted.ToUpperInvariant(), "").Trim().TrimStart('$').Trim();
        if (currency.Length > 0) options = options.Where(o => Currency(o) == currency).ToList();
        if (AmountPart().Match(typed) is not { Success: true } only || only.Length != typed.Length || Number(typed) is var value && value < 1000) return null;
        // Lista com faixas em mais de uma moeda: o número não diz qual (saiu "USD" para um salário em reais).
        if (options.Where(o => AmountPart().Matches(o).Count == 2).Select(o => o[..AmountPart().Match(o).Index].Trim()).Distinct().Count() > 1) return null;
        var holding = options.Where(o => AmountPart().Matches(o) is { Count: 2 } ends && Number(ends[0].Value) <= value && value < Number(ends[1].Value)).ToList();
        // A mesma faixa em várias moedas ("USD …", "BRL …"): o número não diz qual, e a moeda não é chutada.
        return holding.Count == 1 ? holding[0] : null;
    }

    private static bool IsWithDialCode(string option, string name) =>
        option.StartsWith(name + " +", StringComparison.Ordinal) && option[(name.Length + 2)..].All(char.IsAsciiDigit);

    /// <summary>A opção da lista que corresponde ao texto (igual, ignorando acentos e caixa; ou contida nos dois sentidos quando única).</summary>
    public static string? MatchOption(PageElement element, string wanted)
    {
        if (PickOption(element.OptionList, wanted) is { } picked) return picked;
        if (RangeHolding(element.OptionList, wanted) is { } range) return range;
        var target = Fold(wanted);
        if (target.Length == 0 || element.OptionList.Count == 0) return null;
        var exact = element.OptionList.FirstOrDefault(o => Fold(o) == target);
        if (exact is not null) return exact;
        var partial = element.OptionList.Where(o => Fold(o) is { Length: > 0 } f && (f.Contains(target, StringComparison.Ordinal) || target.Contains(f, StringComparison.Ordinal))).ToList();
        return partial.Count == 1 ? partial[0] : null;
    }

    /// <summary>A opção já é a escolhida no campo: escolher de novo não muda nada na página.</summary>
    public static bool AlreadyChosen(PageElement element, string option) =>
        option.Trim().Length > 0 && Fold(element.Value) is { Length: > 0 } current
        && Aliases(option).Select(Fold).Any(target => current == target || IsWithDialCode(current, target)
            // A opção da lista traz um sufixo que o perfil não tem ("Belo Horizonte - MG" para "Belo Horizonte", na InHire).
            || target.Length >= 6 && current.StartsWith(target + " ", StringComparison.Ordinal) && current.Length - target.Length <= 6);

    /// <summary>
    /// A ação não mudaria nada na página (marcar o já marcado, escolher o já escolhido, reescrever o mesmo valor).
    /// Repetida, ela não muda o resumo da página e a candidatura trava "sem motivo".
    /// </summary>
    public static bool Redundant(ApplyAction action, PageElement element) => action.Op switch
    {
        "check" => element.Checked,
        "uncheck" => !element.Checked,
        "fill" => element.Error.Length == 0 && Holds(element.Value, action.Value),
        "choose" => element.Error.Length == 0 && AlreadyChosen(element, action.Value),
        _ => false,
    };

    // As partes de um endereço: o rótulo que nomeia uma só delas não aceita o fato de outra.
    private static readonly (string Part, Regex Label, string[] Facts)[] AddressParts =
    [
        ("district", new(@"\b(bairro|neighbou?rhood|district)\b"), []),
        ("street", new(@"\b(logradouro|rua|street|endereco|address)\b"), ["cfg:candidate_street", "ext:streetAddress"]),
        ("city", new(@"\b(cidade|city)\b"), ["cfg:candidate_city", "ext:city"]),
        ("state", new(@"\b(estado|state|uf|province)\b"), ["cfg:candidate_state", "ext:state"]),
        ("country", new(@"\b(pais|country)\b"), ["cfg:candidate_country", "ext:country"]),
        ("zip", new(@"\b(cep|zip|postal)\b"), ["cfg:candidate_postal_code", "ext:zip"]),
    ];

    /// <summary>
    /// O fato citado, se ele serve ao campo de endereço; o fato certo quando a IA citou o de outra parte (a cidade em "Endereço"); ou
    /// <c>null</c> quando não há o certo (a rua em "Bairro"). Rótulo que nomeia duas partes ou nenhuma fica como a IA propôs.
    /// </summary>
    private static CandidateFact? FitAddress(PageElement element, CandidateFact fact, IReadOnlyList<CandidateFact> facts)
    {
        var label = Fold(element.Label);
        if (AddressParts.All(p => !p.Facts.Contains(fact.Id)) || Regex.IsMatch(label, @"\b(e ?mail|web|url)\b")) return fact;
        var named = AddressParts.Where(p => p.Label.IsMatch(label)).ToList();
        if (named.Count != 1 || named[0].Facts.Contains(fact.Id)) return fact;
        return named[0].Facts.Select(id => facts.FirstOrDefault(f => f.Id == id)).FirstOrDefault(f => f is not null);
    }

    /// <summary>A data do perfil ("2003-01-18") no formato que o campo de texto pede; sem pedido, como veio.</summary>
    public static string FitDate(PageElement element, string value)
    {
        if (element.Kind != "text" || element.Type == "date"
            || !DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return value;
        var hint = Fold(element.Label + " " + element.Placeholder);
        var format = Regex.IsMatch(hint, @"\bdd (mm) (yyyy|aaaa)\b") ? "dd/MM/yyyy" : Regex.IsMatch(hint, @"\bmm dd yyyy\b") ? "MM/dd/yyyy" : null;
        return format is null ? value : date.ToString(format, CultureInfo.InvariantCulture);
    }

    /// <summary>O campo já tem um valor e nenhum erro.</summary>
    private static bool Answered(PageElement element) => (element.Value.Trim().Length > 0 || element.Checked) && element.Error.Length == 0;

    private const int SnapshotValueLimit = 300; // o snapshot.js corta o valor lido da página neste tamanho

    /// <summary>
    /// O que está no campo já é o que seria escrito? Mesmo texto (ignorando acentos e caixa), a mesma data em outro formato ou os mesmos
    /// dígitos com a máscara do site (inclusive o código do país que ela acrescenta). Um número sem o código não conta como o com código.
    /// </summary>
    public static bool Holds(string current, string intended)
    {
        var have = current.Trim();
        var want = intended.Trim();
        if (have.Length == 0 || want.Length == 0) return false;
        if (Fold(have) == Fold(want) || SameDate(have, want)) return true;
        if (have.Length >= SnapshotValueLimit - 1 && Fold(want).StartsWith(Fold(have), StringComparison.Ordinal)) return true;
        if (have.Any(char.IsLetter) || want.Any(char.IsLetter)) return false;
        var haveDigits = Digits(have);
        var wantDigits = Digits(want);
        if (haveDigits.Length == 0) return false;
        return haveDigits == wantDigits
            || wantDigits.Length >= 8 && haveDigits.Length - wantDigits.Length is > 0 and <= 3 && haveDigits.EndsWith(wantDigits, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex WholeNumber();
    [GeneratedRegex(@"^\D*\d[\d.,]*[.,]\d{2}\s*$")]
    private static partial Regex EndsInCents();
    [GeneratedRegex(@"(selecion\w*|escolh\w*)\b.{0,40}\b(da|na|desta|nesta) lista|(select|choose|pick)\b.{0,40}\b(from|in) the (list|suggestions|options|dropdown)|(selecion\w*|escolh\w*) (uma|um) (op[cç][aã]o|sugest[aã]o)", RegexOptions.IgnoreCase)]
    private static partial Regex ListErrorPattern();

    /// <summary>
    /// Vale reler o campo depois de escrever o número: um valor inteiro curto num campo de texto pode ter passado por uma máscara de
    /// moeda. Telefone, e-mail e número puro (que não têm máscara de centavos) ficam de fora, e nenhum rótulo é consultado.
    /// </summary>
    public static bool MayBeMasked(PageElement element, string value) =>
        element.Kind == "text" && element.Type is not ("tel" or "email" or "number" or "password") && WholeAmount(value) is { Length: <= 9 };

    [GeneratedRegex(@"^\d{1,3}([.,]\d{3})+$")]
    private static partial Regex GroupedThousands();

    /// <summary>Os dígitos de um valor inteiro ("1500", "1.500", "1,500" → "1500"); <c>null</c> se tem casas decimais ou não é número.</summary>
    public static string? WholeAmount(string value)
    {
        var text = value.Trim();
        if (WholeNumber().IsMatch(text)) return text;
        return GroupedThousands().IsMatch(text) ? Digits(text) : null;
    }

    /// <summary>O que o campo mostra vale o valor pretendido? Com duas casas no fim ("1.500,00") elas são centavos; sem elas ("1500", "1.500") o número é inteiro.</summary>
    public static bool AmountMatches(string current, string intended)
    {
        if (WholeAmount(intended) is not { } want) return false;
        var digits = Digits(current);
        if (digits.Length == 0) return false;
        var whole = EndsInCents().IsMatch(current.Trim()) ? (digits.Length > 2 ? digits[..^2] : "0") : digits;
        return whole.TrimStart('0') == want.TrimStart('0');
    }

    /// <summary>
    /// A máscara de moeda leu os dígitos como centavos: "1500" virou "15,00". Só os dígitos iguais não bastam para dar o campo por
    /// preenchido (<see cref="Holds"/> compara dígitos): o valor inteiro que ficou com duas casas decimais foi dividido por cem.
    /// </summary>
    public static bool CentsMisread(string current, string intended)
    {
        var have = current.Trim();
        return WholeAmount(intended) is { } want && EndsInCents().IsMatch(have) && Digits(have) == want;
    }

    [GeneratedRegex(@"^(https?://)?(www\.)?", RegexOptions.IgnoreCase)]
    private static partial Regex UrlStart();

    /// <summary>
    /// O campo traz um texto fixo antes do que se digita ("www.linkedin.com/in/"): o valor que já começa por ele (a URL inteira do
    /// perfil) entra só com o que falta, senão o prefixo aparece duas vezes. Valor que não começa pelo prefixo passa como está.
    /// </summary>
    public static string FitPrefix(PageElement element, string value)
    {
        var prefix = element.Prefix.Trim();
        if (prefix.Length == 0) return value;
        var scheme = Regex.Match(prefix, @"^https?://\s*$", RegexOptions.IgnoreCase);
        if (scheme.Success) return Regex.Replace(value.Trim(), @"^https?://", "", RegexOptions.IgnoreCase);
        var bare = UrlStart().Replace(prefix, "");
        var rest = UrlStart().Replace(value.Trim(), "");
        return bare.Length >= 3 && rest.Length > bare.Length && rest.StartsWith(bare, StringComparison.OrdinalIgnoreCase) ? rest[bare.Length..] : value;
    }

    /// <summary>O site mandou escolher o valor numa lista (autocompletar): digitar não basta, a opção tem de ser clicada.</summary>
    public static bool AsksListChoice(string error) => error.Length > 0 && ListErrorPattern().IsMatch(error);

    /// <summary>
    /// O rótulo lido é uma das opções, não a pergunta: escolha cujo rótulo é igual a uma das próprias opções ("Não" com opções Sim/Não),
    /// ou caixa de marcar cujo rótulo é só "Sim"/"Não". Quem respondesse estaria respondendo a uma pergunta que não viu.
    /// </summary>
    public static bool UnreadableQuestion(PageElement element)
    {
        var label = Fold(element.Label);
        if (label.Length == 0) return false;
        return element.Kind switch
        {
            // Já escolhido e sem erro: não há o que responder (a pergunta ilegível pararia a candidatura à toa).
            "radio" or "select" or "combobox" => !(element.Value.Trim().Length > 0 && element.Error.Length == 0) && element.OptionList.Any(o => Fold(o) == label),
            "checkbox" => label is "sim" or "nao" or "yes" or "no",
            _ => false,
        };
    }

    // Limite de tamanho mostrado sob o campo ("Máx. 1000 caracteres", "0/1000"): o Gupy liga esse texto ao campo como descrição do erro.
    [GeneratedRegex(@"^\s*(?:(?:m[áa]x(?:imo)?|max(?:imum)?|at most|no m[áa]ximo|limite(?: de)?)\.?:?\s*(?<n>\d[\d.]*)\s*(?:caracteres|characters|chars?)|(?<used>\d+)\s*/\s*(?<n>\d[\d.]*)(?:\s*(?:caracteres|characters|chars?))?)\s*\.?\s*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex LengthHint();

    [GeneratedRegex(@"(?:maior|mais|exced\w*|m[áa]x\w*|at most|no more than|less than|more than|exceed\w*|over)\D{0,30}(?<n>\d[\d.]*)\s*(?:caracteres|characters|chars?)", RegexOptions.IgnoreCase)]
    private static partial Regex LimitInError();

    [GeneratedRegex(@"^[\s\-–—]*((please|por favor)[\s,]+)?(selecione|selecionar|escolha|escolher|select|choose|pick)\b[^.]{0,40}$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceholderText();

    /// <summary>"Selecione uma opção" numa lista (select ou caixa personalizada) é o texto de exemplo: o valor dela é vazio.</summary>
    public static string WithoutPlaceholder(string kind, string value) => kind is "select" or "combobox" && PlaceholderText().IsMatch(value) ? "" : value;

    /// <summary>O tamanho máximo que o erro da página diz ("Não deve ser maior que 1000 caracteres" → 1000); <c>null</c> se ele não fala de tamanho.</summary>
    public static int? LengthLimit(string error)
    {
        var match = LimitInError().Match(error);
        return match.Success && int.TryParse(match.Groups["n"].Value.Replace(".", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
    }

    /// <summary>
    /// A resposta cortada para caber no limite, no fim da última frase inteira (ou da última palavra, se não houver frase); igual se já cabe.
    /// </summary>
    public static string FitLength(string text, int limit)
    {
        if (text.Length <= limit) return text;
        var cut = text[..limit];
        // Só pontuação seguida de espaço fecha frase: o ponto de "ASP.NET", "Node.js" ou de um endereço não.
        var sentence = cut.LastIndexOfAny(['.', '!', '?']);
        while (sentence >= 0 && !char.IsWhiteSpace(text[sentence + 1])) sentence = sentence == 0 ? -1 : cut.LastIndexOfAny(['.', '!', '?'], sentence - 1);
        if (sentence >= limit / 2) return cut[..(sentence + 1)].TrimEnd();
        var space = cut.LastIndexOf(' ');
        return (space > 0 ? cut[..space] : cut).TrimEnd(',', ';', ':', ' ');
    }

    /// <summary>
    /// O valor para um campo com tamanho máximo: o navegador cortaria o excesso no meio da frase e sem erro nenhum. Encurta no fim de uma
    /// frase inteira; <c>null</c> quando não há frase que caiba (aí o campo vai para quem sabe reescrever).
    /// </summary>
    public static string? FitMaxLength(PageElement element, string value)
    {
        if (element.MaxLength <= 0 || value.Length <= element.MaxLength) return value;
        // CPF, telefone ou CEP com máscara: só os dígitos cabem; número nunca é cortado.
        if (value.All(c => char.IsDigit(c) || " .-/()+".Contains(c)))
        {
            var digits = string.Concat(value.Where(char.IsDigit));
            return digits.Length <= element.MaxLength ? digits : null;
        }
        var fitted = FitLength(value, element.MaxLength);
        return fitted.Length > 0 && fitted[^1] is '.' or '!' or '?' ? fitted : null;
    }

    /// <summary>
    /// O erro lido da página, sem o aviso de tamanho máximo quando o valor cabe nele: "Máx. 1000 caracteres" sob um campo com "2500"
    /// não é recusa, e tratado como tal o mesmo valor seria escrito de novo a cada passo. Valor maior que o limite continua erro.
    /// </summary>
    public static string RealError(string error, string value)
    {
        var match = LengthHint().Match(error);
        if (!match.Success) return error;
        var limit = int.TryParse(match.Groups["n"].Value.Replace(".", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        return limit > 0 && value.Length <= limit ? "" : error;
    }

    /// <summary>
    /// O telefone do candidato no formato que o campo pede: quando o exemplo do campo comporta o código do país ("55 (00) 00000-0000",
    /// "+1 ..."), o número vai com ele; sem isso a máscara lê o DDD como país. Outros valores e campos passam como estão.
    /// </summary>
    public static string FitPhone(PageElement element, string value, IReadOnlyList<CandidateFact> facts)
    {
        var placeholder = element.Placeholder.Trim();
        var international = placeholder.StartsWith('+') || DigitsOnlyExample().IsMatch(placeholder) && Digits(placeholder).Length >= 12;
        if (element.Kind != "text" || !international || value.Any(char.IsLetter)) return value;
        string Fact(params string[] ids) => Digits(ids.Select(id => facts.FirstOrDefault(f => f.Id == id)?.Value).FirstOrDefault(v => v is not null) ?? "");
        var phone = Fact("cfg:candidate_phone", "ext:phone");
        var code = Fact("cfg:candidate_phone_country_code", "ext:phoneCountryCode");
        if (phone.Length < 8 || code.Length == 0) return value;
        var national = phone.Length >= 12 && phone.StartsWith(code, StringComparison.Ordinal) ? phone[code.Length..] : phone;
        var digits = Digits(value);
        if (digits != national && digits != code + national) return value;
        return (placeholder.StartsWith('+') ? "+" : "") + code + national;
    }

    [GeneratedRegex(@"^[\d\s().-]+$")]
    private static partial Regex DigitsOnlyExample();

    private static string Digits(string text) => new(text.Where(char.IsAsciiDigit).ToArray());

    // Formatos de data que os formulários usam; a mesma data escrita de outro jeito continua sendo o mesmo dado.
    private static readonly string[] DateFormats =
        ["yyyy-MM-dd", "yyyy/MM/dd", "dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy", "dd.MM.yyyy", "d.M.yyyy", "MM/dd/yyyy", "M/d/yyyy"];

    /// <summary>
    /// A versão da IA tem o mesmo dado do fato? Mesmos dígitos (telefone, CPF, CEP), a mesma data em outro formato
    /// (o site pede DD/MM/YYYY e o fato está em ISO) ou todas as palavras dela estão no fato ("São Paulo" de "São Paulo, SP").
    /// Nada novo pode entrar.
    /// </summary>
    public static bool SameData(string proposed, string fact)
    {
        if (proposed.Trim().Length == 0) return false;
        if (SameDate(proposed, fact)) return true;
        if (Aliases(fact).Any(alias => Fold(alias) == Fold(proposed))) return true; // o mesmo país noutra língua
        var digitsProposed = Digits(proposed);
        var digitsFact = Digits(fact);
        var lettersProposed = proposed.Any(char.IsLetter);
        if (!lettersProposed && digitsProposed.Length >= 4) return digitsFact.EndsWith(digitsProposed, StringComparison.Ordinal) || digitsProposed.EndsWith(digitsFact, StringComparison.Ordinal) && digitsFact.Length >= 8;
        var factWords = Words(fact);
        var words = Words(proposed);
        return words.Count > 0 && words.All(factWords.Contains);
    }

    /// <summary>As duas escritas são a mesma data (dia/mês/ano, ISO ou com pontos).</summary>
    public static bool SameDate(string proposed, string fact)
    {
        var left = DateReadings(proposed);
        var right = DateReadings(fact);
        return left.Count > 0 && right.Count > 0 && left.Any(day => right.Contains(day));
    }

    private static List<DateTime> DateReadings(string text)
    {
        var readings = new List<DateTime>();
        foreach (var format in DateFormats)
            if (DateTime.TryParseExact(text.Trim(), format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) && !readings.Contains(value.Date))
                readings.Add(value.Date);
        return readings;
    }

    private static HashSet<string> Words(string text) => Fold(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

    public static string Fold(string text) => FoldRegex().Replace(Text.NormalizeText(text), " ").Trim();

    [GeneratedRegex(@"[^\p{L}\p{N}@.+]+")]
    private static partial Regex FoldRegex();
}
