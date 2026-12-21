using System.Buffers.Binary;
using System.IO.Compression;

namespace Boekhouding.Api.Domain;

/// <summary>
/// A logo ready to embed in a PDF as an image XObject. JPEG is embedded as it is (DCTDecode). PNG is decoded to 8-bit
/// samples and compressed again (FlateDecode); transparency becomes a soft mask, so a logo on a transparent background
/// prints on white without a black box. Only the common forms are accepted: baseline or progressive JPEG in grey or RGB,
/// and non-interlaced PNG with 8 bits per channel (or a palette of 1, 2, 4 or 8 bits).
/// </summary>
public sealed record PdfImage(int Width, int Height, string ColorSpace, string Filter, byte[] Data, byte[]? Alpha)
{
    public const int MaxBytes = 1024 * 1024;
    public const int MaxSide = 4000;

    /// <summary>Reads a PNG or JPEG. Throws <see cref="FormatException"/> with a Dutch message for anything else.</summary>
    public static PdfImage Parse(byte[] b)
    {
        if (b.Length > MaxBytes) throw new FormatException("Het logo is groter dan 1 MB.");
        var img = b.Length >= 3 && b[0] == 0xff && b[1] == 0xd8 && b[2] == 0xff ? Jpeg(b)
            : b.Length >= 8 && b.AsSpan(0, 8).SequenceEqual(PngSignature) ? Png(b)
            : throw new FormatException("Het logo moet een PNG- of JPEG-bestand zijn.");
        if (img.Width is < 1 or > MaxSide || img.Height is < 1 or > MaxSide)
            throw new FormatException($"Het logo is te groot of te klein (maximaal {MaxSide} × {MaxSide} pixels).");
        return img;
    }

    /// <summary>Size in points that fits in a box of maxW × maxH, keeping the aspect ratio.</summary>
    public (float W, float H) Fit(float maxW, float maxH)
    {
        var scale = Math.Min(maxW / Width, maxH / Height);
        return (Width * scale, Height * scale);
    }

    // ------------------------------------------------------------ JPEG

    static PdfImage Jpeg(byte[] b)
    {
        // Walk the markers up to the first start-of-frame, which holds height, width and the number of components.
        var i = 2;
        while (i + 4 <= b.Length)
        {
            if (b[i] != 0xff) throw new FormatException("Dit JPEG-bestand is beschadigd.");
            var marker = b[i + 1];
            if (marker == 0xff) { i++; continue; }
            var len = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(i + 2));
            if (marker is 0xc0 or 0xc1 or 0xc2)
            {
                if (i + 9 >= b.Length) break;
                int h = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(i + 5)), w = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(i + 7)), comps = b[i + 9];
                if (b[i + 4] != 8) throw new FormatException("Alleen JPEG met 8 bits per kleur wordt ondersteund.");
                var cs = comps switch
                {
                    1 => "/DeviceGray",
                    3 => "/DeviceRGB",
                    _ => throw new FormatException("Dit JPEG-logo gebruikt CMYK. Sla het op als RGB (voor beeldscherm) en probeer opnieuw."),
                };
                return new PdfImage(w, h, cs, "/DCTDecode", b, null);
            }
            if (marker is >= 0xc3 and <= 0xcf and not 0xc4 and not 0xc8 and not 0xcc)
                throw new FormatException("Deze JPEG-variant wordt niet ondersteund. Sla het logo op als gewone JPEG of PNG.");
            i += 2 + len;
        }
        throw new FormatException("Dit JPEG-bestand is beschadigd.");
    }

    // ------------------------------------------------------------ PNG

    static readonly byte[] PngSignature = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];

    static PdfImage Png(byte[] b)
    {
        int w = 0, h = 0, depth = 0, type = -1;
        byte[] palette = [], trns = [];
        using var idat = new MemoryStream();
        var i = 8;
        while (i + 12 <= b.Length)
        {
            var len = (int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(i));
            var kind = System.Text.Encoding.ASCII.GetString(b, i + 4, 4);
            if (len < 0 || i + 12 + len > b.Length) throw new FormatException("Dit PNG-bestand is beschadigd.");
            var data = b.AsSpan(i + 8, len);
            switch (kind)
            {
                case "IHDR":
                    w = (int)BinaryPrimitives.ReadUInt32BigEndian(data); h = (int)BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
                    depth = data[8]; type = data[9];
                    if (data[12] != 0) throw new FormatException("Dit PNG-logo is 'interlaced'. Sla het op zonder interlacing en probeer opnieuw.");
                    break;
                case "PLTE": palette = data.ToArray(); break;
                case "tRNS": trns = data.ToArray(); break;
                case "IDAT": idat.Write(data); break;
                case "IEND": i = b.Length; continue;
            }
            i += 12 + len;
        }
        if (w is < 1 or > MaxSide || h is < 1 or > MaxSide) throw new FormatException($"Het logo is te groot of te klein (maximaal {MaxSide} × {MaxSide} pixels).");
        var channels = type switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw new FormatException("Dit PNG-bestand is beschadigd.") };
        if (type == 3 ? depth is not (1 or 2 or 4 or 8) : depth != 8)
            throw new FormatException("Alleen PNG met 8 bits per kleur wordt ondersteund. Sla het logo op als 8-bit PNG.");
        if (type == 3 && palette.Length < 3) throw new FormatException("Dit PNG-bestand is beschadigd.");

        // Inflate and undo the per-row filters (PNG specification, section 9).
        var bitsPerPixel = channels * depth;
        var stride = (w * bitsPerPixel + 7) / 8;
        var bpp = Math.Max(1, bitsPerPixel / 8);
        var raw = new byte[h * stride];
        idat.Position = 0;
        using (var z = new ZLibStream(idat, CompressionMode.Decompress))
        {
            var prev = new byte[stride];
            var row = new byte[stride];
            for (var y = 0; y < h; y++)
            {
                var f = z.ReadByte();
                if (f < 0 || f > 4) throw new FormatException("Dit PNG-bestand is beschadigd.");
                z.ReadExactly(row);
                for (var x = 0; x < stride; x++)
                {
                    int a = x >= bpp ? row[x - bpp] : 0, up = prev[x], c = x >= bpp ? prev[x - bpp] : 0;
                    row[x] = (byte)(row[x] + f switch { 0 => 0, 1 => a, 2 => up, 3 => (a + up) / 2, _ => Paeth(a, up, c) });
                }
                row.CopyTo(raw, y * stride);
                (prev, row) = (row, prev);
            }
        }

        // To colour (grey or RGB) and alpha, 8 bits each.
        var grey = type is 0 or 4;
        var cn = grey ? 1 : 3;
        var color = new byte[w * h * cn];
        var alpha = new byte[w * h];
        var anyAlpha = false;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var p = y * w + x;
                var o = y * stride;
                byte r, g, bl, al = 255;
                switch (type)
                {
                    case 0: r = g = bl = raw[o + x]; if (trns.Length >= 2 && raw[o + x] == trns[1]) al = 0; break;
                    case 2:
                        (r, g, bl) = (raw[o + 3 * x], raw[o + 3 * x + 1], raw[o + 3 * x + 2]);
                        if (trns.Length >= 6 && r == trns[1] && g == trns[3] && bl == trns[5]) al = 0;
                        break;
                    case 3:
                        var idx = depth == 8 ? raw[o + x] : (raw[o + x * depth / 8] >> (8 - depth - x * depth % 8)) & ((1 << depth) - 1);
                        if (3 * idx + 2 >= palette.Length) throw new FormatException("Dit PNG-bestand is beschadigd.");
                        (r, g, bl) = (palette[3 * idx], palette[3 * idx + 1], palette[3 * idx + 2]);
                        if (idx < trns.Length) al = trns[idx];
                        break;
                    case 4: r = g = bl = raw[o + 2 * x]; al = raw[o + 2 * x + 1]; break;
                    default: (r, g, bl, al) = (raw[o + 4 * x], raw[o + 4 * x + 1], raw[o + 4 * x + 2], raw[o + 4 * x + 3]); break;
                }
                if (grey) color[p] = r; else { color[3 * p] = r; color[3 * p + 1] = g; color[3 * p + 2] = bl; }
                alpha[p] = al;
                anyAlpha |= al != 255;
            }
        return new PdfImage(w, h, grey ? "/DeviceGray" : "/DeviceRGB", "/FlateDecode", Deflate(color), anyAlpha ? Deflate(alpha) : null);
    }

    static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    static byte[] Deflate(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
        return ms.ToArray();
    }
}
