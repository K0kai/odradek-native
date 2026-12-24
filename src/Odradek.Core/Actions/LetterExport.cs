using System.Globalization;
using System.Text;
using Dapper;
using Odradek.Core.Data;

namespace Odradek.Core.Actions;

/// <summary>
/// Exporta a carta de apresentação em TXT (UTF-8) ou PDF. O PDF é gerado à mão (A4, Helvetica, margens de 54 pt, corpo 11/16 pt, quebra de linha
/// e paginação) para não depender de pacote novo. Acentos do português e a pontuação comum vão em WinAnsi; o que não couber vira "?".
/// </summary>
public static class LetterExport
{
    public static string? LoadBody(Database db, long jobId)
    {
        using var connection = db.Open();
        var body = connection.QueryFirstOrDefault<string?>("SELECT body FROM cover_letters WHERE job_id=@jobId", new { jobId });
        return string.IsNullOrWhiteSpace(body) ? null : body;
    }

    public static byte[] Txt(string body) => new UTF8Encoding(false).GetBytes(body);

    // Larguras da Helvetica (1/1000 de em) para ASCII 32..126; letras acentuadas usam a largura da letra base.
    private static readonly int[] Widths =
    [
        278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278, 556, 556, 556, 556, 556, 556, 556, 556, 556, 556,
        278, 278, 584, 584, 584, 556, 1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778, 667, 778, 722, 667,
        611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556, 333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833,
        556, 556, 556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584,
    ];

    private static readonly Dictionary<char, byte> WinAnsiExtras = new()
    {
        ['€'] = 0x80, ['‚'] = 0x82, ['ƒ'] = 0x83, ['„'] = 0x84, ['…'] = 0x85, ['†'] = 0x86, ['‡'] = 0x87, ['ˆ'] = 0x88, ['‰'] = 0x89, ['Š'] = 0x8A,
        ['‹'] = 0x8B, ['Œ'] = 0x8C, ['Ž'] = 0x8E, ['‘'] = 0x91, ['’'] = 0x92, ['“'] = 0x93, ['”'] = 0x94, ['•'] = 0x95, ['–'] = 0x96, ['—'] = 0x97,
        ['˜'] = 0x98, ['™'] = 0x99, ['š'] = 0x9A, ['›'] = 0x9B, ['œ'] = 0x9C, ['ž'] = 0x9E, ['Ÿ'] = 0x9F,
    };

    private static byte Encode(char c)
    {
        if (c is >= ' ' and <= '~') return (byte)c;
        if (c is >= ' ' and <= 'ÿ') return (byte)c;
        if (c == ' ') return 0x20;
        return WinAnsiExtras.TryGetValue(c, out var b) ? b : (byte)'?';
    }

    private static readonly Dictionary<char, char> BaseLetter = BuildBaseLetters();

    private static Dictionary<char, char> BuildBaseLetters()
    {
        var map = new Dictionary<char, char>();
        for (var c = 'À'; c <= 'ÿ'; c++)
        {
            var decomposed = c.ToString().Normalize(NormalizationForm.FormD);
            if (decomposed.Length > 1 && decomposed[0] < 128) map[c] = decomposed[0];
        }
        return map;
    }

    private static readonly int[] BoldWidths =
    [
        278, 333, 474, 556, 556, 889, 722, 238, 333, 333, 389, 584, 278, 333, 278, 278, 556, 556, 556, 556, 556, 556, 556, 556, 556, 556,
        333, 333, 584, 584, 584, 611, 975, 722, 722, 722, 722, 667, 611, 778, 722, 278, 556, 722, 611, 833, 722, 778, 667, 778, 722, 667,
        611, 722, 667, 944, 667, 667, 611, 333, 278, 333, 584, 556, 333, 556, 611, 556, 611, 556, 333, 611, 611, 278, 278, 556, 278, 889,
        611, 611, 611, 611, 389, 556, 333, 611, 556, 778, 556, 556, 500, 389, 280, 389, 584,
    ];

    private static double Width(char c, double size, bool bold = false)
    {
        var ch = BaseLetter.TryGetValue(c, out var b) ? b : c;
        var units = ch is >= ' ' and <= '~' ? (bold ? BoldWidths : Widths)[ch - ' '] : 556;
        return units * size / 1000.0;
    }

    private static List<string> WrapLine(string line, double size, double maxWidth, bool bold = false)
    {
        var lines = new List<string>();
        var current = new StringBuilder();
        double width = 0;
        foreach (var word in line.Split(' '))
        {
            var wordWidth = word.Sum(c => Width(c, size, bold));
            var space = current.Length > 0 ? Width(' ', size, bold) : 0;
            if (current.Length > 0 && width + space + wordWidth > maxWidth) { lines.Add(current.ToString()); current.Clear(); width = 0; space = 0; }
            if (wordWidth > maxWidth) // palavra maior que a linha: quebra por caracteres
            {
                foreach (var c in word)
                {
                    var w = Width(c, size, bold);
                    if (width + w > maxWidth && current.Length > 0) { lines.Add(current.ToString()); current.Clear(); width = 0; }
                    current.Append(c); width += w;
                }
                continue;
            }
            if (current.Length > 0) { current.Append(' '); width += space; }
            current.Append(word); width += wordWidth;
        }
        lines.Add(current.ToString());
        return lines;
    }

    private static void Escape(StringBuilder sb, string text)
    {
        foreach (var c in text)
        {
            var b = Encode(c);
            if (b is (byte)'(' or (byte)')' or (byte)'\\') sb.Append('\\').Append((char)b);
            else if (b is < 32 or > 126) sb.Append('\\').Append(Convert.ToString(b, 8).PadLeft(3, '0'));
            else sb.Append((char)b);
        }
    }

    /// <summary>
    /// Linha já com o estilo: <c>Before</c> é o espaço extra acima dela; <c>Bullet</c> recua o texto com marcador; <c>Right</c> vai alinhado à
    /// direita na primeira linha; <c>Rule</c> traça um fio abaixo; <c>Keep</c> é o espaço que precisa sobrar na página para ela começar ali.
    /// </summary>
    private sealed record Styled(string Text, double Size = 11, bool Bold = false, double Before = 0, bool Bullet = false, string Right = "",
        bool Accent = false, bool Muted = false, bool Rule = false, double Keep = 0);

    private const string AccentColor = "0.11 0.27 0.45", MutedColor = "0.35 0.35 0.35";

    public static byte[] Pdf(string body, string title = "Cover letter") =>
        Render(SplitLines(body).Select(line => new Styled(line)), title);

    /// <summary>
    /// Currículo em uma coluna com texto real (o que o ATS lê): a 1ª linha é o nome, depois o objetivo (se houver) e o contato; títulos de seção
    /// ganham cor e fio; o cabeçalho de cada emprego ("Cargo | Empresa | datas") vira cargo e datas numa linha e a empresa na outra; "- " vira marcador.
    /// </summary>
    public static byte[] ResumePdf(string body, string title = "Resume")
    {
        var lines = SplitLines(body.Trim()).Select(l => l.Trim()).ToList();
        var headings = Candidate.ResumeProfile.SplitSections(body.Trim()).Where(s => s.Kind != "header").Select(s => s.Title).ToHashSet();
        var styled = new List<Styled>();
        var inExperience = false;
        var inHeader = true;
        foreach (var (text, i) in lines.Select((l, i) => (l, i)))
        {
            if (i == 0) styled.Add(new Styled(text, 22, true, Accent: true));
            else if (headings.Contains(text.Trim(':')))
            {
                inHeader = false;
                inExperience = text.Contains("Experi", StringComparison.OrdinalIgnoreCase);
                styled.Add(new Styled(text.Trim(':'), 12, true, 2, Accent: true, Rule: true, Keep: 70));
            }
            else if (inHeader && (text.StartsWith("Objetivo:") || text.StartsWith("Objective:")))
                styled.Add(new Styled(text, 12, Before: -6, Muted: true));
            // Contato: dados pessoais numa linha e os endereços na outra, sem marcador solto na quebra.
            else if (inHeader)
                foreach (var row in text.Split(" | ").Chunk(3)) styled.Add(new Styled(string.Join("  •  ", row), 9.5, Muted: true));
            else if (text.Length == 0) styled.Add(new Styled("", 5));
            else if (text.StartsWith("- ")) styled.Add(new Styled(text[2..], 10.5, Bullet: true));
            else if (inExperience && text.Split(" | ") is { Length: > 1 } parts)
            {
                var dated = parts.Length > 2 || parts[^1].Any(char.IsAsciiDigit);
                styled.Add(new Styled(parts[0], 11, true, styled[^1].Rule ? 0 : 3, Right: dated ? parts[^1] : "", Keep: 50));
                var employer = string.Join(" | ", parts[1..(dated ? ^1 : ^0)]);
                if (employer.Length > 0) styled.Add(new Styled(employer, 10.5, Muted: true));
            }
            else styled.Add(new Styled(text, 10.5, Before: text.StartsWith("Ferramentas:") || text.StartsWith("Tools:") ? 4 : 0));
        }
        return Render(styled, title, 46);
    }

    private static IEnumerable<string> SplitLines(string body) => body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static byte[] Render(IEnumerable<Styled> lines, string title, double margin = 54)
    {
        const double pageWidth = 595.28, pageHeight = 841.89, blank = 12, indent = 12;
        var pages = new List<StringBuilder>();
        StringBuilder? page = null;
        double y = 0;
        void NewPage()
        {
            page = new StringBuilder();
            pages.Add(page);
            y = pageHeight - margin - 11;
        }
        string N(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
        void Show(string text, double x, Styled line, bool bold)
        {
            page!.Append("BT /").Append(bold ? "F2" : "F1").Append(' ').Append(N(line.Size)).Append(" Tf ");
            if (line.Accent || line.Muted) page.Append(line.Accent ? AccentColor : MutedColor).Append(" rg ");
            page.Append(N(x)).Append(' ').Append(N(y)).Append(" Td (");
            Escape(page, text);
            page.Append(") Tj ET\n");
            // A cor vale para o que vier depois: volta ao preto.
            if (line.Accent || line.Muted) page.Append("0 g\n");
        }
        NewPage();
        foreach (var line in lines)
        {
            if (line.Text.Trim().Length == 0)
            {
                // Linha em branco do corpo (carta) ocupa 12 pt; no currículo vem com o tamanho do respiro.
                y -= line.Size < 11 ? line.Size : blank;
                if (y < margin) NewPage();
                continue;
            }
            var leading = Math.Round(line.Size * (line.Bullet || line.Muted ? 14.5 : 16) / 11, 2);
            y -= line.Before + Math.Max(0, line.Size - 11);
            if (y - line.Keep < margin && line.Keep > 0) NewPage();
            var x = margin + (line.Bullet ? indent : 0);
            var rightWidth = line.Right.Sum(c => Width(c, line.Size));
            var width = pageWidth - margin - x - (rightWidth > 0 ? rightWidth + 12 : 0);
            var first = true;
            foreach (var piece in WrapLine(line.Text.Replace('\t', ' '), line.Size, width, line.Bold))
            {
                if (y < margin) NewPage();
                if (first && line.Bullet) Show("•", margin + 2, line, false);
                Show(piece, x, line, line.Bold);
                if (first && rightWidth > 0) Show(line.Right, pageWidth - margin - rightWidth, line with { Muted = true }, false);
                first = false;
                y -= leading;
            }
            if (!line.Rule) continue;
            page!.Append(AccentColor).Append(" RG 0.8 w ").Append(N(margin)).Append(' ').Append(N(y + leading - 5)).Append(" m ")
                .Append(N(pageWidth - margin)).Append(' ').Append(N(y + leading - 5)).Append(" l S\n");
            y -= 3;
        }

        // objetos: 1 catálogo, 2 páginas, 3 fonte, 4 info, 5 fonte em negrito, depois (página, conteúdo) por página
        var objects = new List<string>();
        var kids = string.Join(' ', Enumerable.Range(0, pages.Count).Select(i => $"{6 + 2 * i} 0 R"));
        objects.Add("<< /Type /Catalog /Pages 2 0 R >>");
        objects.Add($"<< /Type /Pages /Kids [{kids}] /Count {pages.Count} >>");
        objects.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var info = new StringBuilder("<< /Title (");
        Escape(info, title);
        objects.Add(info.Append(") >>").ToString());
        objects.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>");
        for (var i = 0; i < pages.Count; i++)
        {
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {pageWidth.ToString(CultureInfo.InvariantCulture)} {pageHeight.ToString(CultureInfo.InvariantCulture)}] /Resources << /Font << /F1 3 0 R /F2 5 0 R >> >> /Contents {7 + 2 * i} 0 R >>");
            var content = pages[i].ToString();
            objects.Add($"<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n{content}endstream");
        }

        using var output = new MemoryStream();
        void Write(string s) => output.Write(Encoding.ASCII.GetBytes(s));
        Write("%PDF-1.4\n");
        var offsets = new List<long>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(output.Position);
            Write($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = output.Position;
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R /Info 4 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }
}
