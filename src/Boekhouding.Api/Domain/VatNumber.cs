using System.Text.RegularExpressions;

namespace Boekhouding.Api.Domain;

/// <summary>Shape of a VAT number. Whether it really exists is checked by the user on the VIES site.</summary>
public static partial class VatNumber
{
    [GeneratedRegex("^[A-Z]{2}[A-Z0-9+*]{2,12}$")] private static partial Regex Any();
    [GeneratedRegex(@"^NL\d{9}B\d{2}$")] private static partial Regex Dutch();

    public static string Normalize(string number) => Regex.Replace(number, @"[\s.\-]", "").ToUpperInvariant();

    /// <summary>Does the number look valid for this country? Greek numbers start with EL.</summary>
    public static bool Fits(string number, string country)
    {
        var n = Normalize(number);
        return country == "NL" ? Dutch().IsMatch(n) : Any().IsMatch(n) && n.StartsWith(country == "GR" ? "EL" : country, StringComparison.Ordinal);
    }
}
