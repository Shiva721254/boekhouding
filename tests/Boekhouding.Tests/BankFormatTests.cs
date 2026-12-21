using Boekhouding.Api.Domain;

namespace Boekhouding.Tests;

/// <summary>Bank file formats: camt.053 and MT940 next to the CSV template. Fixtures in tests/fixtures/bank are synthetic.</summary>
public class BankFormatParserTests
{
    internal static string Bank(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "bank", name));

    [Fact]
    public void Detects_the_format_from_the_content()
    {
        Assert.Equal(Camt053.ParserVersion, BankStatement.Detect(Bank("camt053-v02.xml")));
        Assert.Equal(Mt940.ParserVersion, BankStatement.Detect(Bank("mt940-ing.sta")));
        Assert.Equal(BankCsv.ParserVersion, BankStatement.Detect(Client.Csv("16-03-2026;1,00;;;;")));
    }

    [Fact]
    public void Camt053_reads_booked_entries_and_skips_pending_ones()
    {
        var p = Camt053.Parse(Bank("camt053-v02.xml"));
        Assert.Empty(p.Result.Errors);
        Assert.Equal("NL00TEST0000000001", p.AccountIban);
        var r = p.Result.Rows;
        Assert.Equal(3, r.Count);
        Assert.Equal((new DateOnly(2026, 3, 16), 484.00m, "NL00TEST0987654321", "Klant Testbedrijf B.V.", "Betaling factuur 2026-0001", "CAMT-REF-0001"),
            (r[0].BookingDate, r[0].Amount, r[0].CounterpartyIban, r[0].CounterpartyName, r[0].Description, r[0].BankReference));
        Assert.Equal((-12.50m, "", "Kosten zakelijke rekening maart"), (r[1].Amount, r[1].CounterpartyName, r[1].Description));
        Assert.Equal((-100.00m, "Verzamelboeking (2 posten) Batch salarissen test"), (r[2].Amount, r[2].Description));
    }

    [Fact]
    public void Camt053_newer_versions_use_Sts_Cd_and_Pty_names()
    {
        const string xml = """
            <Document xmlns="urn:iso:std:iso:20022:tech:xsd:camt.053.001.08"><BkToCstmrStmt><Stmt>
              <Acct><Id><IBAN>NL00TEST0000000001</IBAN></Id></Acct>
              <Ntry><Amt Ccy="EUR">25.00</Amt><CdtDbtInd>DBIT</CdtDbtInd><Sts><Cd>BOOK</Cd></Sts><BookgDt><DtTm>2026-04-02T10:15:00+02:00</DtTm></BookgDt>
                <NtryDtls><TxDtls><Refs><EndToEndId>E2E-V8</EndToEndId></Refs>
                  <RltdPties><Cdtr><Pty><Nm>Parkeren Test</Nm></Pty></Cdtr><CdtrAcct><Id><IBAN>nl00 test 0222 2222 22</IBAN></Id></CdtrAcct></RltdPties>
                  <RmtInf><Strd><CdtrRefInf><Ref>1234567890123456</Ref></CdtrRefInf></Strd></RmtInf></TxDtls></NtryDtls></Ntry>
            </Stmt></BkToCstmrStmt></Document>
            """;
        var r = Camt053.Parse(xml).Result;
        Assert.Empty(r.Errors);
        Assert.Equal((new DateOnly(2026, 4, 2), -25.00m, "Parkeren Test", "NL00TEST0222222222", "1234567890123456", "E2E-V8"),
            (r.Rows[0].BookingDate, r.Rows[0].Amount, r.Rows[0].CounterpartyName, r.Rows[0].CounterpartyIban, r.Rows[0].Description, r.Rows[0].BankReference));
    }

    [Fact]
    public void Camt053_refuses_foreign_currency_a_wrong_closing_balance_and_DTDs()
    {
        var usd = Bank("camt053-v02.xml").Replace("<Amt Ccy=\"EUR\">12.50</Amt>", "<Amt Ccy=\"USD\">12.50</Amt>");
        Assert.Contains("euro", Camt053.Parse(usd).Result.Errors.Single().Message);
        var truncated = Bank("camt053-v02.xml").Replace("1371.50", "1400.00");
        Assert.Contains("Saldo klopt niet", Camt053.Parse(truncated).Result.Errors.Single().Message);
        var xxe = """<?xml version="1.0"?><!DOCTYPE d [<!ENTITY x SYSTEM "file:///etc/passwd">]><Document><BkToCstmrStmt/></Document>""";
        Assert.Contains("Geen geldig XML", Camt053.Parse(xxe).Result.Errors.Single().Message);
        Assert.Contains("geen camt.053", Camt053.Parse("<Document/>").Result.Errors.Single().Message);
    }

    [Fact]
    public void Mt940_reads_structured_and_free_text_details_and_reversals()
    {
        var p = Mt940.Parse(Bank("mt940-ing.sta"));
        Assert.Empty(p.Result.Errors);
        Assert.Equal("NL00TEST0000000001", p.AccountIban);
        var r = p.Result.Rows;
        Assert.Equal(3, r.Count);
        Assert.Equal((new DateOnly(2026, 3, 16), 484.00m, "NL00TEST0987654321", "Klant Testbedrijf B.V.", "Betaling factuur 2026-0001", "MT-REF-0001"),
            (r[0].BookingDate, r[0].Amount, r[0].CounterpartyIban, r[0].CounterpartyName, r[0].Description, r[0].BankReference));
        Assert.Equal((-12.50m, "", "Kosten zakelijke rekening maart", "MT-REF-0002"), (r[1].Amount, r[1].CounterpartyName, r[1].Description, r[1].BankReference));
        // RC: reversal of a credit, so money goes out.
        Assert.Equal((-20.00m, "Leverancier Test", "Storno ontvangen bedrag"), (r[2].Amount, r[2].CounterpartyName, r[2].Description));
    }

    [Fact]
    public void Mt940_takes_the_entry_date_across_new_year_and_checks_the_balance()
    {
        const string sta = ":20:TEST\n:25:NL00TEST0000000001EUR\n:60F:C251231EUR0,00\n:61:2601011231D5,NMSCNONREF\n:86:Rente\n:62F:D251231EUR5,00\n-\n";
        var p = Mt940.Parse(sta);
        Assert.Empty(p.Result.Errors);
        Assert.Equal("NL00TEST0000000001", p.AccountIban);
        Assert.Equal((new DateOnly(2025, 12, 31), -5.00m, "Rente"), (p.Result.Rows[0].BookingDate, p.Result.Rows[0].Amount, p.Result.Rows[0].Description));
        Assert.Contains("Saldo klopt niet", Mt940.Parse(sta.Replace(":62F:D251231EUR5,00", ":62F:C251231EUR5,00")).Result.Errors.Single().Message);
        Assert.Contains("euro", Mt940.Parse(sta.Replace("EUR0,00", "USD0,00")).Result.Errors.Single().Message);
        Assert.Contains("transactieregel", Mt940.Parse(sta.Replace(":61:2601011231D5,NMSCNONREF", ":61:XX")).Result.Errors.Single().Message);
    }
}

/// <summary>The bank import endpoints with camt.053 and MT940 files.</summary>
public class BankFormatImportTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    [Fact]
    public async Task Camt053_imports_post_like_csv_and_the_same_file_is_refused_twice()
    {
        var c = await Client.NewOwner(f);
        var (p, commit) = await c.Import(BankFormatParserTests.Bank("camt053-v02.xml"), "afschrift.xml");
        Assert.True(commit is not null, p.Body?.ToJsonString());
        Assert.Equal(Camt053.ParserVersion, p.S("format"));
        Assert.Equal(3, commit!.Path("posted")!.GetValue<int>());
        var items = (await c.Get("/bank-items")).Body!.AsArray();
        Assert.Equal(3, items.Count);
        var receipt = items.First(i => i!["bank_reference"]!.GetValue<string>() == "CAMT-REF-0001")!;
        Assert.Equal(("Klant Testbedrijf B.V.", "484.00"), (receipt["counterparty_name"]!.GetValue<string>(), receipt["amount"]!.GetValue<string>()));

        var (again, _) = await c.Import(BankFormatParserTests.Bank("camt053-v02.xml"), "afschrift.xml");
        Assert.Equal("DUPLICATE_FILE", again.S("code"));
    }

    [Fact]
    public async Task Mt940_imports_and_overlapping_rows_are_held_for_review()
    {
        var c = await Client.NewOwner(f);
        var (p, commit) = await c.Import(BankFormatParserTests.Bank("mt940-ing.sta"), "afschrift.sta");
        Assert.True(commit is not null, p.Body?.ToJsonString());
        Assert.Equal((Mt940.ParserVersion, 3), (p.S("format"), commit!.Path("posted")!.GetValue<int>()));
        // The same statement again with a different first line (another file) overlaps completely: all rows held.
        var (p2, commit2) = await c.Import(BankFormatParserTests.Bank("mt940-ing.sta").Replace(":20:P260319000000001", ":20:P260319000000002"), "opnieuw.sta");
        Assert.True(commit2 is not null, p2.Body?.ToJsonString());
        Assert.Equal((0, 3), (commit2!.Path("posted")!.GetValue<int>(), commit2.Path("heldForReview")!.GetValue<int>()));
    }

    [Fact]
    public async Task A_statement_of_another_account_is_refused_and_nothing_is_stored()
    {
        var c = await Client.NewOwner(f);
        var other = BankFormatParserTests.Bank("camt053-v02.xml").Replace("<IBAN>NL00TEST0000000001</IBAN>", "<IBAN>NL00TEST0000000099</IBAN>");
        var (p, commit) = await c.Import(other, "ander.xml");
        Assert.Null(commit);
        Assert.Contains("NL00TEST0000000099", p.S("errors.0.message"));
        Assert.Null(p.Path("importId"));
    }
}
