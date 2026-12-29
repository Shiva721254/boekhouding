namespace Boekhouding.Api.Domain;

/// <summary>
/// Straight-line depreciation: (cost - residual value) : years, at most 20% of the cost a year (Belastingdienst, "Hoe berekent
/// u het bedrag van de afschrijving?"). In a part of a year only the months of use count; the month in which use starts is a
/// whole month. The total up to a month is rounded, so the years always add up to exactly cost minus residual value.
/// An asset from earlier books was partly depreciated there; what is left is spread evenly over the months that are left.
/// </summary>
public sealed record Depreciation(decimal Cost, decimal Residual, int Years, DateOnly InUseFrom)
{
    const decimal MaxShareOfCost = 0.20m;
    const decimal RoundingInOldBooks = 0.01m;

    /// <summary>The first day in these books, for an asset from earlier books.</summary>
    public DateOnly? TakenOverOn { get; init; }
    public decimal DepreciatedBefore { get; init; }

    public decimal Left => Cost - Residual - DepreciatedBefore;
    public int MonthsLeft => Years * 12 - MonthsBefore;
    int MonthsBefore => TakenOverOn is { } day ? Math.Clamp((day.Year - InUseFrom.Year) * 12 + day.Month - InUseFrom.Month, 0, Years * 12) : 0;

    public bool TooFast => (Left - (TakenOverOn is null ? 0 : RoundingInOldBooks)) * 12 > Cost * MaxShareOfCost * MonthsLeft;

    public decimal ForYear(int year) => UpTo(year) - UpTo(year - 1);

    /// <summary>All depreciation up to and including 31 December of this year.</summary>
    public decimal UpTo(int year)
    {
        if (MonthsLeft == 0) return DepreciatedBefore;
        var months = Math.Clamp((year - InUseFrom.Year) * 12 + 13 - InUseFrom.Month - MonthsBefore, 0, MonthsLeft);
        return DepreciatedBefore + Money.RoundCents(Left * months / MonthsLeft);
    }
}
