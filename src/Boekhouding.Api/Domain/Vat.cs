namespace Boekhouding.Api.Domain;

/// <summary>
/// VAT treatments ("btw-codes"). Rate and legal treatment are separate: a code identifies a treatment,
/// which carries its rate, its return rubric and whether it is enabled. Only treatments with verified
/// rules, fixtures and bookkeeper review are enabled; all others are blocked with a Dutch explanation.
/// Sources (checked 2026-12-09): docs/ARCHITECTURE-v2.0.md, requirements register.
/// </summary>
public sealed record VatTreatment(string Code, string Label, int RateBp, string SalesRubric, string PurchaseRubric, bool Enabled, string? BlockedReason = null)
{
    public bool ForSales { get; init; } = true;
    public bool ForPurchases { get; init; } = true;
    /// <summary>The buyer calculates the VAT: the box where it is due. It is deducted in PurchaseRubric.</summary>
    public string? DueRubric { get; init; }
    /// <summary>Where the supplier (purchase) or the customer (sale) must be established.</summary>
    public PartyRegion Region { get; init; }
    /// <summary>Text that must appear on the sales invoice.</summary>
    public string? Note { get; init; }
    public bool CountsOnDelivery { get; init; }
}

public enum PartyRegion { Any, Netherlands, OtherEu, OutsideEu }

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
    public const string RuleVersion = "nl-vat-2026.4";

    const string BlockReview = "Deze btw-behandeling is nog niet goedgekeurd door een boekhouder en kan daarom nog niet geboekt worden. " +
                               "Bewaar het document; je boekhouder kan het verwerken.";

    public static readonly IReadOnlyDictionary<string, VatTreatment> Treatments = new[]
    {
        new VatTreatment("NL_HIGH_21", "21% btw (algemeen tarief)", 2100, "1a", "5b", true),
        new VatTreatment("NL_LOW_9", "9% btw (verlaagd tarief)", 900, "1b", "5b", true),
        new VatTreatment("NL_ZERO_0", "0% btw", 0, "1e", "5b", false, "Het 0%-tarief geldt alleen voor specifieke prestaties. " + BlockReview),
        new VatTreatment("EXEMPT", "Vrijgesteld van btw", 0, "-", "-", false, "Vrijgestelde prestaties hebben gevolgen voor factuurtekst en aftrek van voorbelasting. " + BlockReview),
        new VatTreatment(SmallBusinessScheme.Code, "Kleineondernemersregeling (KOR), geen btw", 0, "-", "-", true) { Note = "Vrijgesteld van btw: kleineondernemersregeling (KOR)" },
        new VatTreatment("REVERSE_CHARGE_NL", "Btw verlegd (Nederland, tarief 21%)", 0, "1e", "-", true) { ForPurchases = false, Region = PartyRegion.Netherlands, Note = "Btw verlegd" },
        new VatTreatment("REVERSE_CHARGE_NL_LOW", "Btw verlegd (Nederland, tarief 9%)", 0, "1e", "-", true) { ForPurchases = false, Region = PartyRegion.Netherlands, Note = "Btw verlegd" },
        new VatTreatment("EU_B2B_SERVICES", "Btw verlegd (dienst aan ondernemer in ander EU-land)", 0, "3b", "-", true)
            { ForPurchases = false, Region = PartyRegion.OtherEu, CountsOnDelivery = true, Note = "Btw verlegd / VAT reverse-charged" },
        new VatTreatment("OSS", "Eenloketsysteem (OSS)", 0, "-", "-", false, "OSS-prestaties worden buiten de Nederlandse aangifte aangegeven. " + BlockReview),
        SelfAssessed("EU_SERVICES_21", "Dienst uit een ander EU-land, 21%", 2100, "4b", PartyRegion.OtherEu, countsOnDelivery: true),
        SelfAssessed("EU_GOODS_21", "Goederen uit een ander EU-land, 21%", 2100, "4b", PartyRegion.OtherEu),
        SelfAssessed("EU_GOODS_9", "Goederen uit een ander EU-land, 9%", 900, "4b", PartyRegion.OtherEu),
        SelfAssessed("NON_EU_SERVICES_21", "Dienst van buiten de EU, 21%", 2100, "4a", PartyRegion.OutsideEu),
        SelfAssessed("REVERSE_CHARGE_NL_21", "Btw naar jou verlegd (Nederland), 21%", 2100, "2a", PartyRegion.Netherlands),
        SelfAssessed("REVERSE_CHARGE_NL_9", "Btw naar jou verlegd (Nederland), 9%", 900, "2a", PartyRegion.Netherlands),
    }.ToDictionary(t => t.Code);

    static VatTreatment SelfAssessed(string code, string label, int rateBp, string due, PartyRegion region, bool countsOnDelivery = false) =>
        new(code, label, rateBp, "-", "5b", true) { ForSales = false, DueRubric = due, Region = region, CountsOnDelivery = countsOnDelivery };

    public static VatTreatment RequireForSale(string code) => RequireEnabled(code) is { ForSales: true } t ? t
        : throw new VatBlockedException(code, "Deze btw-behandeling is alleen voor inkoop.");

    static VatTreatment RequireEnabled(string code)
    {
        if (!Treatments.TryGetValue(code, out var t)) throw new VatBlockedException(code, $"Onbekende btw-code: {code}");
        if (!t.Enabled) throw new VatBlockedException(code, t.BlockedReason ?? BlockReview);
        return t;
    }

    public static VatTreatment RequireForPurchase(string code) => RequireEnabled(code) is { ForPurchases: true } t ? t
        : throw new VatBlockedException(code, "Deze btw-behandeling is alleen voor verkoop.");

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
            var t = RequireForSale(l.VatCode);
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
