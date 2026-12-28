using Boekhouding.Api.Infrastructure;
using Dapper;
using Npgsql;

namespace Boekhouding.Api.Modules;

public sealed record ProductInput(string? Name, string? UnitPrice, string? VatCode, string? RevenueAccount = null);

/// <summary>Products and services: a name, a price, a VAT code and a turnover account to fill in a line with. No stock, no postings.</summary>
public static class Products
{
    const string Columns = "p.id, p.name, p.unit_price, p.vat_code, (select a.code from account a where a.workspace_id=p.workspace_id and a.id=p.revenue_account_id) as revenue_account";

    public static async Task<object> List(Ctx ctx)
    {
        ctx.Require(Permission.Read);
        await using var c = await ctx.Db.OpenAsync();
        return Rows.Many(await c.QueryAsync($"select {Columns} from product p where p.workspace_id=@ws order by lower(p.name)", new { ws = ctx.WorkspaceId }));
    }

    public static Task<object> Create(Ctx ctx, ProductInput input) => Save(ctx, input, "product.created", async (c, tx, p) =>
        await c.QuerySingleAsync($"insert into product as p (workspace_id, name, unit_price, vat_code, revenue_account_id) values (@ws, @name, @price, @vat, @account) returning {Columns}", p, tx));

    public static Task<object> Update(Ctx ctx, Guid id, ProductInput input) => Save(ctx, input, "product.updated", async (c, tx, p) =>
    {
        p.Add("id", id);
        return await c.QuerySingleOrDefaultAsync($"update product p set name=@name, unit_price=@price, vat_code=@vat, revenue_account_id=@account where p.workspace_id=@ws and p.id=@id returning {Columns}", p, tx)
            ?? throw NotFound();
    });

    public static async Task<object> Delete(Ctx ctx, Guid id)
    {
        ctx.Require(Permission.Post);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var name = await c.QuerySingleOrDefaultAsync<string>("delete from product where workspace_id=@ws and id=@id returning name", new { ws = ctx.WorkspaceId, id }, tx) ?? throw NotFound();
            await ctx.Audit(c, tx, "product.deleted", "product", id, new { name });
            return (object)new { id, deleted = true };
        });
    }

    static AppError NotFound() => AppError.NotFound("Product of dienst niet gevonden");

    static async Task<object> Save(Ctx ctx, ProductInput input, string action, Func<NpgsqlConnection, NpgsqlTransaction, DynamicParameters, Task<dynamic>> write)
    {
        ctx.Require(Permission.Post);
        // The same checks as an invoice line, so whatever is stored here can be used on one. That includes the blocked VAT types.
        var line = Sales.ParseLines([new DraftLineInput(input.Name, "1", input.UnitPrice, input.VatCode, null)], "product")[0];
        Sales.Calc([line], Domain.RoundingMethod.PerLine);
        return await Ledger.Command(ctx, async (c, tx) =>
        {
            var p = new DynamicParameters(new { ws = ctx.WorkspaceId, name = line.Description, price = line.UnitPrice, vat = line.VatCode, account = await Accounts.ResolveTurnover(c, tx, ctx.WorkspaceId, input.RevenueAccount) });
            dynamic row;
            try { row = await write(c, tx, p); }
            catch (PostgresException e) when (e.ConstraintName == "product_name") { throw AppError.Conflict("DUPLICATE_PRODUCT", $"Er is al een product of dienst met de naam {line.Description}."); }
            await ctx.Audit(c, tx, action, "product", (Guid)row.id, new { name = line.Description, unitPrice = line.UnitPrice, vatCode = line.VatCode, revenueAccount = (string?)row.revenue_account });
            return (object)Rows.One(row);
        });
    }
}
