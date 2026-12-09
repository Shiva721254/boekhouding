using System.Globalization;
using System.Text;

namespace Boekhouding.Api.Domain;

/// <summary>
/// Minimal, dependency-free PDF 1.4 writer for text-only invoices (Helvetica, WinAnsiEncoding).
/// Output is deterministic for the same input, so an issued invoice can be re-rendered and its hash
/// compared. No external PDF library means no licence or native font dependency in the first release.
/// </summary>
public sealed class SimplePdf
{
    private readonly List<(float Size, bool Bold, string Text)> _lines = [];
    public string Title { get; init; } = "";
    public DateTimeOffset Created { get; init; }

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

    public byte[] Render()
    {
        var content = new StringBuilder();
        float y = 800;
        foreach (var (size, bold, text) in _lines)
        {
            y -= size * 1.45f;
            if (y < 40) break; // single page in the first release; long invoices are an open item
            if (text.Length == 0) continue;
            content.Append(CultureInfo.InvariantCulture, $"BT /{(bold ? "F2" : "F1")} {size:0.#} Tf 50 {y:0.##} Td ({Encode(text)}) Tj ET\n");
        }
        var stream = Encoding.Latin1.GetBytes(content.ToString());
        var objs = new List<byte[]>
        {
            L("<< /Type /Catalog /Pages 2 0 R >>"),
            L("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            L("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R /F2 5 0 R >> >> /Contents 6 0 R >>"),
            L("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
            L("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>"),
            L($"<< /Length {stream.Length} >>\nstream\n").Concat(stream).Concat(L("\nendstream")).ToArray(),
            L($"<< /Title ({Encode(Title)}) /Producer (Boekhouding) /CreationDate (D:{Created.UtcDateTime:yyyyMMddHHmmss}Z) >>"),
        };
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
        W($"trailer\n<< /Size {objs.Count + 1} /Root 1 0 R /Info 7 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return ms.ToArray();
    }

    static byte[] L(string s) => Encoding.Latin1.GetBytes(s);
}
