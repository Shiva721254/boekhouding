using Boekhouding.Api.Domain;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

/// <summary>
/// Warns about the limit for sales to consumers in other EU countries. It blocks nothing: the app does not know which
/// sales are digital, and other services (advice, for example) do not count, so the total is the most that can count.
/// </summary>
public static class EuConsumers
{
    public sealed record Warning(string Code, string Message);

    // A customer without a VAT number stands for a consumer. The country and number are those on the invoice.
    const string SalesSql =
        """
        from sales_invoice i join sales_invoice_line l on l.workspace_id=i.workspace_id and l.invoice_id=i.id
         where i.workspace_id=@ws and i.status='issued' and i.kind in ('invoice','credit_note')
           and i.snapshot->'customer'->>'country' = any(@countries) and coalesce(i.snapshot->'customer'->>'vat','') = ''
        """;

    static Task<decimal> Total(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, int year) => c.QuerySingleAsync<decimal>(
        $"select coalesce(sum(l.net),0) {SalesSql} and extract(year from i.supply_date)=@year", new { ws, year, countries = CrossBorder.OtherEu }, tx);

    internal static async Task<Warning?> ForInvoice(NpgsqlConnection c, NpgsqlTransaction tx, Guid ws, string country, string vatNumber, DateOnly supplied) =>
        vatNumber == "" && CrossBorder.Fits(PartyRegion.OtherEu, country) ? await ForYear(c, tx, ws, supplied.Year) : null;

    internal static async Task<Warning?> ForPeriod(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, DateOnly from, DateOnly to)
    {
        var any = await c.ExecuteScalarAsync<bool>($"select exists(select 1 {SalesSql} and i.supply_date between @from::date and @to::date)",
            new { ws, countries = CrossBorder.OtherEu, from = $"{from:yyyy-MM-dd}", to = $"{to:yyyy-MM-dd}" }, tx);
        return any ? await ForYear(c, tx, ws, to.Year) : null;
    }

    static async Task<Warning?> ForYear(NpgsqlConnection c, NpgsqlTransaction? tx, Guid ws, int year)
    {
        var (total, before) = (await Total(c, tx, ws, year), await Total(c, tx, ws, year - 1));
        var sold = $"Let op: in {year} verkocht je voor {Money.Euro(total)} (zonder btw) aan klanten zonder btw-id in andere EU-landen.";
        var limit = Money.Euro(EuConsumerLimit.Limit);
        const string foreign = "de btw van het land van de klant. Die kan de app nog niet berekenen: vraag je boekhouder wat je moet doen. Andere diensten, zoals advies, tellen niet mee.";
        return EuConsumerLimit.For(total, before) switch
        {
            EuConsumerLimit.Level.Above => new("EU_CONSUMER_LIMIT", $"{sold} Dat is meer dan {limit}. Voor digitale diensten (zoals software) en goederen reken je boven die grens {foreign}"),
            EuConsumerLimit.Level.AboveLastYear => new("EU_CONSUMER_LIMIT", $"{sold} In {year - 1} was dat {Money.Euro(before)}, meer dan {limit}. Voor digitale diensten (zoals software) en goederen reken je dan heel {year} {foreign}"),
            EuConsumerLimit.Level.Near => new("EU_CONSUMER_LIMIT_NEAR", $"{sold} Digitale diensten (zoals software) en goederen hebben Nederlandse btw tot en met {limit} per jaar. Verwacht je daarboven te komen, dan reken je nu al {foreign}"),
            _ => null,
        };
    }
}
