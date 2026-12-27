namespace Boekhouding.Api.Domain;

/// <summary>Purchases where the buyer calculates the VAT: which countries fit a treatment, and in which period it counts.</summary>
public static class ForeignPurchase
{
    /// <summary>ISO codes of the EU member states. Greece is GR here; only its VAT number starts with EL.</summary>
    static readonly HashSet<string> Eu = ["AT", "BE", "BG", "CY", "CZ", "DE", "DK", "EE", "ES", "FI", "FR", "GR", "HR", "HU", "IE", "IT", "LT", "LU", "LV", "MT", "NL", "PL", "PT", "RO", "SE", "SI", "SK"];

    public static bool Fits(SupplierRegion region, string country) => region switch
    {
        SupplierRegion.Netherlands => country == "NL",
        SupplierRegion.OtherEu => country != "NL" && Eu.Contains(country),
        SupplierRegion.OutsideEu => !Eu.Contains(country),
        _ => true,
    };

    /// <summary>
    /// A service from another EU country counts when it was delivered. Everything else counts on the bill date, but at the
    /// latest on the 15th of the month after delivery (Belastingdienst, "Aangifte doen: factuurdatum of leverdatum?").
    /// </summary>
    public static DateOnly TaxDate(VatTreatment t, DateOnly billDate, DateOnly? supplyDate)
    {
        if (supplyDate is not DateOnly delivered) return billDate;
        if (t.CountsOnDelivery) return delivered;
        var latest = new DateOnly(delivered.Year, delivered.Month, 1).AddMonths(1).AddDays(14);
        return billDate < latest ? billDate : latest;
    }
}
