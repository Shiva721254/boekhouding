using System.Text;
using System.Text.RegularExpressions;
using Boekhouding.Api.Domain;

namespace Boekhouding.Tests;

/// <summary>Long invoices: every line and the total must be in the PDF, spread over as many pages as needed.</summary>
public class PdfTests
{
    static readonly DateTimeOffset Issued = new(2026, 3, 2, 10, 0, 0, TimeSpan.Zero);

    static SimplePdf LongInvoice(int lines, string? longDescription = null)
    {
        var pdf = new SimplePdf { Title = "Factuur 2026-0042", Created = Issued };
        pdf.Line("FACTUUR", 20, true).Space();
        for (var i = 1; i <= lines; i++) pdf.Line(i == 1 && longDescription is not null ? longDescription : $"Regel {i:D3}  1 × € 10,00  (21% btw)  € 10,00");
        return pdf.Space().Line("Totaal te betalen: € 726,00", 12, true);
    }

    static string Text(byte[] pdf) => Encoding.Latin1.GetString(pdf);
    static int PageCount(byte[] pdf) => int.Parse(Regex.Match(Text(pdf), @"/Type /Pages /Kids \[[^\]]*\] /Count (\d+)").Groups[1].Value);
    // Shown strings with PDF escapes for brackets and backslashes undone (octal escapes such as \200 for € stay).
    static List<string> Shown(byte[] pdf) => Regex.Matches(Text(pdf), @"\(((?:\\.|[^\\)])*)\) Tj")
        .Select(m => Regex.Replace(m.Groups[1].Value, @"\\([()\\])", "$1")).ToList();

    [Fact]
    public void A_long_invoice_keeps_every_line_and_the_total_on_extra_pages()
    {
        var pdf = LongInvoice(60).Render();
        var shown = Shown(pdf);
        for (var i = 1; i <= 60; i++) Assert.Contains(shown, s => s.StartsWith($"Regel {i:D3}"));
        Assert.Contains("Totaal te betalen: \\200 726,00", shown);
        Assert.Equal(2, PageCount(pdf));
        Assert.Contains("Factuur 2026-0042 - pagina 1 van 2", shown);
        Assert.Contains("Factuur 2026-0042 - pagina 2 van 2", shown);
        Assert.Contains("Factuur 2026-0042 (vervolg)", shown);
        Assert.Equal(pdf, LongInvoice(60).Render()); // still deterministic
    }

    [Fact]
    public void A_short_invoice_is_one_page_without_page_numbers()
    {
        var pdf = LongInvoice(5).Render();
        Assert.Equal(1, PageCount(pdf));
        Assert.DoesNotContain(Shown(pdf), s => s.Contains("pagina"));
    }

    [Fact]
    public void A_long_line_is_wrapped_within_the_page_width()
    {
        var words = string.Join(' ', Enumerable.Range(1, 40).Select(i => $"werkzaamheden{i}"));
        var shown = Shown(LongInvoice(3, words).Render());
        var wrapped = shown.Where(s => s.Contains("werkzaamheden")).ToList();
        Assert.True(wrapped.Count > 1, "the long description should be split over several lines");
        Assert.Equal(words, string.Join(' ', wrapped));                          // nothing lost
        Assert.All(wrapped, s => Assert.True(SimplePdf.Width(s, 10, false) <= SimplePdf.TextWidth, s)); // nothing past the margin
    }
}

/// <summary>Through the API: an invoice with the maximum of 200 lines, issued and downloaded as PDF.</summary>
public class InvoicePdfApiTests : IAsyncLifetime
{
    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    [Fact]
    public async Task An_invoice_with_200_lines_has_every_line_and_the_total_in_its_pdf()
    {
        var c = await Client.NewOwner(f, "pdf");
        var cust = await c.Customer();
        var lines = Enumerable.Range(1, 200).Select(i => new { description = $"Uur {i:D3} advieswerk", quantity = "1", unitPrice = "10.00", vatCode = "NL_HIGH_21" }).ToArray();
        var d = await c.Post("/sales-invoices", new { customerId = cust, invoiceDate = "2026-03-02", supplyDate = "2026-03-01", lines }, false);
        Assert.True(d.Code == 201, d.Body?.ToJsonString());
        var issued = await c.Post($"/sales-invoices/{d.S("id")}/issue");
        Assert.True(issued.Code == 200, issued.Body?.ToJsonString());
        var pdf = await c.Get($"/sales-invoices/{d.S("id")}/pdf");
        Assert.Equal(200, pdf.Code);
        var text = Encoding.Latin1.GetString(pdf.Raw);
        for (var i = 1; i <= 200; i++) Assert.Contains($"(Uur {i:D3} advieswerk", text);
        Assert.Contains("(Totaal te betalen: \\200 2.420,00)", text); // 200 × € 10 + 21% btw
        var pages = int.Parse(Regex.Match(text, @"/Type /Pages /Kids \[[^\]]*\] /Count (\d+)").Groups[1].Value);
        Assert.True(pages >= 4, $"pages {pages}");
        Assert.Contains($"pagina {pages} van {pages})", text);
        if (Environment.GetEnvironmentVariable("PDF_OUT") is { Length: > 0 } outPath) await File.WriteAllBytesAsync(outPath, pdf.Raw);
    }
}
