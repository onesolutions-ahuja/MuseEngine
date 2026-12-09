using Platform.Api;
using Platform.Infrastructure;
using Platform.Infrastructure.Modules;
using Platform.Modules.AppSwitcher;
using Platform.Modules.CompanySetting;
using Platform.Modules.Identity;
using Platform.Modules.Metadata;
using Platform.Modules.NamedCredentials;
using Platform.Modules.Security;
using Platform.Modules.Store;
using Platform.Modules.Studio;
using Platform.Modules.Superadmin;

// MuseEngine — Platform API. One modular monolith: one ASP.NET Core host,
// one project per module (Modules 1–8). Phase 1 built the foundations;
// Phase 2 added Module 1 login (two-step, platform token, revocation).
// Permissions, Object Manager, App Studio and the rest arrive in later
// phases; their modules are registered here as skeletons.

var builder = WebApplication.CreateBuilder(args);

// --hash-password prints a PBKDF2 hash for a password (development
// setup only). It is how you create the first user by hand: paste the
// printed hash into the INSERT in the README's login section. It never
// touches the database.
if (args.Length == 2 && args[0] == "--hash-password")
{
    Console.WriteLine(PasswordHasher.Hash(args[1]));
    return;
}

// --migrate applies db/migrations/*.sql and exits. It is how a local
// Windows run sets up its database for the first time.
if (args.Contains("--migrate"))
{
    var connectionString = Environment.GetEnvironmentVariable("DATABASE_URL")
        ?? builder.Configuration.GetConnectionString("MuseEngine")
        ?? throw new InvalidOperationException(
            "No database connection string. Set ConnectionStrings:MuseEngine or DATABASE_URL.");
    var migrationsDirectory = FindMigrationsDirectory();
    var applied = await MigrationRunner.ApplyAsync(connectionString, migrationsDirectory);
    Console.WriteLine(applied.Count == 0
        ? "Migrations: nothing new to apply."
        : $"Migrations applied: {string.Join(", ", applied)}");
    return;
}

builder.Services.AddMuseEngineInfrastructure(builder.Configuration);

IModule[] modules =
[
    new IdentityModule(),
    new MetadataModule(),
    new StudioModule(),
    new SecurityModule(),
    new StoreModule(),
    new CompanySettingModule(),
    new AppSwitcherModule(),
    new NamedCredentialsModule(),
    new SuperadminModule(),
];
foreach (var module in modules)
{
    module.RegisterServices(builder.Services);
}
builder.Services.AddSingleton<IReadOnlyList<IModule>>(modules);

// The in-process publisher: App Studio Publish only inserts a queued
// job row, and this hosted service converts it and flips live —
// inside the API, so publish works with only the API and client
// running (no PublishWorker process needed on Vishal's PC).
builder.Services.AddHostedService<StudioPublishService>();

var app = builder.Build();

// Loud warning when no token signing key is configured: the login
// tokens then use a throwaway per-process key and stop working on
// restart. Set MUSEENGINE_TOKEN_SIGNING_KEY for any real use.
var signingKeyProvider = app.Services.GetRequiredService<TokenSigningKeyProvider>();
if (signingKeyProvider.IsDevelopmentFallback)
{
    app.Logger.LogWarning(
        "No token signing key is configured (MUSEENGINE_TOKEN_SIGNING_KEY). " +
        "Login tokens use a throwaway per-process key and stop working on restart. " +
        "Development only — never use this with real data.");
}

app.MapLoginEndpoints();
app.MapSecurityEndpoints();
app.MapMetadataEndpoints();
app.MapStoreEndpoints();
app.MapCompanySettingEndpoints();
app.MapAppSwitcherEndpoints();
app.MapNamedCredentialEndpoints();
app.MapSuperadminEndpoints();
app.MapStudioEndpoints();

// Published apps, served from the published-apps folder at /apps/<slug>.
app.MapPublishedApps(builder.Configuration);

app.MapGet("/", (IReadOnlyList<IModule> registeredModules) => Results.Ok(new
{
    platform = "MuseEngine",
    phase = "Superadmin — platform superadmin, tenant superadmin auto-create",
    modules = registeredModules
        .OrderBy(m => m.ModuleNumber)
        .Select(m => new { number = m.ModuleNumber, name = m.Name }),
}));

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    time = DateTimeOffset.UtcNow,
}));

app.Run();

static string FindMigrationsDirectory()
{
    // Walk up from the running app until a db/migrations folder is found.
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null)
    {
        var candidate = Path.Combine(directory.FullName, "db", "migrations");
        if (Directory.Exists(candidate))
        {
            return candidate;
        }

        directory = directory.Parent;
    }

    throw new DirectoryNotFoundException(
        "Could not find db/migrations. Run from the repo root or pass a DATABASE_URL and apply the SQL with psql.");
}
