namespace Boekhouding.Api.Domain;

/// <summary>
/// Straight-line depreciation: (cost - residual value) : years, at most 20% of the cost a year (Belastingdienst, "Hoe berekent
/// u het bedrag van de afschrijving?"). In a part of a year only the months of use count; the month in which use starts is a
/// whole month. The total up to a month is rounded, so the years always add up to exactly cost minus residual value.
/// </summary>
public sealed record Depreciation(decimal Cost, decimal Residual, int Years, DateOnly InUseFrom)
{
    const decimal MaxShareOfCost = 0.20m;

    public bool TooFast => (Cost - Residual) / Years > Cost * MaxShareOfCost;

    public decimal ForYear(int year) => UpTo(year) - UpTo(year - 1);

    /// <summary>All depreciation up to and including 31 December of this year.</summary>
    public decimal UpTo(int year)
    {
        var months = Math.Clamp((year - InUseFrom.Year) * 12 + 13 - InUseFrom.Month, 0, Years * 12);
        return Money.RoundCents((Cost - Residual) * months / (Years * 12));
    }
}
