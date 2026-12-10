using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Odradek.Core;
using Odradek.Core.Data;

namespace Odradek.App;

/// <summary>Textos e datas das telas, no mesmo formato do painel React (pt-BR, fuso de Brasília).</summary>
public static class Format
{
    private static readonly TimeZoneInfo Brasilia = FindBrasilia();
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    private static TimeZoneInfo FindBrasilia()
    {
        foreach (var id in new[] { "America/Sao_Paulo", "E. South America Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (TimeZoneNotFoundException) { }
        }
        return TimeZoneInfo.Utc;
    }

    /// <summary>"24/11 00:51:10" para a lista de logs.</summary>
    /// <summary>
    /// A mensagem técnica de uma coleta ("Busca concluída: 0 vaga(s) nova(s). Avisos: apify: RuntimeError Auto-apply: 29 vaga(s) enfileirada(s)… worker(s)…")
    /// em uma frase curta; a contagem já aparece em outra coluna e o texto completo fica na dica.
    /// </summary>
    public static string RunSummary(string message)
    {
        var parts = new List<string>();
        var warning = System.Text.RegularExpressions.Regex.Match(message, @"Avisos?:\s*(\w+):\s*(\w+)");
        if (warning.Success) parts.Add($"{warning.Groups[1].Value} falhou ({warning.Groups[2].Value})");
        var queued = System.Text.RegularExpressions.Regex.Match(message, @"(\d+) vaga\(s\) enfileirada\(s\) para triagem");
        if (queued.Success) parts.Add($"{queued.Groups[1].Value} na fila de triagem");
        else if (message.Contains("nenhuma vaga nova para enfileirar", StringComparison.Ordinal)) parts.Add("nenhuma vaga nova para a triagem");
        if (parts.Count == 0)
        {
            var rest = System.Text.RegularExpressions.Regex.Replace(message, @"^Busca concluída:\s*\d+ vaga\(s\) nova\(s\)\.?\s*", "").Trim();
            if (rest.Length > 0) parts.Add(rest);
        }
        return string.Join(" · ", parts);
    }

    /// <summary>"169" → "3 min"; abaixo de um minuto e meio, em segundos.</summary>
    public static string WaitText(int seconds) => seconds < 90 ? $"{Math.Max(1, seconds)} s" : $"{(int)Math.Round(seconds / 60.0)} min";

    /// <summary>"nenhum modelo respondeu (modelo: HTTP 429; …)" → o motivo em português, com o código entre parênteses para quem for investigar.</summary>
    public static string ProviderReason(string reason)
    {
        var code = System.Text.RegularExpressions.Regex.Match(reason, @"HTTP (\d{3})");
        if (code.Success)
        {
            var text = code.Groups[1].Value switch
            {
                "429" => "sem cota agora", "410" => "modelo removido pelo provedor", "404" => "modelo não encontrado", "402" => "sem créditos",
                "401" or "403" => "chave recusada", "400" => "pedido recusado", var c when c.StartsWith('5') => "provedor fora do ar", _ => "",
            };
            if (text.Length > 0) return $"{text} ({code.Groups[1].Value})";
        }
        var skipped = System.Text.RegularExpressions.Regex.Match(reason, @"pulado: pedido de ~(\d+) tokens passa do contexto \((\d+)\)");
        if (skipped.Success) return $"pulado: texto grande demais para este modelo (cabem {skipped.Groups[2].Value} tokens)";
        if (reason.Contains("cancel", StringComparison.OrdinalIgnoreCase) || reason.Contains("timeout", StringComparison.OrdinalIgnoreCase)) return $"demorou demais ({reason})";
        return reason;
    }

    /// <summary>Último passo de um item com falha, em uma frase para a linha da lista; o texto técnico completo fica no histórico do detalhe.</summary>
    public static string QueueFailureHint(string step)
    {
        if (step.Contains("AiUnavailable", StringComparison.OrdinalIgnoreCase) || step.Contains("IA indisponível", StringComparison.OrdinalIgnoreCase))
        {
            var retry = System.Text.RegularExpressions.Regex.Match(step, @"retry em ~(\d+)s");
            return retry.Success ? $"IA sem resposta · nova tentativa em {WaitText(int.Parse(retry.Groups[1].Value))}" : "IA sem resposta";
        }
        return ProgressTimes(step);
    }

    /// <summary>O nome de cada status em toda a tela (o mesmo no detalhe, no Início e nas pílulas de Vagas). Os rótulos do Core ficam nos registros e nos logs.</summary>
    public static string StatusLabel(string key) => key switch
    {
        "new" => "Nova", "review" => "Em triagem", "worth" => "Para revisar", "saved" => "Salva", "prepared" => "Carta preparada",
        "applied" => "Candidatada", "ignored" => "Ignorada", "blocked" => "Envio indisponível", _ => key,
    };

    public static string? LogTime(string? value) =>
        Clock.TryParse(value, out var utc) ? TimeZoneInfo.ConvertTimeFromUtc(utc, Brasilia).ToString("dd/MM HH:mm:ss", CultureInfo.InvariantCulture) : value;

    /// <summary>A linha de log como vai para a área de transferência: data, nível, fonte e mensagem.</summary>
    public static string LogLine(LogEntry entry) => $"{LogTime(entry.CreatedAt)}  {entry.Level}  {entry.Source}  {entry.Message}";

    /// <summary>A vaga em texto puro, para colar fora do app: cabeçalho, link, análise, descrição e carta (o que houver).</summary>
    public static string Job(JobRecord job)
    {
        var nl = Environment.NewLine;
        var sb = new StringBuilder(job.Title);
        sb.Append(nl).Append($"{job.Company} · {job.Location} · {SourceName(job.Source)}");
        sb.Append(nl).Append("Status: ").Append(StatusLabel(job.Status));
        if (job.MatchScore is { } score) sb.Append(" · nota ").Append(score);
        if (job.Url.Length > 0) sb.Append(nl).Append("Link: ").Append(job.Url);
        if (job.ContactEmails.Count > 0) sb.Append(nl).Append("Contato: ").Append(string.Join(", ", job.ContactEmails));
        if (job.Assessment is { } a) sb.Append(nl).Append(nl).Append(Assessment(a));
        if (job.Description.Trim().Length > 0) sb.Append(nl).Append(nl).Append("Descrição da vaga").Append(nl).Append(job.Description.Trim());
        if (job.HasCoverLetter) sb.Append(nl).Append(nl).Append("Carta de apresentação").Append(nl).Append(job.CoverLetter.Trim());
        return sb.ToString();
    }

    /// <summary>"14:05:10" no fuso de Brasília.</summary>
    public static string Time(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, Brasilia).ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static readonly Regex ProgressStamp = new(@"^\d{2}:\d{2}:\d{2}(?= )", RegexOptions.Multiline);

    /// <summary>
    /// O andamento de um item da fila é gravado com a hora em UTC no começo de cada linha: na tela ela sai no fuso de Brasília.
    /// Só o começo da linha muda; uma hora citada no meio da mensagem fica como está.
    /// </summary>
    public static string ProgressTimes(string text) => ProgressStamp.Replace(text, match =>
        TimeSpan.TryParseExact(match.Value, "c", CultureInfo.InvariantCulture, out var time) ? Time(DateTime.UtcNow.Date + time) : match.Value);

    /// <summary>"512 KB", "1,5 MB", "2,25 GB" (1 KB = 1024 bytes, como o Explorer do Windows).</summary>
    public static string Bytes(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.##", PtBr) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.#", PtBr) + " MB",
        >= 1L << 10 => (bytes / (double)(1L << 10)).ToString("0", PtBr) + " KB",
        _ => $"{bytes} B",
    };

    /// <summary>"8.432"</summary>
    public static string Number(long value) => value.ToString("N0", PtBr);

    /// <summary>"23 de nov. de 2026, 14:05" (como o <c>formatDate</c> do painel); sem data devolve "Sem data".</summary>
    public static string Date(string? value, bool full = false)
    {
        if (string.IsNullOrEmpty(value)) return "Sem data";
        if (!Clock.TryParse(value, out var utc)) return value;
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, Brasilia);
        return local.ToString(full ? "dd 'de' MMM 'de' yyyy HH:mm" : "dd 'de' MMM 'de' yyyy", PtBr);
    }

    public static readonly IReadOnlyDictionary<string, string> QueueKinds = new Dictionary<string, string>
    {
        ["resume_analysis"] = "Análise de currículo", ["job_apply"] = "Triagem de vaga", ["support_doc_analysis"] = "Análise de documento de apoio",
        ["worth_reverify"] = "Verificação de vaga", ["linkedin_apply"] = "Candidatura por navegador",
    };

    public static readonly IReadOnlyDictionary<string, string> QueueStatuses = new Dictionary<string, string>
    {
        ["pending"] = "Pendente", ["running"] = "Executando", ["retry_wait"] = "Aguardando nova tentativa",
        ["succeeded"] = "Concluído", ["failed"] = "Falhou", ["cancelled"] = "Cancelado",
    };

    public static string Kind(string kind) => QueueKinds.TryGetValue(kind, out var label) ? label : kind;
    public static string QueueStatus(string status) => QueueStatuses.TryGetValue(status, out var label) ? label : status;

    private static string Mark(string status) => status switch
    {
        "met" => "✓", "transferable" => "⇄", "partial" => "½", "unmet" => "✗", _ => "?",
    };

    /// <summary>Checklist "Por que esta nota" em texto (porte do <c>AssessmentView</c>); as citações vão numa linha recuada.</summary>
    public static string Assessment(Assessment a)
    {
        var nl = Environment.NewLine;
        var sb = new StringBuilder();
        sb.Append($"Por que esta nota — trilha {(a.Track == "transferable" ? "secundária" : "principal")}");
        if (a.InflatedPosting) sb.Append(" · anúncio inflado");
        sb.Append(nl).Append($"Cobertura dos obrigatórios essenciais: {Math.Round(a.MustCov * 100):0}% (mínimo {Math.Round(a.Threshold * 100):0}%).");
        foreach (var block in a.Blocks) sb.Append(nl).Append("Bloqueio: ").Append(block);

        void Section(string title, IEnumerable<AssessmentItem> items)
        {
            var list = items.ToList();
            if (list.Count == 0) return;
            sb.Append(nl).Append(nl).Append(title);
            foreach (var item in list)
            {
                var inflated = item.Realism == "inflated";
                sb.Append(nl).Append("  ").Append(Mark(item.Status)).Append(' ').Append(item.Text);
                if (inflated) sb.Append(" — desconsiderado: ").Append(item.RealismReason.Length > 0 ? item.RealismReason : "incoerente com o próprio anúncio");
                else if (item.Bridge.Length > 0) sb.Append(" — ").Append(item.Bridge);
                if (item.Note.Length > 0) sb.Append(nl).Append("      Aviso: ").Append(item.Note);
                if (item.ResumeQuote.Length > 0) sb.Append(nl).Append("      Currículo: “").Append(item.ResumeQuote).Append('”');
                if (item.JobQuote.Length > 0) sb.Append(nl).Append("      Vaga: “").Append(item.JobQuote).Append('”');
            }
        }

        Section("Obrigatórios", a.Requirements.Where(i => i.Kind == "must"));
        Section("O que a pessoa vai fazer", a.Responsibilities);
        Section("Desejáveis", a.Requirements.Where(i => i.Kind != "must"));
        if (a.Objections.Count > 0)
        {
            sb.Append(nl).Append(nl).Append("Revisão cética");
            foreach (var o in a.Objections) sb.Append(nl).Append("  ! ").Append(o.Reason).Append(" (").Append(o.Severity).Append(')');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Nome curto da fonte para o cartão: "Apify:LinkedIn Jobs: Desenvolvedor Full Stack (24h, lote 1)" → "LinkedIn Jobs"; "Remote OK" fica como está.
    /// </summary>
    public static string SourceName(string? source)
    {
        var text = (source ?? "").Trim();
        if (text.StartsWith("Apify:", StringComparison.OrdinalIgnoreCase)) text = text[6..].Split(':')[0].Trim();
        return text.Length > 0 ? text : "Apify";
    }

    /// <summary>Abre só endereços http(s) no navegador padrão; qualquer outra coisa é ignorada.</summary>
    public static bool OpenInBrowser(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return false;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); return true; }
        catch (Exception) { return false; }
    }
}
