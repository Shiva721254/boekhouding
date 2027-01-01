namespace Boekhouding.Api.Domain;

/// <summary>
/// Small-scale investment allowance (KIA): a deduction in the income tax return on what was invested in a year. The table
/// changes every year, so a year without a published table here has no answer. Sources: Belastingdienst, KIA 2026;
/// Bijstellingsregeling directe belastingen 2027, Staatscourant 2026, 43889 (article 3.41 Wet IB 2001).
/// </summary>
public static class InvestmentAllowance
{
    /// <summary>An asset that cost less does not count.</summary>
    public const decimal MinimumPerAsset = 450m;

    sealed record Table(decimal None, decimal Rate, decimal FixedFrom, decimal Fixed, decimal ReducedFrom, decimal Reduction, decimal Max);

    static readonly Dictionary<int, Table> Tables = new()
    {
        [2026] = new(2_900m, 0.28m, 71_683m, 20_072m, 132_746m, 0.0756m, 398_236m),
        [2027] = new(3_000m, 0.28m, 72_797m, 20_384m, 134_810m, 0.0756m, 404_428m),
    };

    public static bool Known(int year) => Tables.ContainsKey(year);

    /// <summary>Only a total between these two amounts gives an allowance: above the first, up to and including the second.</summary>
    public static (decimal Above, decimal UpTo) Limits(int year) => (Tables[year].None, Tables[year].Max);

    public static decimal For(int year, decimal invested)
    {
        var t = Tables[year];
        if (invested <= t.None || invested > t.Max) return 0;
        if (invested <= t.FixedFrom) return Money.RoundCents(invested * t.Rate);
        if (invested <= t.ReducedFrom) return t.Fixed;
        return Money.RoundCents(t.Fixed - (invested - t.ReducedFrom) * t.Reduction);
    }
}
