using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Platform.Infrastructure.Redis;
using Platform.Infrastructure.Security;

namespace Platform.Infrastructure;

/// <summary>
/// Registers the Phase 1 infrastructure services.
/// Configuration keys (see src/Platform.Api/appsettings.json):
///   ConnectionStrings:MuseEngine — PostgreSQL connection string for
///     the app login (museengine_app). The DATABASE_URL environment
///     variable overrides it when set. The app login must be a
///     limited login, never a superuser: the startup guard refuses to
///     serve tenant data as a superuser, because a superuser bypasses
///     row-level security.
///   ConnectionStrings:MuseEngineMigrations — PostgreSQL connection
///     string for the separate migration login, used only by
///     MigrationRunner. See MigrationRunner.ResolveMigrationConnectionString.
///   Redis:ConnectionString — empty means caching is off (local dev).
/// </summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddMuseEngineInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var connectionString = Environment.GetEnvironmentVariable("DATABASE_URL")
            ?? configuration.GetConnectionString("MuseEngine")
            ?? throw new InvalidOperationException(
                "No database connection string. Set ConnectionStrings:MuseEngine " +
                "in appsettings.json or the DATABASE_URL environment variable.");

        services.AddSingleton<ITenantConnectionFactory>(
            new TenantConnectionFactory(connectionString));
        services.AddSingleton<IAuditLogWriter, AuditLogWriter>();
        services.AddSingleton<IKeyVault, LocalDevKeyVault>();
        services.AddSingleton(new RedisOptions(
            configuration["Redis:ConnectionString"]));
        services.AddSingleton<IRedisCache, RedisCache>();

        // Startup guard: refuses to serve tenant data as a database
        // superuser, fails fast with no key-vault master key, and logs
        // the Redis caching status. Registered here so every host that
        // uses this infrastructure gets it (Platform API and App Runner).
        services.AddHostedService<StartupChecksHostedService>();

        return services;
    }
}
