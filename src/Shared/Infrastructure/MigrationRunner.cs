using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Platform.Infrastructure;

/// <summary>
/// Applies the plain SQL files in <c>db/migrations</c>, in filename order.
/// Each file is recorded in <c>schema_migrations</c>, so a file is never
/// applied twice. Never edit a file that has already been applied — add a
/// new one instead. Migrations run as a separate database login
/// (ConnectionStrings:MuseEngineMigrations), never as the app login:
/// the migration login owns the schema, the app login only gets grants
/// on the app's tables and must never own the tables or be given
/// BYPASSRLS. See <see cref="ResolveMigrationConnectionString"/>.
/// </summary>
public static class MigrationRunner
{
    /// <summary>The environment variable that overrides the migration connection string.</summary>
    public const string MigrationConnectionStringVariable = "MUSEENGINE_MIGRATION_DATABASE_URL";

    /// <summary>
    /// The connection string migrations run as. First the
    /// <c>MUSEENGINE_MIGRATION_DATABASE_URL</c> environment variable,
    /// then <c>ConnectionStrings:MuseEngineMigrations</c>. In
    /// Development only, when neither is set, the app connection
    /// string is used as a fallback so a local run keeps working
    /// before the DBA creates the migration login. Outside
    /// Development a missing migration connection string fails with
    /// a clear message instead of silently running migrations as the
    /// app login.
    /// </summary>
    public static string ResolveMigrationConnectionString(IConfiguration configuration, bool isDevelopment)
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(MigrationConnectionStringVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return fromEnvironment;
        }

        var fromConfiguration = configuration.GetConnectionString("MuseEngineMigrations");
        if (!string.IsNullOrWhiteSpace(fromConfiguration))
        {
            return fromConfiguration;
        }

        if (isDevelopment)
        {
            return Environment.GetEnvironmentVariable("DATABASE_URL")
                ?? configuration.GetConnectionString("MuseEngine")
                ?? throw new InvalidOperationException(
                    "No database connection string. Set ConnectionStrings:MuseEngine " +
                    "in appsettings.json or the DATABASE_URL environment variable.");
        }

        throw new InvalidOperationException(
            "No migration connection string. Migrations must run as a separate database login, " +
            "never as the app login and never as a superuser. Set the " +
            $"{MigrationConnectionStringVariable} environment variable or " +
            "ConnectionStrings:MuseEngineMigrations in appsettings.json. " +
            "See README, database logins.");
    }

    /// <summary>
    /// Applies migrations using the migration connection string
    /// resolved by <see cref="ResolveMigrationConnectionString"/>.
    /// </summary>
    public static Task<IReadOnlyList<string>> ApplyAsync(
        IConfiguration configuration,
        string migrationsDirectory,
        bool isDevelopment,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return ApplyAsync(
            ResolveMigrationConnectionString(configuration, isDevelopment),
            migrationsDirectory,
            cancellationToken);
    }

    public static async Task<IReadOnlyList<string>> ApplyAsync(
        string connectionString,
        string migrationsDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(migrationsDirectory))
        {
            throw new DirectoryNotFoundException(
                $"Migrations directory not found: {migrationsDirectory}");
        }

        var files = Directory
            .GetFiles(migrationsDirectory, "*.sql")
            .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
            .ToList();

        var applied = new List<string>();

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        // The bookkeeping table itself must exist before the first
        // migration runs, because 001_initial.sql is what creates it.
        await using var ensureBookkeeping = new NpgsqlCommand(
            """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                version    text        PRIMARY KEY,
                applied_at timestamptz NOT NULL DEFAULT now()
            )
            """,
            connection);
        await ensureBookkeeping.ExecuteNonQueryAsync(cancellationToken);

        foreach (var file in files)
        {
            var version = Path.GetFileName(file);

            await using var check = new NpgsqlCommand(
                "SELECT 1 FROM schema_migrations WHERE version = $1", connection);
            check.Parameters.AddWithValue(version);
            var alreadyApplied = await check.ExecuteScalarAsync(cancellationToken) is not null;
            if (alreadyApplied)
            {
                continue;
            }

            var sql = await File.ReadAllTextAsync(file, cancellationToken);

            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var apply = new NpgsqlCommand(sql, connection, transaction);
            await apply.ExecuteNonQueryAsync(cancellationToken);

            await using var record = new NpgsqlCommand(
                "INSERT INTO schema_migrations (version) VALUES ($1)",
                connection, transaction);
            record.Parameters.AddWithValue(version);
            await record.ExecuteNonQueryAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            applied.Add(version);
        }

        return applied;
    }
}
