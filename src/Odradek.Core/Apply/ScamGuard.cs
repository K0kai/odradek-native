using System.Text.RegularExpressions;

namespace Odradek.Core.Apply;

/// <summary>
/// Sinais de golpe que param a candidatura: empresa ou domínio na lista de bloqueio, pedido de taxa ou compra, pedido de dados bancários.
/// CPF e RG não bloqueiam (vagas legítimas pedem).
/// </summary>
public static partial class ScamGuard
{
    public const string SettingKey = "apply_blocklist";
    public const string Marker = "BLOQUEADA";

    // Cobrança dirigida ao candidato: "pague", "taxa de inscrição", "compre o seu equipamento".
    [GeneratedRegex(@"\btaxa de (inscri[çc][ãa]o|cadastro|matr[íi]cula|sele[çc][ãa]o|treinamento|admiss[ãa]o|candidatura)\b|\b(pague|pagar|pagamento|dep[óo]sito|transfira)\b[^.!?\n]{0,60}\b(para (se )?(candidatar|participar|garantir|come[çc]ar|iniciar)|a (sua )?vaga)\b|\b(voc[êe]|candidato)\b[^.!?\n]{0,40}\b(dever[áa]|precisa|ter[áa] (de|que))\s+(comprar|adquirir|pagar)\b|\b(compre|adquira) (o |seu |o seu )?(kit|equipamento|material|curso)\b|\b(application|registration|processing|training|placement|onboarding) fee\b|\bpay\b[^.!?\n]{0,40}\b(fee|deposit)\b|\b(you (will )?(need|have|are required|must) (to )?|please )(purchase|buy)\b[^.!?\n]{0,40}\b(equipment|laptop|kit|software|materials)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Charge();

    // "Nunca cobramos taxa" e "damos auxílio para comprar equipamento" não são cobrança.
    [GeneratedRegex(@"\b(n[ãa]o|nunca|jamais|sem|never|not|no|without|won'?t|don'?t|against|proibid\w*|contr[áa]ri\w*|aux[íi]lio|ajuda de custo|reembols\w*|reimburs\w*|allowance|stipend|budget|we (will )?(provide|pay|cover))\b", RegexOptions.IgnoreCase)]
    private static partial Regex Disclaimer();

    [GeneratedRegex(@"dados banc[áa]rios|conta banc[áa]ria|ag[êe]ncia e conta|n[úu]mero da conta|n[úu]mero do cart[ãa]o|cart[ãa]o de cr[ée]dito|chave pix|\bcvv\b|\biban\b|routing number|bank (account|details)|(credit|debit) card|card number", RegexOptions.IgnoreCase)]
    private static partial Regex BankData();

    [GeneratedRegex(@"\b(envie|enviar|informe|informar|send|provide|share)\b[^.!?\n]{0,30}\b(seus? |your )(dados banc[áa]rios|conta banc[áa]ria|cart[ãa]o|bank (account|details)|(credit|debit) card)", RegexOptions.IgnoreCase)]
    private static partial Regex BankRequestText();

    [GeneratedRegex(@"experi[êe]ncia|experience|conhecimento|knowledge", RegexOptions.IgnoreCase)]
    private static partial Regex AboutSkill();

    /// <summary>O item da lista que barra esta empresa ou este endereço (um por linha ou separados por vírgula); vazio = nenhum.</summary>
    public static string Listed(string? blocklist, string company, string url)
    {
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host.ToLowerInvariant() : "";
        var name = ActionValidator.Fold(company).Trim();
        foreach (var item in (blocklist ?? "").Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var entry = item.ToLowerInvariant();
            if (entry.Contains('.') && !entry.Contains(' ') ? host == entry || host.EndsWith("." + entry, StringComparison.Ordinal) : name == ActionValidator.Fold(item).Trim())
                return item;
        }
        return "";
    }

    /// <summary>O trecho que cobra do candidato ou pede dados bancários; vazio = nenhum.</summary>
    public static string Request(string text)
    {
        foreach (var sentence in text.Replace("<br>", "\n").Split(['.', '!', '?', '\n'], StringSplitOptions.RemoveEmptyEntries))
            if ((Charge().IsMatch(sentence) || BankRequestText().IsMatch(sentence)) && !Disclaimer().IsMatch(sentence))
                return Text.Take(sentence.Trim(), 120);
        return "";
    }

    /// <summary>Como <see cref="Request(string)"/>, mais um campo do formulário que pede conta ou cartão.</summary>
    public static string Request(PageSnapshot page) =>
        Request(page.Text) is { Length: > 0 } said ? said
        : page.Elements.FirstOrDefault(e => e.Kind is "text" or "textarea" or "combobox" or "select"
            && BankData().IsMatch(e.Label) && !AboutSkill().IsMatch(e.Label)) is { } field ? Text.Take(field.Label, 120) : "";
}
