using System.IO.Compression;
using System.Text;
using Boekhouding.Api.Domain;
using Dapper;
using Npgsql;

namespace Boekhouding.Tests;

/// <summary>
/// Logo on invoice PDFs (migration 018). Test images in tests/fixtures/logos are synthetic (made with Pillow):
///  logo-rgba.png    60 × 24, transparent background; x 0-29 opaque blue (20,60,200); x 30-59, y 6-17 red at alpha 128
///  logo-palette.png 60 × 24, 1-bit palette, index 0 white and transparent (tRNS), x 10-49, y 4-19 index 1 = blue
///  logo.jpg         the RGBA image flattened to RGB, baseline JPEG
///  logo-cmyk.jpg, logo-interlaced.png: refused with a message that says what to do.
/// </summary>
public class LogoTests : IAsyncLifetime
{
    static byte[] Img(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "logos", name));
    static byte[] Inflate(byte[] z) { using var s = new ZLibStream(new MemoryStream(z), CompressionMode.Decompress); using var m = new MemoryStream(); s.CopyTo(m); return m.ToArray(); }
    static string Text(byte[] pdf) => Encoding.Latin1.GetString(pdf);

    AppFactory f = null!;
    public async Task InitializeAsync() { await TestDb.ResetSchema(); f = new AppFactory(); }
    public async Task DisposeAsync() => await f.DisposeAsync();

    [Fact]
    public void Png_with_transparency_becomes_colour_plus_soft_mask()
    {
        var img = PdfImage.Parse(Img("logo-rgba.png"));
        Assert.Equal((60, 24, "/DeviceRGB", "/FlateDecode"), (img.Width, img.Height, img.ColorSpace, img.Filter));
        var rgb = Inflate(img.Data); var a = Inflate(img.Alpha!);
        Assert.Equal((60 * 24 * 3, 60 * 24), (rgb.Length, a.Length));
        Assert.Equal(new byte[] { 20, 60, 200 }, rgb[..3]);           // (0,0) blue
        Assert.Equal((255, 0, 128), (a[0], a[30], a[10 * 60 + 35]));  // opaque, transparent, half
    }

    [Fact]
    public void Palette_png_with_transparent_index_and_jpeg_are_read()
    {
        var p = PdfImage.Parse(Img("logo-palette.png"));
        var rgb = Inflate(p.Data); var a = Inflate(p.Alpha!);
        Assert.Equal((0, 255), (a[0], a[10 * 60 + 20]));
        Assert.Equal(new byte[] { 20, 60, 200 }, rgb.AsSpan((10 * 60 + 20) * 3, 3).ToArray());

        var jpg = Img("logo.jpg");
        var j = PdfImage.Parse(jpg);
        Assert.Equal((60, 24, "/DeviceRGB", "/DCTDecode", (byte[]?)null), (j.Width, j.Height, j.ColorSpace, j.Filter, j.Alpha));
        Assert.Equal(jpg, j.Data); // embedded as it is
    }

    [Theory]
    [InlineData("logo-cmyk.jpg", "CMYK")]
    [InlineData("logo-interlaced.png", "interlaced")]
    public void Unsupported_images_are_refused_with_advice(string file, string word) =>
        Assert.Contains(word, Assert.Throws<FormatException>(() => PdfImage.Parse(Img(file))).Message);

    [Fact]
    public void Other_files_are_refused() =>
        Assert.Throws<FormatException>(() => PdfImage.Parse("%PDF-1.4 niet een plaatje"u8.ToArray()));

    [Fact]
    public void Pdf_places_the_logo_top_right_on_page_one_only_and_stays_deterministic()
    {
        SimplePdf Make(PdfImage? logo, int lines)
        {
            var pdf = new SimplePdf { Title = "Factuur 2026-0001", Created = new DateTimeOffset(2026, 3, 2, 10, 0, 0, TimeSpan.Zero), Logo = logo };
            pdf.Line("FACTUUR", 20, true);
            for (var i = 0; i < lines; i++) pdf.Line($"Regel {i}");
            return pdf;
        }
        var logo = PdfImage.Parse(Img("logo-rgba.png"));
        var bytes = Make(logo, 80).Render();
        Assert.Equal(bytes, Make(logo, 80).Render());
        var t = Text(bytes);
        // 60 × 24 px fitted in 150 × 60 pt -> 150 × 60 pt; right edge at 595 - 50 = 545, top at 812.
        Assert.Contains("q 150 0 0 60 395 752 cm /Im1 Do Q", t);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(t, "/Im1 Do"));
        Assert.Contains("/Subtype /Image /Width 60 /Height 24 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode /SMask", t);
        Assert.True(Make(null, 3).Render().Length < bytes.Length);
        Assert.DoesNotContain("/XObject", Text(Make(null, 3).Render()));
    }

    [Fact]
    public async Task Owner_sets_the_logo_and_an_issued_invoice_keeps_the_logo_it_was_issued_with()
    {
        var c = await Client.NewOwner(f, "logo");
        var cust = await c.Customer();
        var put = await c.Send(HttpMethod.Put, "/logo", new { fileName = "logo.png", contentBase64 = Convert.ToBase64String(Img("logo-rgba.png")) });
        Assert.True(put.Code == 200, put.Body?.ToJsonString());
        Assert.Equal((60, 24), (put.Path("width")!.GetValue<int>(), put.Path("height")!.GetValue<int>()));
        Assert.True((await c.Get("/")).Path("has_logo")!.GetValue<bool>());
        Assert.Equal(Img("logo-rgba.png"), (await c.Get("/logo")).Raw);

        var a = await c.IssuedInvoice(cust);
        var pdfA = (await c.Get($"/sales-invoices/{a.Id}/pdf")).Raw;
        Assert.Contains("/Im1 Do", Text(pdfA));

        // A new logo: the old invoice keeps its PDF and its snapshot still names the first logo.
        Assert.Equal(200, (await c.Send(HttpMethod.Put, "/logo", new { fileName = "logo.jpg", contentBase64 = Convert.ToBase64String(Img("logo.jpg")) })).Code);
        Assert.Equal(pdfA, (await c.Get($"/sales-invoices/{a.Id}/pdf")).Raw);
        await using (var conn = new NpgsqlConnection(TestDb.ConnString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("select set_config('app.workspace_id', @ws, false)", new { ws = c.WorkspaceId }); // row-level security
            Assert.Equal(put.S("documentId"), await conn.ExecuteScalarAsync<string>("select snapshot->>'logoDocumentId' from sales_invoice where id=@id::uuid", new { id = a.Id }));
        }
        var b = await c.IssuedInvoice(cust);
        Assert.Contains("/Filter /DCTDecode", Text((await c.Get($"/sales-invoices/{b.Id}/pdf")).Raw));

        Assert.Equal(200, (await c.Send(HttpMethod.Delete, "/logo")).Code);
        Assert.False((await c.Get("/")).Path("has_logo")!.GetValue<bool>());
        Assert.Equal(404, (await c.Get("/logo")).Code);
        var d = await c.IssuedInvoice(cust);
        Assert.DoesNotContain("/Im1", Text((await c.Get($"/sales-invoices/{d.Id}/pdf")).Raw));
        Assert.Equal(pdfA, (await c.Get($"/sales-invoices/{a.Id}/pdf")).Raw);

        var audit = (await c.Get("/audit-events")).Body!.AsArray().Select(x => x!["action"]!.GetValue<string>()).ToList();
        Assert.Equal(2, audit.Count(x => x == "workspace.logo_set"));
        Assert.Single(audit, x => x == "workspace.logo_removed");
    }

    [Fact]
    public async Task Only_the_owner_changes_the_logo_and_bad_files_are_refused()
    {
        var owner = await Client.NewOwner(f, "logo2");
        var bad = await owner.Send(HttpMethod.Put, "/logo", new { fileName = "logo.jpg", contentBase64 = Convert.ToBase64String(Img("logo-cmyk.jpg")) });
        Assert.Equal(422, bad.Code);
        Assert.Contains("CMYK", bad.S("title") + bad.Body!.ToJsonString());
        Assert.Equal(422, (await owner.Send(HttpMethod.Put, "/logo", new { fileName = "x.png", contentBase64 = "niet-base64!" })).Code);

        await Client.NewOwner(f, "logo2b");
        Assert.Equal(200, (await owner.Post("/members", new { email = "eigenaar-logo2b@voorbeeld.test", role = "bookkeeper" }, false)).Code);
        var bk = await Client.Login(f, "eigenaar-logo2b@voorbeeld.test", owner.WorkspaceId);
        Assert.Equal(403, (await bk.Send(HttpMethod.Put, "/logo", new { fileName = "logo.png", contentBase64 = Convert.ToBase64String(Img("logo-rgba.png")) })).Code);
        Assert.Equal(403, (await bk.Send(HttpMethod.Delete, "/logo")).Code);
    }
}
