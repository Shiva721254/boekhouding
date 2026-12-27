using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Boekhouding.Api;
using Boekhouding.Api.Infrastructure;
using Boekhouding.Api.Modules;
using Microsoft.Extensions.FileProviders;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(o => Api.Configure(o.SerializerOptions));
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 15 * 1024 * 1024);

// The local default is only for development; anywhere else a missing connection string stops the app instead of
// silently trying a well-known password.
var connString = builder.Configuration.GetConnectionString("Default")
    ?? (builder.Environment.IsDevelopment() ? "Host=127.0.0.1;Port=5432;Username=postgres;Password=postgres;Database=boekhouding"
        : throw new InvalidOperationException("ConnectionStrings:Default is not set. Set it through an environment variable or a secret store."));
var dataSource = new NpgsqlDataSourceBuilder(connString).Build();
var db = new Db(dataSource);
builder.Services.AddSingleton(db);
// Encrypts MFA secrets at rest. In production, set DataProtection:KeysPath to a persistent, private folder (outside the repository);
// losing the keys means users must set up MFA again.
var dp = builder.Services.AddDataProtection().SetApplicationName("Boekhouding");
if (builder.Configuration["DataProtection:KeysPath"] is { Length: > 0 } keysPath) dp.PersistKeysToFileSystem(new DirectoryInfo(keysPath));

// E-mail (forgot password): SMTP when Mail:SmtpHost is set, .eml files in Mail:PickupDirectory for development, else nothing.
var mailOptions = MailOptions.Read(builder.Configuration);
builder.Services.AddSingleton(mailOptions);
builder.Services.AddSingleton<MailQueue>();
if (mailOptions.SmtpHost is { Length: > 0 }) builder.Services.AddSingleton<IMailer>(new SmtpMailer(mailOptions));
else if (mailOptions.PickupDirectory is { Length: > 0 }) builder.Services.AddSingleton<IMailer>(new PickupMailer(mailOptions));
else builder.Services.AddSingleton<IMailer, NullMailer>();
builder.Services.AddHostedService<MailSender>();

var jobOptions = JobOptions.From(builder.Configuration);
builder.Services.AddSingleton(jobOptions);
if (jobOptions.Enabled && !args.Contains("--seed") && !args.Contains("--migrate-only") && !args.Contains("--invite-owner")) builder.Services.AddHostedService<JobRunner>();

var app = builder.Build();
// Release pooled connections on shutdown (an undisposed data source keeps them open).
app.Lifetime.ApplicationStopped.Register(() => dataSource.Dispose());

if (args.Contains("--migrate-only"))
{
    var applied = await db.MigrateAsync(log: Console.WriteLine);
    Console.WriteLine(applied.Count > 0 ? $"{applied.Count} migration(s) applied" : "database is up to date");
    return;
}
if (builder.Configuration.GetValue("Database:MigrateOnStartup", true)) await db.MigrateAsync(log: s => app.Logger.LogInformation("{Migration}", s));
// Operator command: invite a new business owner. Prints the one-time link path (append it to the site address).
if (Array.IndexOf(args, "--invite-owner") is var io and >= 0)
{
    var path = await Invitations.InviteOwner(db, args.ElementAtOrDefault(io + 1));
    Console.WriteLine($"Uitnodiging (7 dagen geldig, eenmalig): {(builder.Configuration["App:BaseUrl"] ?? "").TrimEnd('/')}{path}");
    return;
}
if (args.Contains("--seed"))
{
    Console.WriteLine(await Seed.Run(db));
    return;
}

// Behind a reverse proxy (TLS terminated there), trust X-Forwarded-For/-Proto from the listed proxy addresses only,
// so login limits per IP see the real client and not the proxy. Entries are addresses (10.0.0.4) or networks in CIDR form
// (10.0.0.0/23, for platforms whose proxy address changes). Empty = no proxy, headers ignored.
if (builder.Configuration["ReverseProxy:KnownProxies"] is { Length: > 0 } proxies)
{
    var fwd = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, ForwardLimit = 1 };
    fwd.KnownIPNetworks.Clear();
    fwd.KnownProxies.Clear();
    foreach (var p in proxies.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        if (p.Contains('/')) fwd.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(p));
        else fwd.KnownProxies.Add(System.Net.IPAddress.Parse(p));
    }
    app.UseForwardedHeaders(fwd);
}

var secure = builder.Configuration.GetValue("Session:SecureCookie", !app.Environment.IsDevelopment());
app.UseApiMiddleware(db, secure);
app.MapApi(db, secure);

// Serve the built Vue client (web/dist) from the same origin, with SPA fallback.
var webDist = builder.Configuration["WebDist"] ?? Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "..", "web", "dist"));
if (Directory.Exists(webDist))
{
    var files = new PhysicalFileProvider(webDist);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
    // no-cache = the browser asks the server first (304 when nothing changed). Without it a browser may keep showing the
    // screens of the previous version after an update.
    var options = new StaticFileOptions
    {
        FileProvider = files,
        OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache",
    };
    app.UseStaticFiles(options);
    app.MapFallbackToFile("index.html", options);
}

app.Run();

public partial class Program;
