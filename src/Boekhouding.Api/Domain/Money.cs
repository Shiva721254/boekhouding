using System.Globalization;
using System.Text.RegularExpressions;

namespace Boekhouding.Api.Domain;

public sealed class MoneyException(string message) : Exception(message);

/// <summary>
/// Exact money arithmetic with C# decimal (base-10, 28-29 significant digits; no binary float).
/// Booked amounts are EUR with 2 decimals. Quantities and unit prices are bounded at 4 decimals.
///
/// Rounding ("rekenkundige methode", Belastingdienst): third decimal below 5 rounds down, 5 or more
/// rounds up. For negative amounts (credit notes) the rule applies to the absolute value:
/// MidpointRounding.AwayFromZero, so 20.125 -> 20.13 and -20.125 -> -20.13.
/// </summary>
public static partial class Money
{
    public static decimal RoundCents(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

    /// <summary>VAT on a base with a rate in basis points (2100 = 21%).</summary>
    public static decimal VatOn(decimal @base, int rateBp) => RoundCents(@base * rateBp / 10_000m);

    public static decimal LineNet(decimal quantity, decimal unitPrice) => RoundCents(quantity * unitPrice);

    /// <summary>Parse a canonical decimal string ("1210", "-484.50"), refusing more decimals than allowed.</summary>
    public static decimal Parse(string? s, int maxScale = 2)
    {
        var t = (s ?? "").Trim();
        var m = CanonicalRe().Match(t);
        if (!m.Success) throw new MoneyException($"Ongeldig bedrag: \"{s}\"");
        var frac = m.Groups[3].Value;
        if (frac.Length > maxScale && frac[maxScale..].Any(c => c != '0'))
            throw new MoneyException($"Te veel decimalen: \"{s}\"");
        return decimal.Parse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
    }

    /// <summary>Dutch bank notation: "1.210,00", "-484,00", "484". "12.50" is rejected as ambiguous.</summary>
    public static decimal ParseDutch(string s)
    {
        var t = Regex.Replace(s ?? "", @"\s", "");
        if (!DutchRe().IsMatch(t)) throw new MoneyException($"Ongeldig bedrag: \"{s}\" (gebruik komma als decimaalteken)");
        return Parse(t.Replace(".", "").Replace(',', '.'));
    }

    /// <summary>Canonical string with exactly 2 decimals: "1210.00".</summary>
    public static string Str(decimal v) => RoundCents(v).ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>Dutch display: "€ 1.210,00", "-€ 484,00".</summary>
    public static string Euro(decimal v)
    {
        var abs = Math.Abs(RoundCents(v));
        var s = abs.ToString("#,##0.00", CultureInfo.InvariantCulture).Replace(",", "_").Replace(".", ",").Replace("_", ".");
        return (v < 0 ? "-" : "") + "€ " + s;
    }

    /// <summary>Whole euros for the VAT return presentation: truncated toward minus infinity (open decision D-VAT-3).</summary>
    public static decimal WholeEurosDown(decimal v) => Math.Floor(v);

    [GeneratedRegex(@"^(-)?(\d+)(?:\.(\d+))?$")] private static partial Regex CanonicalRe();
    [GeneratedRegex(@"^-?(\d{1,3}(\.\d{3})+|\d+)(,\d{1,2})?$")] private static partial Regex DutchRe();
}
