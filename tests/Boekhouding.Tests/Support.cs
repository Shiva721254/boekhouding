using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Boekhouding.Api.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using Npgsql;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Boekhouding.Tests;

public static class TestDb
{
    public static readonly string ConnString = Environment.GetEnvironmentVariable("TEST_CONNECTION_STRING")
        ?? "Host=127.0.0.1;Port=5432;Username=postgres;Password=postgres;Database=boekhouding_test";

    /// <summary>
    /// For the tests' own look behind the app (counting rows, simulating damage, pg_dump): a role that sees every
    /// workspace. In CI's second run the app connects as a login without BYPASSRLS (TEST_CONNECTION_STRING) and this
    /// is the superuser on the same database (TEST_ADMIN_CONNECTION_STRING), as in production, where backups run as postgres.
    /// </summary>
    public static readonly string AdminConnString = Environment.GetEnvironmentVariable("TEST_ADMIN_CONNECTION_STRING") ?? ConnString;

    /// <summary>Fresh public schema on the real PostgreSQL engine.</summary>
    public static async Task ResetSchema(string? conn = null)
    {
        await using var c = new NpgsqlConnection(conn ?? ConnString);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("drop schema if exists public cascade; create schema public;", c);
        await cmd.ExecuteNonQueryAsync();
    }

    public static Db Open(string? conn = null) => new(new NpgsqlDataSourceBuilder(conn ?? ConnString).Build());
    public static Db OpenAdmin() => Open(AdminConnString);
}

/// <summary>The real ASP.NET Core app against the test database; migrations run at startup.</summary>
public sealed class AppFactory(string? connString = null, Dictionary<string, string>? settings = null) : WebApplicationFactory<Program>
{
    public string ConnString { get; } = connString ?? TestDb.ConnString;
    /// <summary>E-mails the app sent (it never sends real mail in tests).</summary>
    public CapturingMailer Mail { get; } = new();
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(s => s.AddSingleton<IMailer>(Mail));
        builder.UseSetting("ConnectionStrings:Default", ConnString);
        builder.UseSetting("Session:SecureCookie", "false");
        builder.UseSetting("WebDist", "/nonexistent");
        builder.UseSetting("Jobs:Enabled", "false"); // tests run jobs directly with Jobs.RunOnce
        // Two-step login is mandatory in the product (D-SEC-1). Most tests exercise bookkeeping with password-only users;
        // MandatoryMfaTests switches it on.
        builder.UseSetting("Auth:MfaRequired", "false");
        // The product is invitation-only (Auth:OpenSignup off). Tests create owners through sign-up; InvitationTests switches it off.
        builder.UseSetting("Auth:OpenSignup", "true");
        builder.UseEnvironment("Testing");
        foreach (var (k, v) in settings ?? []) builder.UseSetting(k, v);
    }
}

public sealed class CapturingMailer : IMailer
{
    public ConcurrentQueue<MailMessage> Sent { get; } = new();
    /// <summary>Set to simulate a mail server that does not accept the message.</summary>
    public Exception? Fail { get; set; }
    public Task SendAsync(MailMessage m, CancellationToken ct) { if (Fail is { } e) throw e; Sent.Enqueue(m); return Task.CompletedTask; }

    /// <summary>Mail goes out in the background: wait until at least n messages arrived (or the timeout passed).</summary>
    public async Task<List<MailMessage>> WaitFor(int n, int ms = 5000)
    {
        for (var waited = 0; Sent.Count < n && waited < ms; waited += 50) await Task.Delay(50);
        return [.. Sent];
    }
}

public sealed record Res(HttpStatusCode Status, JsonNode? Body, byte[] Raw, HttpResponseMessage Message)
{
    public int Code => (int)Status;
    public string S(string path) => Path(path)!.GetValue<string>();
    public JsonNode? Path(string path)
    {
        JsonNode? n = Body;
        foreach (var p in path.Split('.')) n = int.TryParse(p, out var i) ? n?[i] : n?[p];
        return n;
    }
    public string? Header(string h) => Message.Headers.TryGetValues(h, out var v) ? v.First() : Message.Content.Headers.TryGetValues(h, out var w) ? w.First() : null;
}

/// <summary>A logged-in API client (cookie + CSRF header) that goes through real HTTP routing.</summary>
public sealed class Client(HttpClient http, string workspaceId = "")
{
    public HttpClient Http { get; } = http;
    public string WorkspaceId { get; set; } = workspaceId;
    public string Csrf { get; set; } = "";
    public const string Password = "test-wachtwoord-123";

    public Client As(string workspaceId) => new(Http, workspaceId) { Csrf = Csrf };

    string Url(string url) => url.StartsWith("/api/") ? url : $"/api/v1/workspaces/{WorkspaceId}{(url == "/" ? "/" : url)}";

    public async Task<Res> Send(HttpMethod method, string url, object? body = null, Dictionary<string, string>? headers = null)
    {
        var req = new HttpRequestMessage(method, Url(url));
        if (body is not null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (Csrf != "") req.Headers.Add("X-CSRF-Token", Csrf);
        foreach (var (k, v) in headers ?? []) req.Headers.TryAddWithoutValidation(k, v);
        var r = await Http.SendAsync(req);
        var raw = await r.Content.ReadAsByteArrayAsync();
        var ct = r.Content.Headers.ContentType?.MediaType ?? "";
        return new Res(r.StatusCode, ct.Contains("json") && raw.Length > 0 ? JsonNode.Parse(raw) : null, raw, r);
    }

    public Task<Res> Get(string url) => Send(HttpMethod.Get, url);
    /// <summary>POST with a fresh Idempotency-Key unless idem is false or a key is given.</summary>
    public Task<Res> Post(string url, object? body = null, object? idem = null) =>
        Send(HttpMethod.Post, url, body ?? new { }, idem is false ? null : new() { ["Idempotency-Key"] = idem as string ?? $"t-{Guid.NewGuid()}" });

    public static object Business(Dictionary<string, object?>? over = null)
    {
        var b = new Dictionary<string, object?>
        {
            ["name"] = "Test ZZP", ["legalName"] = "Test ZZP (synthetisch)", ["addressLine"] = "Teststraat 1", ["postalCode"] = "1000 AA", ["city"] = "Amsterdam",
            ["kvkNumber"] = "11112222", ["vatNumber"] = "NL000011112B01", ["iban"] = "NL00TEST0000000001", ["fiscalYear"] = 2026,
        };
        foreach (var (k, v) in over ?? []) b[k] = v;
        return b;
    }

    public static async Task<Client> Login(AppFactory f, string email, string workspaceId)
    {
        var http = f.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        var r = await http.PostAsJsonAsync("/api/v1/auth/login", new { email, password = Password });
        if (!r.IsSuccessStatusCode) throw new Exception($"login failed {r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        var body = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        return new Client(http, workspaceId) { Csrf = body["csrfToken"]!.GetValue<string>() };
    }

    public static async Task<Client> NewOwner(AppFactory f, string? tag = null, Dictionary<string, object?>? biz = null)
    {
        tag ??= Guid.NewGuid().ToString("N")[..8];
        var email = $"eigenaar-{tag}@voorbeeld.test";
        var http = f.CreateClient();
        var r = await http.PostAsJsonAsync("/api/v1/auth/signup", new { email, password = Password, displayName = $"Eigenaar {tag}", business = Business(biz) });
        if (r.StatusCode != HttpStatusCode.Created) throw new Exception($"signup failed {await r.Content.ReadAsStringAsync()}");
        var ws = JsonNode.Parse(await r.Content.ReadAsStringAsync())!["workspaceId"]!.GetValue<string>();
        return await Login(f, email, ws);
    }

    public async Task<string> Customer(string name = "Klant Testbedrijf B.V.")
    {
        var r = await Post("/customers", new { name, addressLine = "Proefweg 10", postalCode = "2000 AA", city = "Leiden", vatNumber = "NL000000000B01", paymentTermsDays = 30 }, false);
        Assert.Equal(201, r.Code);
        return r.S("id");
    }

    public async Task<(string Id, string Number, string EntryId)> IssuedInvoice(string customerId, string date = "2026-03-02", string unitPrice = "1000.00", string quantity = "1", string vatCode = "NL_HIGH_21")
    {
        var d = await Post("/sales-invoices", new
        {
            customerId, invoiceDate = date, supplyDate = date == "2026-03-02" ? "2026-03-01" : date,
            lines = new[] { new { description = "Advieswerk maart", quantity, unitPrice, vatCode } },
        }, false);
        Assert.True(d.Code == 201, d.Body?.ToJsonString());
        var i = await Post($"/sales-invoices/{d.S("id")}/issue");
        Assert.True(i.Code == 200, i.Body?.ToJsonString());
        return (d.S("id"), i.S("number"), i.S("journalEntryId"));
    }

    public static string Csv(params string[] rows) => string.Join('\n', ["Datum;Bedrag;Tegenrekening;Naam tegenpartij;Omschrijving;Referentie", .. rows]) + "\n";

    public async Task<(Res Preview, Res? Commit)> Import(string content, string fileName = "afschrift.csv")
    {
        var accts = await Get("/bank-accounts");
        if (accts.Code != 200 || accts.Path("0.id") is null) throw new Exception($"bank-accounts: {accts.Code} {System.Text.Encoding.UTF8.GetString(accts.Raw)}");
        var p = await Post("/bank-imports", new { bankAccountId = accts.S("0.id"), fileName, content }, false);
        if (p.Code != 200 || p.Path("importId") is null) return (p, null);
        return (p, await Post($"/bank-imports/{p.S("importId")}/commit"));
    }

    /// <summary>Import one receipt row and return that bank item.</summary>
    public async Task<JsonNode> Receipt(string amount, string date = "16-03-2026", string? reference = null)
    {
        reference ??= Guid.NewGuid().ToString("N")[..10];
        await Import(Csv($"{date};{amount};NL00TEST01;Klant;Betaling;{reference}"), $"{reference}.csv");
        var items = (await Get("/bank-items")).Body!.AsArray();
        return items.First(i => i!["bank_reference"]!.GetValue<string>() == reference)!;
    }

    /// <summary>Lines of an entry as [code, debit, credit], sorted by account code.</summary>
    public async Task<List<string[]>> EntryLines(string entryId)
    {
        var r = await Get($"/journal-entries/{entryId}");
        return r.Body!["lines"]!.AsArray().Select(l => new[] { l!["code"]!.GetValue<string>(), l["debit"]!.GetValue<string>(), l["credit"]!.GetValue<string>() })
            .OrderBy(x => x[0], StringComparer.Ordinal).ToList();
    }

    public async Task<string> BalanceOf(string code, string to = "2026-12-31")
    {
        var tb = await Get($"/reports/trial-balance?from=2026-01-01&to={to}");
        var row = tb.Body!["rows"]!.AsArray().FirstOrDefault(r => r!["code"]!.GetValue<string>() == code);
        return row is null ? "0.00" : row["closing"]!.GetValue<string>();
    }
}

public static class Fixture
{
    public static readonly JsonNode Slice = Load("slice.expected.json");
    public static readonly JsonNode Quote = Load("quote.expected.json");
    public static readonly JsonNode PayablesAgeing = Load("payables-ageing.expected.json");
    public static readonly JsonNode RecurringInvoice = Load("recurring-invoice.expected.json");
    public static readonly JsonNode VatRounding = Load("vat-rounding.expected.json");
    public static readonly JsonNode VatReturn = Load("vat-return.expected.json");
    public static readonly JsonNode SmallBusinessScheme = Load("small-business-scheme.expected.json");
    public static readonly JsonNode ResultToEquity = Load("result-to-equity.expected.json");
    public static readonly JsonNode CashBasis = Load("cash-basis.expected.json");
    public static readonly JsonNode EuConsumerLimit = Load("eu-consumer-limit.expected.json");
    public static readonly JsonNode OpeningAsset = Load("opening-asset.expected.json");
    public static readonly JsonNode Depreciation = Load("depreciation.expected.json");
    public static readonly JsonNode ReverseChargeSales = Load("reverse-charge-sales.expected.json");
    public static readonly JsonNode PurchasesAbroad = Load("purchases-abroad.expected.json");
    public static readonly JsonNode VatCorrection = Load("vat-correction.expected.json");
    public static readonly JsonNode ReverseBill = Load("reverse-bill.expected.json");
    public static readonly JsonNode BillPayment = Load("bill-payment.expected.json");
    public static readonly JsonNode BankBooking = Load("bank-booking.expected.json");
    public static readonly JsonNode Kia = Load("kia.expected.json");
    public static readonly JsonNode RgsCode = Load("rgs-code.expected.json");
    public static readonly JsonNode EquityOverview = Load("equity-overview.expected.json");
    public static readonly JsonNode TurnoverAccounts = Load("turnover-accounts.expected.json");
    public static readonly JsonNode LedgerAccounts = Load("ledger-accounts.expected.json");
    public static readonly JsonNode EditParty = Load("edit-party.expected.json");
    public static readonly JsonNode InvoiceEmail = Load("invoice-email.expected.json");
    public static readonly JsonNode PaymentReminder = Load("payment-reminder.expected.json");
    public static readonly JsonNode PartialCredit = Load("partial-credit.expected.json");
    public static readonly JsonNode Refund = Load("refund.expected.json");
    public static readonly JsonNode OpeningItems = Load("opening-items.expected.json");
    public static readonly JsonNode OpeningItemsImport = Load("opening-items-import.expected.json");
    public static readonly JsonNode InvoiceDeadline = Load("invoice-deadline.expected.json");
    public static readonly JsonNode YearEnd = Load("year-end-close.expected.json");
    public static readonly JsonNode Security = Load("security.expected.json");
    public static readonly JsonNode Invitations = Load("invitations.expected.json");
    public static readonly JsonNode PasswordReset = Load("password-reset.expected.json");
    public static readonly JsonNode Totp = Load("mfa-totp.expected.json");
    public static readonly JsonNode Throttle = Load("login-throttle.expected.json");
    public static readonly JsonNode Rls = Load("row-level-security.expected.json");
    public static readonly JsonNode PartyErasure = Load("party-erasure.expected.json");
    public static readonly JsonNode Retention = Load("retention.expected.json");
    public static readonly JsonNode MandatoryMfa = Load("mandatory-mfa.expected.json");

    static JsonNode Load(string file) => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", file)))!;

    public static List<string[]> Lines(string name, JsonNode? doc = null) => (doc ?? Slice)["journals"]![name]!.AsArray()
        .Select(l => l!.AsArray().Select(x => x!.GetValue<string>()).ToArray()).OrderBy(x => x[0], StringComparer.Ordinal).ToList();

    public static string S(string path, JsonNode? doc = null)
    {
        JsonNode? n = doc ?? Slice;
        foreach (var p in path.Split('|')) n = n?[p];
        return n!.GetValue<string>();
    }
}
