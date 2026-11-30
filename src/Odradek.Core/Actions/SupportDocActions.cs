using System.Security.Cryptography;
using System.Text;
using Dapper;
using Odradek.Core.Candidate;
using Odradek.Core.Data;

namespace Odradek.Core.Actions;

/// <summary>
/// Documentos de apoio: material que complementa o currículo (relatório de impacto, histórico de projetos, avaliações, planilhas).
/// Só o texto é guardado; o arquivo original não. A análise pela IA entra na fila.
/// </summary>
public sealed class SupportDocActions(Database db)
{
    public const int MaxFileBytes = 5 * 1024 * 1024;
    public const int MaxDocs = 8;

    public static readonly string[] Extensions = ["pdf", "md", "txt", "html", "htm", "csv"];

    /// <summary>Texto do arquivo, sem e-mails e cortado em <see cref="SupportDocAnalysis.MaxTextChars"/>; <c>Truncated</c> diz se passou do teto.</summary>
    public static (string Text, bool Truncated) ExtractText(string kind, byte[] raw)
    {
        string text;
        if (kind == "pdf") text = ResumeActions.ExtractText(raw, int.MaxValue);
        else
        {
            if (Array.IndexOf(raw, (byte)0) >= 0 && !(raw.Length > 1 && raw[0] is 0xFF or 0xFE))
                throw new ActionException("O arquivo não parece ser de texto.");
            text = Decode(raw);
            text = kind switch { "html" or "htm" => Html(text), "csv" => Csv(text), _ => text };
        }
        text = SupportDocAnalysis.Redact(text.Replace("\r\n", "\n").Replace('\r', '\n').Trim());
        if (text.Length < 40) throw new ActionException("O arquivo não tem texto útil.");
        return (Text.Take(text, SupportDocAnalysis.MaxTextChars), text.Length > SupportDocAnalysis.MaxTextChars);
    }

    /// <summary>UTF-8 (ou UTF-16 com BOM); o que não for UTF-8 válido é lido como Latin-1, comum em CSV exportado de planilha.</summary>
    private static string Decode(byte[] raw)
    {
        if (raw.Length > 1 && raw[0] == 0xFF && raw[1] == 0xFE) return Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
        if (raw.Length > 1 && raw[0] == 0xFE && raw[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2);
        try { return new UTF8Encoding(false, true).GetString(raw).TrimStart('﻿'); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(raw); }
    }

    private static string Html(string html)
    {
        var body = System.Text.RegularExpressions.Regex.Replace(html, @"<(script|style)\b[^>]*>.*?</\1\s*>", " ",
            System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        // cada bloco vira uma linha, para as citações não emendarem células e parágrafos
        body = System.Text.RegularExpressions.Regex.Replace(body, @"</(p|div|li|tr|h[1-6]|table|section)\s*>|<br\s*/?>", "\n", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var plain = System.Net.WebUtility.HtmlDecode(Text.StripTags(body));
        return string.Join('\n', plain.Split('\n').Select(l => System.Text.RegularExpressions.Regex.Replace(l, @"[ \t]+", " ").Trim()).Where(l => l.Length > 0));
    }

    /// <summary>Uma linha <c>coluna=valor; …</c> por registro, sem os campos vazios.</summary>
    private static string Csv(string text)
    {
        var firstLine = text.Split('\n', 2)[0];
        var delimiter = new[] { ';', ',', '\t' }.OrderByDescending(d => firstLine.Count(c => c == d)).First();
        var rows = ParseCsv(text, delimiter);
        if (rows.Count < 2) return text;
        var header = rows[0];
        var lines = rows.Skip(1).Select(row => string.Join("; ",
            row.Select((value, i) => (Name: i < header.Count ? header[i].Trim() : $"col{i + 1}", Value: value.Replace('\n', ' ').Trim()))
                .Where(f => f.Value.Length > 0).Select(f => $"{f.Name}={f.Value}")));
        return string.Join('\n', lines.Where(l => l.Length > 0));
    }

    private static List<List<string>> ParseCsv(string text, char delimiter)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"') field.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"' && field.Length == 0) quoted = true;
            else if (c == delimiter) { row.Add(field.ToString()); field.Clear(); }
            else if (c == '\n')
            {
                row.Add(field.ToString().TrimEnd('\r'));
                field.Clear();
                if (row.Any(v => v.Length > 0)) rows.Add(row);
                row = [];
            }
            else field.Append(c);
        }
        row.Add(field.ToString().TrimEnd('\r'));
        if (row.Any(v => v.Length > 0)) rows.Add(row);
        return rows;
    }

    private static string Dedupe(long id) => $"supportdoc:{id}";

    private long Enqueue(long id) =>
        new QueueActions(db).Enqueue(QueueActions.KindSupportDoc, [new("doc_id", id), new("requested_at", Clock.NowIso())], Dedupe(id));

    private void CancelActive(long id)
    {
        List<long> actives;
        using (var connection = db.Open())
            actives = connection.Query<long>("SELECT id FROM queue_jobs WHERE kind=@kind AND status IN ('pending','running','retry_wait') AND payload LIKE @like",
                new { kind = QueueActions.KindSupportDoc, like = $"%\"{Dedupe(id)}\"%" }).ToList();
        var queue = new QueueActions(db);
        foreach (var job in actives) queue.Cancel(job);
    }

    private string Done(string message)
    {
        new EventLogStore(db).Add("info", "resume", message);
        db.Bus.Publish(new ResumesChanged());
        return message;
    }

    /// <summary>Guarda o texto e enfileira a análise. Um arquivo com o mesmo nome substitui o anterior. Devolve a mensagem para a tela.</summary>
    public string Upload(string filename, byte[] raw)
    {
        filename = Path.GetFileName(filename ?? "").Trim();
        var kind = Path.GetExtension(filename).TrimStart('.').ToLowerInvariant();
        if (!Extensions.Contains(kind)) throw new ActionException("Envie um arquivo PDF, MD, TXT, HTML ou CSV.");
        if (raw.Length > MaxFileBytes) throw new ActionException("Documento maior que 5 MB.");
        if (kind == "pdf" && !(raw.Length > 4 && raw.AsSpan(0, 4).SequenceEqual("%PDF"u8))) throw new ActionException("Envie um arquivo PDF válido.");
        var digest = Convert.ToHexStringLower(SHA256.HashData(raw));
        var title = Text.Take(Path.GetFileNameWithoutExtension(filename), 120);

        long? same, replaced;
        int count;
        using (var connection = db.Open())
        {
            same = connection.ExecuteScalar<long?>("SELECT id FROM support_docs WHERE sha256=@digest AND status='ok' LIMIT 1", new { digest });
            replaced = connection.ExecuteScalar<long?>("SELECT id FROM support_docs WHERE filename=@filename LIMIT 1", new { filename });
            count = connection.ExecuteScalar<int>("SELECT COUNT(*) FROM support_docs");
        }
        if (same is not null) return Done($"“{filename}”: o mesmo conteúdo já foi analisado. Use «Reanalisar» para refazer.");
        if (replaced is null && count >= MaxDocs) throw new ActionException($"Limite de {MaxDocs} documentos de apoio. Remova um antes de enviar outro.");

        var (text, truncated) = ExtractText(kind, raw);
        var message = "Texto salvo. Análise da IA enfileirada." + (truncated ? $" Só os primeiros {SupportDocAnalysis.MaxTextChars} caracteres serão usados." : "");
        long id;
        using (var connection = db.Open())
        {
            if (replaced is { } existing)
            {
                // a análise antiga continua em uso até a nova ficar pronta
                connection.Execute(
                    "UPDATE support_docs SET title=@title, kind=@kind, sha256=@digest, extracted_text=@text, status='pending', error='', message=@message WHERE id=@existing",
                    new { title, kind, digest, text, message, existing });
                id = existing;
            }
            else
                id = connection.ExecuteScalar<long>(
                    @"INSERT INTO support_docs(title,filename,kind,sha256,extracted_text,status,message,created_at)
                      VALUES(@title,@filename,@kind,@digest,@text,'pending',@message,@now) RETURNING id",
                    new { title, filename, kind, digest, text, message, now = Clock.NowIso() });
        }
        CancelActive(id);
        var queueId = Enqueue(id);
        return Done($"“{filename}”: {message} Job de fila #{queueId}.");
    }

    public string Reanalyze(long id)
    {
        int rows;
        using (var connection = db.Open())
            rows = connection.Execute("UPDATE support_docs SET status='pending', error='', message='Reanálise na fila.' WHERE id=@id", new { id });
        if (rows == 0) throw new ActionException("Documento não encontrado.");
        CancelActive(id);
        var queueId = Enqueue(id);
        return Done($"Reanálise do documento enfileirada (job #{queueId}). Acompanhe em Filas/Logs.");
    }

    /// <summary>Liga ou desliga o uso do documento pela IA, sem apagar a análise.</summary>
    public string SetEnabled(long id, bool enabled)
    {
        using (var connection = db.Open())
            if (connection.Execute("UPDATE support_docs SET enabled=@enabled WHERE id=@id", new { enabled = enabled ? 1 : 0, id }) == 0)
                throw new ActionException("Documento não encontrado.");
        return Done(enabled ? "Documento volta a ser usado pela IA." : "Documento deixa de ser usado pela IA.");
    }

    public string Delete(long id)
    {
        CancelActive(id);
        using (var connection = db.Open())
            if (connection.Execute("DELETE FROM support_docs WHERE id=@id", new { id }) == 0) throw new ActionException("Documento não encontrado.");
        return Done("Documento removido.");
    }
}
