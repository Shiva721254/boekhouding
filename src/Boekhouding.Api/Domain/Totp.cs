using System.Security.Cryptography;
using System.Text;

namespace Boekhouding.Api.Domain;

/// <summary>Time-based one-time passwords (RFC 6238, HMAC-SHA1, 30-second steps, 6 digits), as used by common authenticator apps.</summary>
public static class Totp
{
    public const int StepSeconds = 30, Digits = 6, Window = 1;
    const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static long StepAt(DateTimeOffset t) => t.ToUnixTimeSeconds() / StepSeconds;

    public static string Code(byte[] secret, long step, int digits = Digits)
    {
        Span<byte> counter = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, step);
        var h = HMACSHA1.HashData(secret, counter);
        var o = h[^1] & 0x0f;
        var n = ((h[o] & 0x7f) << 24) | (h[o + 1] << 16) | (h[o + 2] << 8) | h[o + 3];
        return (n % (int)Math.Pow(10, digits)).ToString(new string('0', digits));
    }

    /// <summary>The accepted step, or null. Steps at or before <paramref name="lastStep"/> are refused (replay).</summary>
    public static long? Verify(byte[] secret, string? code, DateTimeOffset now, long lastStep)
    {
        var c = new string((code ?? "").Where(char.IsDigit).ToArray());
        if (c.Length != Digits) return null;
        var current = StepAt(now);
        for (var s = current - Window; s <= current + Window; s++)
            if (s > lastStep && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, s)), Encoding.ASCII.GetBytes(c)))
                return s;
        return null;
    }

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(20);

    public static string Base32(byte[] data)
    {
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5) { sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    public static byte[] FromBase32(string s)
    {
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var ch in s.ToUpperInvariant().Where(ch => ch != ' ' && ch != '='))
        {
            var v = Alphabet.IndexOf(ch);
            if (v < 0) throw new FormatException("Geen geldige base32-sleutel");
            buffer = (buffer << 5) | v; bits += 5;
            if (bits >= 8) { bytes.Add((byte)(buffer >> (bits - 8))); bits -= 8; }
        }
        return bytes.ToArray();
    }

    public static string Uri(string issuer, string account, byte[] secret) =>
        $"otpauth://totp/{System.Uri.EscapeDataString(issuer)}:{System.Uri.EscapeDataString(account)}?secret={Base32(secret)}&issuer={System.Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={StepSeconds}";
}
