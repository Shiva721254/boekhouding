namespace Boekhouding.Api.Domain;

/// <summary>One box ("rubriek") of the VAT return: the exact amounts from the books and what goes on the form.
/// BaseWholeEuros is null for deductible VAT: box 5b has no turnover on the form.</summary>
public sealed record VatBox(string Rubric, decimal Base, decimal Vat, decimal? BaseWholeEuros, decimal VatWholeEuros);

public sealed record VatReturnCalc(IReadOnlyList<VatBox> Boxes, decimal OutputVat, decimal InputVat, decimal PayableWholeEuros)
{
    public decimal NetPayable => OutputVat - InputVat;
    /// <summary>What rounding saves: never negative, because every box is rounded in the entrepreneur's favour.</summary>
    public decimal RoundingAdvantage => NetPayable - PayableWholeEuros;
}

/// <summary>
/// The return is in whole euros and may be rounded in the entrepreneur's own favour (Belastingdienst, "Btw-bedrag
/// afronden"): due VAT down, deductible VAT up. A box is added up over all rates first and rounded once.
/// </summary>
public static class VatReturn
{
    public static bool IsInput(string rubric) => rubric.StartsWith('5');

    public static VatReturnCalc Calculate(IEnumerable<(string Rubric, decimal Base, decimal Vat)> facts)
    {
        var boxes = facts.GroupBy(f => f.Rubric).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => Box(g.Key, g.Sum(f => f.Base), g.Sum(f => f.Vat))).ToList();
        var output = boxes.Where(b => !IsInput(b.Rubric)).ToList();
        var input = boxes.Where(b => IsInput(b.Rubric)).ToList();
        return new(boxes, output.Sum(b => b.Vat), input.Sum(b => b.Vat), output.Sum(b => b.VatWholeEuros) - input.Sum(b => b.VatWholeEuros));
    }

    static VatBox Box(string rubric, decimal @base, decimal vat) => IsInput(rubric)
        ? new(rubric, @base, vat, null, Math.Ceiling(vat))
        : new(rubric, @base, vat, Math.Floor(@base), Math.Floor(vat));
}
