using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Boekhouding.Api.Domain;

/// <summary>
/// Minimal, dependency-free PDF 1.4 writer for text-only invoices (Helvetica, WinAnsiEncoding), over as many A4 pages as needed.
/// Output is deterministic for the same input, so an issued invoice can be re-rendered and its hash
/// compared. No external PDF library means no licence or native font dependency in the first release.
/// </summary>
public sealed class SimplePdf
{
    private readonly List<(float Size, bool Bold, string Text)> _lines = [];
    public string Title { get; init; } = "";
    public DateTimeOffset Created { get; init; }
    /// <summary>Optional logo, top right of the first page, at most LogoMaxWidth × LogoMaxHeight points.</summary>
    public PdfImage? Logo { get; init; }
    public const float LogoMaxWidth = 150, LogoMaxHeight = 60, LogoTop = 812;

    public SimplePdf Line(string text, float size = 10, bool bold = false) { _lines.Add((size, bold, text)); return this; }
    public SimplePdf Space() => Line("");

    static string Encode(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s)
        {
            if (ch == '€') sb.Append("\\200");
            else if (ch is '(' or ')' or '\\') sb.Append('\\').Append(ch);
            else if (ch is >= ' ' and <= '~') sb.Append(ch);
            else if (ch is >= ' ' and <= 'ÿ') sb.Append('\\').Append(Convert.ToString(ch, 8).PadLeft(3, '0'));
            else if (ch is '–' or '—' or '−') sb.Append('-');
            else if (ch == '×') sb.Append("\\327");
            else sb.Append('?');
        }
        return sb.ToString();
    }

    // A4 in points; text between the margins. Continuation pages repeat the title; page numbers only when there is more than one page.
    const float PageWidth = 595, PageHeight = 842, Left = 50, Top = 800, Bottom = 60, FooterY = 30;
    public const float TextWidth = PageWidth - 2 * Left;

    // Helvetica and Helvetica-Bold advance widths (Adobe AFM, 1/1000 em) for ' '..'~'. Other characters count as 600,
    // wider than most, so a wrapped line never runs past the margin.
    static readonly short[] Regular =
    [
        278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278, 556, 556, 556, 556, 556, 556, 556, 556, 556, 556,
        278, 278, 584, 584, 584, 556, 1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778, 667, 778, 722, 667,
        611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556, 333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833,
        556, 556, 556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584,
    ];
    static readonly short[] Bold =
    [
        278, 333, 474, 556, 556, 889, 722, 238, 333, 333, 389, 584, 278, 333, 278, 278, 556, 556, 556, 556, 556, 556, 556, 556, 556, 556,
        333, 333, 584, 584, 584, 611, 975, 722, 722, 722, 722, 667, 611, 778, 722, 278, 556, 722, 611, 833, 722, 778, 667, 778, 722, 667,
        611, 722, 667, 944, 667, 667, 611, 333, 278, 333, 584, 556, 333, 556, 611, 556, 611, 556, 333, 611, 611, 278, 278, 556, 278, 889,
        611, 611, 611, 611, 389, 556, 333, 611, 556, 778, 556, 556, 500, 389, 280, 389, 584,
    ];

    /// <summary>Printed width in points. Accepts plain text or text already escaped by Encode (escapes are measured as the character they stand for).</summary>
    public static float Width(string text, float size, bool bold)
    {
        var t = Regex.Replace(text, @"\\([0-7]{3}|.)", "W"); // an escape is one character; count it as a wide one
        var w = bold ? Bold : Regular;
        return t.Sum(ch => ch is >= ' ' and <= '~' ? w[ch - ' '] : 600) * size / 1000f;
    }

    /// <summary>Splits text into lines that fit the text width: at spaces, and inside a word only if the word alone is too wide.</summary>
    static IEnumerable<string> Wrap(string text, float size, bool bold)
    {
        if (Width(text, size, bold) <= TextWidth) { yield return text; yield break; }
        var line = "";
        foreach (var word in text.Split(' '))
        {
            var candidate = line.Length == 0 ? word : $"{line} {word}";
            if (Width(candidate, size, bold) <= TextWidth) { line = candidate; continue; }
            if (line.Length > 0) yield return line;
            line = word;
            while (Width(line, size, bold) > TextWidth)
            {
                var n = line.Length - 1;
                while (n > 1 && Width(line[..n], size, bold) > TextWidth) n--;
                yield return line[..n];
                line = line[n..];
            }
        }
        if (line.Length > 0) yield return line;
    }

    public byte[] Render()
    {
        // Lay out: wrap long lines, then break pages so nothing is cut off.
        var pages = new List<List<(float Y, float Size, bool Bold, string Text)>> { new() };
        float y = Top;
        foreach (var (size, bold, text) in _lines)
            foreach (var part in text.Length == 0 ? [""] : Wrap(text, size, bold))
            {
                y -= size * 1.45f;
                if (y < Bottom)
                {
                    pages.Add([]);
                    y = Top - 10 * 1.45f;
                    pages[^1].Add((y, 10, true, $"{Title} (vervolg)"));
                    y -= 2 * 10 * 1.45f;
                }
                if (part.Length > 0) pages[^1].Add((y, size, bold, part));
            }

        var n = pages.Count;
        var streams = pages.Select((p, i) =>
        {
            var content = new StringBuilder();
            foreach (var (ly, size, bold, text) in p)
                content.Append(CultureInfo.InvariantCulture, $"BT /{(bold ? "F2" : "F1")} {size:0.#} Tf {Left} {ly:0.##} Td ({Encode(text)}) Tj ET\n");
            if (n > 1) content.Append(CultureInfo.InvariantCulture, $"BT /F1 8 Tf {Left} {FooterY} Td ({Encode($"{Title} - pagina {i + 1} van {n}")}) Tj ET\n");
            if (i == 0 && Logo is not null)
            {
                // Right-aligned with the text margin; its bottom stays above the second text line, so nothing overlaps.
                var (w, h) = Logo.Fit(LogoMaxWidth, LogoMaxHeight);
                content.Append(CultureInfo.InvariantCulture, $"q {w:0.##} 0 0 {h:0.##} {PageWidth - Left - w:0.##} {LogoTop - h:0.##} cm /Im1 Do Q\n");
            }
            return Encoding.Latin1.GetBytes(content.ToString());
        }).ToList();

        // Objects: 1 catalog, 2 pages, 3 info, 4-5 fonts, then per page: page object and its content stream, then the logo
        // and its soft mask (transparency), if any.
        int PageObj(int i) => 6 + 2 * i;
        var logoObj = PageObj(n);
        var objs = new List<byte[]>
        {
            L("<< /Type /Catalog /Pages 2 0 R >>"),
            L($"<< /Type /Pages /Kids [{string.Join(' ', Enumerable.Range(0, n).Select(i => $"{PageObj(i)} 0 R"))}] /Count {n} >>"),
            L($"<< /Title ({Encode(Title)}) /Producer (Boekhouding) /CreationDate (D:{Created.UtcDateTime:yyyyMMddHHmmss}Z) >>"),
            L("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
            L("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>"),
        };
        for (var i = 0; i < n; i++)
        {
            var xobj = i == 0 && Logo is not null ? $" /XObject << /Im1 {logoObj} 0 R >>" : "";
            objs.Add(L($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageWidth} {PageHeight}] /Resources << /Font << /F1 4 0 R /F2 5 0 R >>{xobj} >> /Contents {PageObj(i) + 1} 0 R >>"));
            objs.Add(Stream("", streams[i]));
        }
        if (Logo is { } img)
        {
            var smask = img.Alpha is null ? "" : $" /SMask {logoObj + 1} 0 R";
            objs.Add(Stream($" /Type /XObject /Subtype /Image /Width {img.Width} /Height {img.Height} /ColorSpace {img.ColorSpace} /BitsPerComponent 8 /Filter {img.Filter}{smask}", img.Data));
            if (img.Alpha is not null)
                objs.Add(Stream($" /Type /XObject /Subtype /Image /Width {img.Width} /Height {img.Height} /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /FlateDecode", img.Alpha));
        }
        using var ms = new MemoryStream();
        void W(string s) => ms.Write(Encoding.Latin1.GetBytes(s));
        W("%PDF-1.4\n%âãÏÓ\n");
        var offsets = new List<long>();
        for (var i = 0; i < objs.Count; i++)
        {
            offsets.Add(ms.Position);
            W($"{i + 1} 0 obj\n"); ms.Write(objs[i]); W("\nendobj\n");
        }
        var xref = ms.Position;
        W($"xref\n0 {objs.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) W($"{o:D10} 00000 n \n");
        W($"trailer\n<< /Size {objs.Count + 1} /Root 1 0 R /Info 3 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return ms.ToArray();
    }

    static byte[] L(string s) => Encoding.Latin1.GetBytes(s);
    static byte[] Stream(string dict, byte[] data) => L($"<<{dict} /Length {data.Length} >>\nstream\n").Concat(data).Concat(L("\nendstream")).ToArray();
}
