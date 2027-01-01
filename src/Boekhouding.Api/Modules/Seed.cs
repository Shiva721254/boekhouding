using Boekhouding.Api.Infrastructure;
using Dapper;

namespace Boekhouding.Api.Modules;

/// <summary>Synthetic demo data only: no real people, businesses or bank accounts.</summary>
public static class Seed
{
    public const string OwnerEmail = "eigenaar@voorbeeld.test";
    public const string BookkeeperEmail = "boekhouder@voorbeeld.test";
    public const string Password = "demo-wachtwoord-2026";

    public static async Task<string> Run(Db db)
    {
        await using (var c = await db.OpenAsync())
            if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from app_user where email=@e)", new { e = OwnerEmail })) return "demo data already present";
        var year = Domain.InvoiceDeadline.DutchToday().Year;
        dynamic owner = await Identity.Signup(db, new SignupInput(OwnerEmail, Password, "Sam de Vries (demo)",
            new BusinessInput("Studio Voorbeeld", "Studio Voorbeeld (demo)", "Voorbeeldstraat 1", "1234 AB", "Haarlem", "12345678", "NL000099998B57", "NL00TEST0123456789", year, null)), "seed");
        await Identity.Signup(db, new SignupInput(BookkeeperEmail, Password, "Kim Jansen (demo boekhouder)",
            new BusinessInput("Kantoor Jansen (demo)", null, null, null, null, null, null, null, year, null)), "seed");
        var ctx = new Ctx(db.ForWorkspace((Guid)owner.workspaceId), (Guid)owner.userId, (Guid)owner.workspaceId, "owner", "seed");
        await Identity.Grant(ctx, BookkeeperEmail, "bookkeeper");
        await Sales.CreateParty(ctx, "customer", new PartyInput("Klant Testbedrijf B.V.", "Proefweg 10", "2000 AA", "Leiden", "NL", "87654321", "NL000000000B01", "administratie@klant.test", 30));
        await Sales.CreateParty(ctx, "supplier", new PartyInput("Kantoorartikelen Test", "Leverweg 5", "3000 BB", "Utrecht", "NL", null, null, null, 30));
        return $"seeded workspace {owner.workspaceId}; login {OwnerEmail} / {Password}";
    }
}
