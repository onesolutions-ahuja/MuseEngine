using Npgsql;

namespace Platform.Infrastructure;

/// <summary>
/// Applies the plain SQL files in <c>db/migrations</c>, in filename order.
/// Each file is recorded in <c>schema_migrations</c>, so a file is never
/// applied twice. Never edit a file that has already been applied — add a
/// new one instead. Migrations run as the database owner role, which is a
/// separate role from the app role (the app role must never own the tables
/// and must never be given BYPASSRLS).
/// </summary>
public static class MigrationRunner
{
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
