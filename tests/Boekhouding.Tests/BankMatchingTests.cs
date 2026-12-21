using System.Text.Json.Nodes;
using Boekhouding.Api.Domain;

namespace Boekhouding.Tests;

/// <summary>The scoring rules of bank match suggestions, without a database.</summary>
public class BankMatchingTests
{
    static readonly Guid Klant = Guid.NewGuid(), Ander = Guid.NewGuid();
    static readonly Dictionary<string, HashSet<Guid>> NoHistory = [];

    static MatchCandidate Inv(string number, decimal open, Guid? party = null, string name = "Klant Testbedrijf B.V.", int day = 1) =>
        new("invoice", Guid.NewGuid(), number, [number], party ?? Klant, name, open, new DateOnly(2025, 11, day));

    static MatchLine Line(decimal amount, string text, string name = "KLANT TESTBEDRIJF BV", string iban = "NL00TEST0111111111") => new(amount, text, name, iban);

    [Theory]
    [InlineData("Factuur F-2025-117", "F-2025-117", true)]
    [InlineData("factuur f2025117 bedankt", "F-2025-117", true)]
    [InlineData("F 2025 117", "F-2025-117", true)]
    [InlineData("F-2025-1170", "F-2025-117", false)] // a longer number is another invoice
    [InlineData("XF-2025-117", "F-2025-117", false)]
    [InlineData("Betaling factuur A-1", "A-1", true)]
    [InlineData("Betaling factuur A-12", "A-1", false)]
    [InlineData("Order 7", "7", false)] // one digit would match almost anything
    public void Reference_matches_whole_numbers_ignoring_separators(string text, string number, bool expected) =>
        Assert.Equal(expected, BankMatching.ContainsReference(text, number));

    [Theory]
    [InlineData("KLANT TESTBEDRIJF BV", "Klant Testbedrijf B.V.", 2)]
    [InlineData("Klant-Testbedrijf", "Klant Testbedrijf", 2)]
    [InlineData("Testbedrijf Amsterdam", "Klant Testbedrijf B.V.", 1)]
    [InlineData("J. Jansen", "Klant Testbedrijf B.V.", 0)]
    [InlineData("De BV", "Klant Testbedrijf B.V.", 0)] // only legal forms left: no evidence
    [InlineData("Bank Test", "Kantoorartikelen Test", 0)] // a short shared word is no evidence
    [InlineData("Jansen Groep", "Pietersen Groep", 0)] // nor is a common one
    public void Names_ignore_case_punctuation_and_legal_forms(string counterparty, string relation, int expected) =>
        Assert.Equal(expected, BankMatching.NameMatch(counterparty, relation));

    [Fact]
    public void Owner_example_605_with_reference_goes_to_that_invoice()
    {
        var target = Inv("F-2025-117", 605.00m, day: 10);
        var sameAmount = Inv("F-2025-118", 605.00m, day: 3); // same customer, same amount, older: the number decides
        var s = BankMatching.Suggest(Line(605.00m, "Betaling F-2025-117"), [sameAmount, target], NoHistory);
        Assert.Equal(target.Id, s[0].Parts.Single().Candidate.Id);
        Assert.Equal(("hoog", 100, 605.00m), (s[0].Confidence, s[0].Score, s[0].Total));
        Assert.Contains("Factuurnummer F-2025-117 staat in de omschrijving", s[0].Reasons);
        Assert.Equal("middel", s[1].Confidence); // amount and name only
    }

    [Fact]
    public void Partial_payment_proposes_the_bank_amount_and_says_what_stays_open()
    {
        var s = BankMatching.Suggest(Line(200.00m, "deel F-2025-117"), [Inv("F-2025-117", 605.00m)], NoHistory).Single();
        Assert.Equal((200.00m, "hoog", 80), (s.Total, s.Confidence, s.Score));
        Assert.Contains("Deelbetaling: na koppeling blijft 405.00 open", s.Reasons);
    }

    [Fact]
    public void Overpayment_proposes_only_what_is_open()
    {
        var s = BankMatching.Suggest(Line(700.00m, "F-2025-117"), [Inv("F-2025-117", 605.00m)], NoHistory).Single();
        Assert.Equal(605.00m, s.Total);
        Assert.Contains("95.00 blijft op kruisposten staan", string.Join(" ", s.Reasons));
    }

    [Fact]
    public void Known_iban_identifies_a_payer_with_another_name()
    {
        var history = new Dictionary<string, HashSet<Guid>> { ["NL00TEST0111111111"] = [Klant] };
        var s = BankMatching.Suggest(Line(121.00m, "termijn", "Mw. de Vries", "NL00 TEST 0111 1111 11"), [Inv("F-1", 121.00m), Inv("F-9", 121.00m, Ander, "Andere Klant")], history);
        Assert.Equal(("F-1", 55, "middel"), (s[0].Parts[0].Candidate.Number, s[0].Score, s[0].Confidence));
        Assert.Contains(s[0].Reasons, r => r.StartsWith("IBAN NL00TEST0111111111 is eerder gekoppeld"));
    }

    [Fact]
    public void Equal_top_proposals_are_never_hoog()
    {
        var history = new Dictionary<string, HashSet<Guid>> { ["NL00TEST0111111111"] = [Klant] };
        var s = BankMatching.Suggest(Line(121.00m, "betaling"), [Inv("F-1", 121.00m), Inv("F-2", 121.00m)], history);
        Assert.Equal(75, s[0].Score); // amount + IBAN + name: hoog on its own...
        Assert.All(s.Take(2), x => Assert.Equal("middel", x.Confidence)); // ...but two invoices fit equally well
        Assert.Contains("Meerdere voorstellen passen even goed: kies zelf", s[0].Reasons);
    }

    [Fact]
    public void Amount_alone_is_shown_but_weak_evidence_is_not()
    {
        Assert.Equal("middel", BankMatching.Suggest(Line(121.00m, "x", "Onbekend"), [Inv("F-1", 121.00m)], NoHistory).Single().Confidence);
        Assert.Empty(BankMatching.Suggest(Line(50.00m, "x", "Onbekend"), [Inv("F-1", 121.00m)], NoHistory));
        Assert.Empty(BankMatching.Suggest(Line(50.00m, "x", "Testbedrijf Utrecht"), [Inv("F-1", 121.00m)], NoHistory)); // similar name + lower amount = 20
    }

    [Fact]
    public void Several_quoted_numbers_become_one_combined_proposal()
    {
        var a = Inv("F-1", 400.00m); var b = Inv("F-2", 205.00m);
        var s = BankMatching.Suggest(Line(605.00m, "facturen F-1 en F-2"), [a, b, Inv("F-3", 99.00m)], NoHistory);
        Assert.Equal(2, s[0].Parts.Count);
        Assert.Equal((605.00m, "hoog"), (s[0].Total, s[0].Confidence));
        Assert.Equal([400.00m, 205.00m], s[0].Parts.Select(p => p.Amount));
    }

    [Fact]
    public void Open_items_of_a_recognised_payer_that_add_up_exactly_are_combined()
    {
        var s = BankMatching.Suggest(Line(605.00m, "betaling"), [Inv("F-1", 400.00m, day: 1), Inv("F-2", 205.00m, day: 2), Inv("F-3", 300.00m, day: 3)], NoHistory);
        Assert.Equal(["F-1", "F-2"], s[0].Parts.Select(p => p.Candidate.Number));
        Assert.Contains("Bedrag is gelijk aan het totaal van 2 openstaande posten van Klant Testbedrijf B.V.", s[0].Reasons);
    }

    [Fact]
    public void Refunds_are_never_combined()
    {
        MatchCandidate Refund(string n) => new("refund", Guid.NewGuid(), n, [n], Klant, "Klant Testbedrijf B.V.", 50.00m, new DateOnly(2025, 11, 1));
        var s = BankMatching.Suggest(Line(100.00m, "R-1 R-2"), [Refund("R-1"), Refund("R-2")], NoHistory);
        Assert.All(s, x => Assert.Single(x.Parts));
    }
}

/// <summary>Suggestions for every open bank line of an account, against PostgreSQL through the API.</summary>
public class BankSuggestionApiTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    static JsonNode Row(JsonNode list, string amount) => list.AsArray().Single(r => r!["amount"]!.GetValue<string>() == amount)!;

    [Fact]
    public async Task Proposes_per_line_posts_nothing_and_learns_the_iban_after_a_confirmed_match()
    {
        var c = await Client.NewOwner(f, "suggest");
        var klant = await c.Customer();
        var ander = await c.Customer("Andere Klant");
        var inv1 = await c.IssuedInvoice(klant, unitPrice: "500.00");   // 605.00, 2026-0001
        var inv2 = await c.IssuedInvoice(klant, unitPrice: "100.00");   // 121.00, 2026-0002
        var inv3 = await c.IssuedInvoice(ander, unitPrice: "100.00");   // 121.00, 2026-0003
        await c.Import(Client.Csv(
            "16-03-2026;605,00;NL00TEST0111111111;Klant Testbedrijf;Factuur 2026-0001;REF-S1",
            "16-03-2026;121,00;NL00TEST0222222222;Andere Klant;Betaling;REF-S2",
            "16-03-2026;50,00;NL00TEST0999999999;Onbekend;Gift;REF-S3"));

        var all = (await c.Get("/bank-items/suggestions")).Body!;
        Assert.Equal(3, all.AsArray().Count);
        var r1 = Row(all, "605.00")["suggestion"]!;
        Assert.Equal((inv1.Id, "hoog", "605.00", 1), (r1["invoiceId"]!.GetValue<string>(), r1["confidence"]!.GetValue<string>(), r1["proposedAmount"]!.GetValue<string>(), r1["parts"]!.AsArray().Count));
        Assert.Equal(inv3.Id, Row(all, "121.00")["suggestion"]!["invoiceId"]!.GetValue<string>()); // name beats an amount-only match
        Assert.Null(Row(all, "50.00")["suggestion"]);

        // A proposal is only a proposal: every line is still unmatched and the invoice still fully open.
        Assert.All((await c.Get("/bank-items")).Body!.AsArray(), i => Assert.Equal("unmatched", i!["match_state"]!.GetValue<string>()));
        Assert.Equal("605.00", (await c.Get($"/sales-invoices/{inv1.Id}")).S("outstanding"));

        // The user confirms line 1; it leaves the list.
        var item1 = Row(all, "605.00")["bankItemId"]!.GetValue<string>();
        Assert.Equal(201, (await c.Post("/bank-allocations", new { bankItemId = item1, allocations = new[] { new { invoiceId = inv1.Id, amount = "605.00" } } })).Code);
        Assert.DoesNotContain((await c.Get("/bank-items/suggestions")).Body!.AsArray(), r => r!["bankItemId"]!.GetValue<string>() == item1);

        // A later payment from the same IBAN under another name is recognised through that confirmed match.
        await c.Import(Client.Csv("20-03-2026;121,00;NL00TEST0111111111;Mw. de Vries;Termijn;REF-S4"), "s4.csv");
        var item4 = (await c.Get("/bank-items")).Body!.AsArray().First(i => i!["bank_reference"]!.GetValue<string>() == "REF-S4")!["id"]!.GetValue<string>();
        var sug = await c.Get($"/bank-items/{item4}/suggestions");
        Assert.Equal(inv2.Id, sug.S("0.invoiceId"));
        Assert.Contains("eerder gekoppeld aan Klant Testbedrijf B.V.", sug.Path("0.reasons")!.ToJsonString());
    }

    [Fact]
    public async Task One_invoice_is_proposed_for_one_line_only()
    {
        var c = await Client.NewOwner(f, "claim");
        var klant = await c.Customer();
        var inv = await c.IssuedInvoice(klant, unitPrice: "100.00"); // 121.00
        await c.Import(Client.Csv(
            "16-03-2026;121,00;NL00TEST0111111111;Klant Testbedrijf;Factuur 2026-0001;REF-C1",
            "17-03-2026;121,00;NL00TEST0111111111;Klant Testbedrijf;Betaling;REF-C2"));
        var all = (await c.Get("/bank-items/suggestions")).Body!.AsArray();
        var proposed = all.Where(r => r!["suggestion"] is not null).ToList();
        var single = Assert.Single(proposed)!; // confirming everything can never pay the invoice twice
        Assert.Equal(("Factuur 2026-0001", inv.Id), (single["description"]!.GetValue<string>(), single["suggestion"]!["invoiceId"]!.GetValue<string>()));
        var other = all.Single(r => r!["suggestion"] is null)!;
        Assert.True(other["claimedElsewhere"]!.GetValue<bool>());
    }
}
