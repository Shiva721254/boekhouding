namespace Boekhouding.Api.Domain;

/// <summary>
/// How much of an invoice's VAT is due on the cash basis. A payment covers every line of the invoice in proportion. The share
/// is calculated on the total received so far, so the parts always add up to exactly the VAT on the invoice.
/// </summary>
/// <param name="Owed">The invoice total minus its credit notes.</param>
/// <param name="Credited">The total of its credit notes, as a positive amount.</param>
/// <param name="Received">What the customer paid, minus what was paid back.</param>
public sealed record CashBasisShare(decimal Owed, decimal Credited, decimal Received)
{
    /// <param name="owed">The part of <see cref="Owed"/> to divide, for example the VAT at 21%.</param>
    /// <param name="credited">The same part of <see cref="Credited"/>.</param>
    public decimal Of(decimal owed, decimal credited)
    {
        // Paid more than is owed after a credit note: that money is still here, so its VAT stays due until it is paid back.
        if (Credited > 0 && Received > Owed) return owed + Money.RoundCents(credited * (Received - Owed) / Credited);
        return Owed == 0 ? 0 : Money.RoundCents(owed * Received / Owed);
    }
}
