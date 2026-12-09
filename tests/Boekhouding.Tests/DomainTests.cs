using Boekhouding.Api.Domain;
using Boekhouding.Api.Modules;

namespace Boekhouding.Tests;

public class MoneyTests
{
    [Fact] public void Decimal_arithmetic_is_exact() => Assert.Equal(0.3m, 0.1m + 0.2m);

    [Fact]
    public void Parse_refuses_silent_precision_loss()
    {
        Assert.Throws<MoneyException>(() => Money.Parse("1.005"));
        Assert.Equal(1m, Money.Parse("1.000"));
        Assert.Equal("1210.00", Money.Str(Money.Parse("1210")));
    }

    [Theory] // Belastingdienst example: 20.124 -> 20.12, 20.125 -> 20.13; symmetric for credit notes
    [InlineData("20.124", "20.12")]
    [InlineData("20.125", "20.13")]
    [InlineData("-20.125", "-20.13")]
    public void Rounds_half_away_from_zero(string input, string expected) =>
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), Money.RoundCents(decimal.Parse(input, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void Vat_at_21_and_9_percent()
    {
        Assert.Equal(210.00m, Money.VatOn(1000m, 2100));
        Assert.Equal(1.13m, Money.VatOn(12.50m, 900)); // 1.125 -> 1.13
        Assert.Equal(-1.13m, Money.VatOn(-12.50m, 900));
    }

    [Fact]
    public void Line_net_rounds_quantity_times_price()
    {
        Assert.Equal(100.00m, Money.LineNet(3m, 33.3333m));
        Assert.Equal(0.01m, Money.LineNet(0.5m, 0.0150m)); // 0.0075 -> 0.01
    }

    [Fact]
    public void Dutch_formats()
    {
        Assert.Equal("€ 1.210,00", Money.Euro(1210m));
        Assert.Equal("-€ 484,00", Money.Euro(-484m));
        Assert.Equal(1210.00m, Money.ParseDutch("1.210,00"));
        Assert.Equal(-12.5m, Money.ParseDutch("-12,5"));
        Assert.Equal(1234567.89m, Money.ParseDutch("1.234.567,89"));
        Assert.Throws<MoneyException>(() => Money.ParseDutch("12.50")); // ambiguous: decimal point or thousands dot
    }
}

public class VatTests
{
    static List<LineInput> Lines(int n, decimal price, string code = "NL_HIGH_21") =>
        Enumerable.Range(0, n).Select(i => new LineInput($"r{i}", 1, price, code)).ToList();

    [Fact]
    public void Per_invoice_and_per_line_rounding_can_differ()
    {
        Assert.Equal(0.16m, Vat.Calculate(Lines(3, 0.25m), RoundingMethod.PerInvoice).Vat); // 0.75 x 21% = 0.1575 -> 0.16
        Assert.Equal(0.15m, Vat.Calculate(Lines(3, 0.25m), RoundingMethod.PerLine).Vat);    // 3 x (0.0525 -> 0.05)
    }

    [Fact]
    public void Mixed_rates_are_grouped()
    {
        var k = Vat.Calculate([.. Lines(1, 100m, "NL_HIGH_21"), .. Lines(1, 100m, "NL_LOW_9")], RoundingMethod.PerInvoice);
        Assert.Equal([("NL_HIGH_21", 100m, 21m), ("NL_LOW_9", 100m, 9m)], k.Groups.Select(g => (g.VatCode, g.Base, g.Vat)).ToList());
        Assert.Equal(230m, k.Gross);
    }

    [Fact]
    public void Slice_invoice_is_1000_plus_210()
    {
        var k = Vat.Calculate(Lines(1, 1000m), RoundingMethod.PerInvoice);
        Assert.Equal((1000m, 210m, 1210m), (k.Net, k.Vat, k.Gross));
    }

    [Theory]
    [InlineData("KOR")] [InlineData("EXEMPT")] [InlineData("NL_ZERO_0")] [InlineData("REVERSE_CHARGE_NL")] [InlineData("EU_B2B_SERVICES")] [InlineData("OSS")] [InlineData("NOPE")]
    public void Unsupported_treatments_are_blocked(string code) =>
        Assert.Throws<VatBlockedException>(() => Vat.Calculate(Lines(1, 10m, code), RoundingMethod.PerInvoice));

    [Fact]
    public void Credit_note_mirrors_signs() =>
        Assert.Equal(-1210m, Vat.Calculate([new LineInput("x", -1, 1000m, "NL_HIGH_21")], RoundingMethod.PerInvoice).Gross);

    [Fact]
    public void Whole_euro_return_presentation()
    {
        Assert.Equal(210m, Money.WholeEurosDown(210.99m));
        Assert.Equal(-1m, Money.WholeEurosDown(-0.50m));
    }
}

public class BankCsvTests
{
    const string Head = "Datum;Bedrag;Tegenrekening;Naam tegenpartij;Omschrijving;Referentie";

    [Fact]
    public void Parses_template_with_bom_and_quotes()
    {
        var r = BankCsv.Parse($"﻿{Head}\n16-03-2026;484,00;NL00 TEST 0987;\"Klant; B.V.\";\"Betaling \"\"2026-0001\"\"\";R1\n");
        Assert.Empty(r.Errors);
        var row = Assert.Single(r.Rows);
        Assert.Equal((new DateOnly(2026, 3, 16), 484.00m, "NL00TEST0987", "Klant; B.V.", "Betaling \"2026-0001\""),
            (row.BookingDate, row.Amount, row.CounterpartyIban, row.CounterpartyName, row.Description));
    }

    [Fact]
    public void Reports_row_errors_instead_of_guessing()
    {
        var r = BankCsv.Parse($"{Head}\n31-02-2026;1,00;;;;\n01-03-2026;abc;;;;\n01-03-2026;0,00;;;;\n01-03-2026;1,00;;;\n");
        Assert.Empty(r.Rows);
        Assert.Equal([2, 3, 4, 5], r.Errors.Select(e => e.RowNo));
    }

    [Fact] public void Rejects_wrong_header() => Assert.Contains("kolomkoppen", BankCsv.Parse("Date,Amount\n").Errors[0].Message);

    [Fact]
    public void Identical_rows_in_one_file_get_distinct_keys()
    {
        var r = BankCsv.Parse($"{Head}\n17-03-2026;-25,00;X;P;Park;\n17-03-2026;-25,00;X;P;Park;\n");
        Assert.Equal(["2026-03-17|-25.00|X|Park|#1", "2026-03-17|-25.00|X|Park|#2"], BankCsv.OccurrenceKeys(r.Rows));
    }
}

public class ExportAndPdfTests
{
    [Fact]
    public void Csv_cells_neutralise_formulas_but_not_numbers()
    {
        Assert.Equal("\"'=HYPERLINK(\"\"x\"\")\"", Reporting.CsvCell("=HYPERLINK(\"x\")"));
        Assert.Equal("'@SUM(A1)", Reporting.CsvCell("@SUM(A1)"));
        Assert.Equal("-484.00", Reporting.CsvCell(-484.00m, numeric: true));
        Assert.Equal("\"a;b\"", Reporting.CsvCell("a;b"));
    }

    [Fact]
    public void Pdf_is_valid_and_deterministic()
    {
        byte[] Make() => new SimplePdf { Title = "Factuur 2026-0001", Created = new DateTimeOffset(2026, 3, 2, 10, 0, 0, TimeSpan.Zero) }
            .Line("FACTUUR", 20, true).Line("Totaal: € 1.210,00 (incl. btw)").Render();
        var a = Make();
        Assert.Equal("%PDF-1.4", System.Text.Encoding.ASCII.GetString(a, 0, 8));
        Assert.Equal(a, Make());
        Assert.Contains("\\200 1.210,00", System.Text.Encoding.Latin1.GetString(a)); // euro sign in WinAnsi
    }

    [Fact]
    public void Upload_sniffing_uses_content()
    {
        Assert.Equal("application/pdf", Purchases.SniffMime("%PDF-1.7"u8.ToArray()));
        Assert.Equal("image/jpeg", Purchases.SniffMime([0xff, 0xd8, 0xff, 0xe0]));
        Assert.Null(Purchases.SniffMime("<html>"u8.ToArray()));
    }
}
