using Microsoft.AspNetCore.DataProtection;
using Boekhouding.Api;
using Boekhouding.Api.Infrastructure;
using Boekhouding.Api.Modules;
using Microsoft.Extensions.FileProviders;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(o => Api.Configure(o.SerializerOptions));
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 15 * 1024 * 1024);

var connString = builder.Configuration.GetConnectionString("Default")
    ?? "Host=127.0.0.1;Port=5432;Username=postgres;Password=postgres;Database=boekhouding";
var dataSource = new NpgsqlDataSourceBuilder(connString).Build();
var db = new Db(dataSource);
builder.Services.AddSingleton(db);
// Encrypts MFA secrets at rest. In production, set DataProtection:KeysPath to a persistent, private folder (outside the repository);
// losing the keys means users must set up MFA again.
var dp = builder.Services.AddDataProtection().SetApplicationName("Boekhouding");
if (builder.Configuration["DataProtection:KeysPath"] is { Length: > 0 } keysPath) dp.PersistKeysToFileSystem(new DirectoryInfo(keysPath));

var jobOptions = JobOptions.From(builder.Configuration);
builder.Services.AddSingleton(jobOptions);
if (jobOptions.Enabled && !args.Contains("--seed") && !args.Contains("--migrate-only")) builder.Services.AddHostedService<JobRunner>();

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
if (args.Contains("--seed"))
{
    Console.WriteLine(await Seed.Run(db));
    return;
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
    app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
    app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = files });
}

app.Run();

public partial class Program;
