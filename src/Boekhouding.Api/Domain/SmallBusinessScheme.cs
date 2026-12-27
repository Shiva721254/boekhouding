namespace Boekhouding.Api.Domain;

/// <summary>The KOR: no VAT on sales and no deduction of VAT on purchases, for a turnover of at most € 20,000 per calendar year.</summary>
public static class SmallBusinessScheme
{
    public const string Code = "KOR";
    public const decimal TurnoverLimit = 20_000m;

    /// <summary>After leaving, a business stays out for the rest of that calendar year and the whole next one.</summary>
    public static DateOnly EarliestReturn(DateOnly vatFrom) => new(vatFrom.Year + 2, 1, 1);
}
