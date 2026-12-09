using Microsoft.Extensions.Configuration;
using Platform.Infrastructure;

namespace Platform.Tests;

/// <summary>
/// The migration connection string, with no database: the environment
/// variable wins, then the configured MuseEngineMigrations value, then
/// (Development only) the app connection string. Outside Development
/// a missing migration connection string fails loudly instead of
/// silently running migrations as the app login.
/// </summary>
public sealed class MigrationConnectionStringTests
{
    private const string AppConnectionString = "Host=localhost;Port=5432;Database=museengine;Username=museengine_app;Password=<redacted>";
    private const string MigrationConnectionString = "Host=localhost;Port=5432;Database=museengine;Username=museengine_migrations;Password=<redacted>";
    private const string EnvMigrationConnectionString = "Host=localhost;Port=5432;Database=museengine;Username=museengine_migrations_env;Password=<redacted>";

    [Fact]
    public void Resolve_EnvironmentVariableWinsOverConfiguration()
    {
        try
        {
            Environment.SetEnvironmentVariable(
                MigrationRunner.MigrationConnectionStringVariable, EnvMigrationConnectionString);
            var configuration = ConfigurationWith(
                ("ConnectionStrings:MuseEngine", AppConnectionString),
                ("ConnectionStrings:MuseEngineMigrations", MigrationConnectionString));
            Assert.Equal(
                EnvMigrationConnectionString,
                MigrationRunner.ResolveMigrationConnectionString(configuration, isDevelopment: false));
        }
        finally
        {
            Environment.SetEnvironmentVariable(MigrationRunner.MigrationConnectionStringVariable, null);
        }
    }

    [Fact]
    public void Resolve_ConfigurationValueUsedWhenNoEnvironmentVariable()
    {
        try
        {
            Environment.SetEnvironmentVariable(MigrationRunner.MigrationConnectionStringVariable, null);
            var configuration = ConfigurationWith(
                ("ConnectionStrings:MuseEngine", AppConnectionString),
                ("ConnectionStrings:MuseEngineMigrations", MigrationConnectionString));
            Assert.Equal(
                MigrationConnectionString,
                MigrationRunner.ResolveMigrationConnectionString(configuration, isDevelopment: false));
        }
        finally
        {
            Environment.SetEnvironmentVariable(MigrationRunner.MigrationConnectionStringVariable, null);
        }
    }

    [Fact]
    public void Resolve_DevelopmentFallsBackToAppConnectionString()
    {
        // The Development fallback reads DATABASE_URL first, then the
        // app connection string, so clear DATABASE_URL here (other
        // test classes set it process-wide) and restore it after.
        var savedDatabaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");
        try
        {
            Environment.SetEnvironmentVariable(MigrationRunner.MigrationConnectionStringVariable, null);
            Environment.SetEnvironmentVariable("DATABASE_URL", null);
            var configuration = ConfigurationWith(
                ("ConnectionStrings:MuseEngine", AppConnectionString));
            Assert.Equal(
                AppConnectionString,
                MigrationRunner.ResolveMigrationConnectionString(configuration, isDevelopment: true));
        }
        finally
        {
            Environment.SetEnvironmentVariable(MigrationRunner.MigrationConnectionStringVariable, null);
            Environment.SetEnvironmentVariable("DATABASE_URL", savedDatabaseUrl);
        }
    }

    [Fact]
    public void Resolve_OutsideDevelopmentMissing_ThrowsClearError()
    {
        try
        {
            Environment.SetEnvironmentVariable(MigrationRunner.MigrationConnectionStringVariable, null);
            var configuration = ConfigurationWith(
                ("ConnectionStrings:MuseEngine", AppConnectionString));
            var exception = Assert.Throws<InvalidOperationException>(() =>
                MigrationRunner.ResolveMigrationConnectionString(configuration, isDevelopment: false));
            Assert.Contains("migration connection string", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("MUSEENGINE_MIGRATION_DATABASE_URL", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(MigrationRunner.MigrationConnectionStringVariable, null);
        }
    }

    private static IConfiguration ConfigurationWith(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(
                v => v.Key,
                v => (string?)v.Value))
            .Build();
}
