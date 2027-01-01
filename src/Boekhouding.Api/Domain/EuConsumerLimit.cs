namespace Boekhouding.Api.Domain;

/// <summary>
/// Digital services and goods for consumers in other EU countries have Dutch VAT up to a limit per calendar year, counted
/// over all those countries together and without VAT. Above it the VAT of the customer's country applies, also in the next
/// year. Source: Belastingdienst, "Ik lever diensten aan particulieren in de EU" (ARCHITECTURE, R-VAT-10).
/// </summary>
public static class EuConsumerLimit
{
    public const decimal Limit = 10_000m;

    /// <summary>Our choice: who expects to pass the limit must act before that, so the warning starts earlier.</summary>
    public const decimal WarnFrom = 8_000m;

    public enum Level { None, Near, Above, AboveLastYear }

    public static Level For(decimal year, decimal previousYear) =>
        year > Limit ? Level.Above
        : previousYear > Limit && year > 0 ? Level.AboveLastYear
        : year >= WarnFrom ? Level.Near
        : Level.None;
}
