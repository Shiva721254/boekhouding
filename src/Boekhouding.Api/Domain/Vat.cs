namespace Boekhouding.Api.Domain;

/// <summary>
/// VAT treatments ("btw-codes"). Rate and legal treatment are separate: a code identifies a treatment,
/// which carries its rate, its return rubric and whether it is enabled. Only treatments with verified
/// rules, fixtures and bookkeeper review are enabled; all others are blocked with a Dutch explanation.
/// Sources (checked 2026-12-09): docs/ARCHITECTURE-v2.0.md, requirements register.
/// </summary>
public sealed record VatTreatment(string Code, string Label, int RateBp, string SalesRubric, string PurchaseRubric, bool Enabled, string? BlockedReason = null);

public sealed class VatBlockedException(string code, string message) : Exception(message)
{
    public string VatCode { get; } = code;
}

public enum RoundingMethod { PerInvoice, PerLine }

public sealed record LineInput(string Description, decimal Quantity, decimal UnitPrice, string VatCode);
public sealed record LineResult(string Description, decimal Quantity, decimal UnitPrice, string VatCode, decimal Net, decimal Vat);
public sealed record VatGroup(string VatCode, int RateBp, decimal Base, decimal Vat);
public sealed record InvoiceCalc(IReadOnlyList<LineResult> Lines, IReadOnlyList<VatGroup> Groups, decimal Net, decimal Vat, decimal Gross, RoundingMethod Method);

public static class Vat
{
    public const string RuleVersion = "nl-vat-2026.1";

    const string BlockReview = "Deze btw-behandeling is nog niet goedgekeurd door een boekhouder en kan daarom nog niet geboekt worden. " +
                               "Bewaar het document; je boekhouder kan het verwerken.";

    public static readonly IReadOnlyDictionary<string, VatTreatment> Treatments = new[]
    {
        new VatTreatment("NL_HIGH_21", "21% btw (algemeen tarief)", 2100, "1a", "5b", true),
        new VatTreatment("NL_LOW_9", "9% btw (verlaagd tarief)", 900, "1b", "5b", true),
        new VatTreatment("NL_ZERO_0", "0% btw", 0, "1e", "5b", false, "Het 0%-tarief geldt alleen voor specifieke prestaties. " + BlockReview),
        new VatTreatment("EXEMPT", "Vrijgesteld van btw", 0, "-", "-", false, "Vrijgestelde prestaties hebben gevolgen voor factuurtekst en aftrek van voorbelasting. " + BlockReview),
        new VatTreatment("KOR", "Kleineondernemersregeling (KOR)", 0, "-", "-", false, "Onder de KOR breng je geen btw in rekening en trek je geen btw af. " + BlockReview),
        new VatTreatment("REVERSE_CHARGE_NL", "Btw verlegd (binnenland)", 0, "1e", "2a", false, "Verlegging vereist het btw-nummer van de afnemer en de vermelding \"btw verlegd\". " + BlockReview),
        new VatTreatment("EU_B2B_SERVICES", "Diensten aan ondernemers in de EU (ICP)", 0, "3b", "4b", false, "Grensoverschrijdende diensten vereisen een geldig btw-nummer en een opgaaf ICP. " + BlockReview),
        new VatTreatment("OSS", "Eenloketsysteem (OSS)", 0, "-", "-", false, "OSS-prestaties worden buiten de Nederlandse aangifte aangegeven. " + BlockReview),
    }.ToDictionary(t => t.Code);

    public static VatTreatment RequireEnabled(string code)
    {
        if (!Treatments.TryGetValue(code, out var t)) throw new VatBlockedException(code, $"Onbekende btw-code: {code}");
        if (!t.Enabled) throw new VatBlockedException(code, t.BlockedReason ?? BlockReview);
        return t;
    }

    public static RoundingMethod ParseMethod(string? s) => s == "per_line" ? RoundingMethod.PerLine : RoundingMethod.PerInvoice;
    public static string MethodName(RoundingMethod m) => m == RoundingMethod.PerLine ? "per_line" : "per_invoice";

    /// <summary>
    /// Belastingdienst allows rounding per line or on the total, not both; the workspace setting decides
    /// and the applied method is stored on the invoice.
    ///  - PerInvoice: VAT per rate group = round(sum of line nets x rate)
    ///  - PerLine:    VAT per line = round(line net x rate); group VAT = sum of line VAT
    /// </summary>
    public static InvoiceCalc Calculate(IReadOnlyList<LineInput> lines, RoundingMethod method)
    {
        if (lines.Count == 0) throw new ArgumentException("Een factuur heeft minstens één regel nodig.");
        var results = lines.Select(l =>
        {
            var t = RequireEnabled(l.VatCode);
            if (decimal.Round(l.Quantity, 4) != l.Quantity || decimal.Round(l.UnitPrice, 4) != l.UnitPrice)
                throw new MoneyException("Aantal en prijs hebben maximaal 4 decimalen.");
            var net = Money.LineNet(l.Quantity, l.UnitPrice);
            return new LineResult(l.Description, l.Quantity, l.UnitPrice, l.VatCode, net, Money.VatOn(net, t.RateBp));
        }).ToList();
        var groups = results.Select(r => r.VatCode).Distinct().OrderBy(c => c, StringComparer.Ordinal).Select(code =>
        {
            var t = Treatments[code];
            var inGroup = results.Where(r => r.VatCode == code).ToList();
            var @base = inGroup.Sum(r => r.Net);
            var vat = method == RoundingMethod.PerLine ? inGroup.Sum(r => r.Vat) : Money.VatOn(@base, t.RateBp);
            return new VatGroup(code, t.RateBp, @base, vat);
        }).ToList();
        var netTotal = groups.Sum(g => g.Base);
        var vatTotal = groups.Sum(g => g.Vat);
        return new InvoiceCalc(results, groups, netTotal, vatTotal, netTotal + vatTotal, method);
    }
}
