using Npgsql;

namespace Platform.Tests;

/// <summary>
/// Runs a multi-statement cleanup script against the test database.
///
/// Npgsql sends a command that has parameters through the extended
/// (prepared) protocol, and Postgres refuses more than one statement
/// in a prepared statement (42601: "cannot insert multiple commands
/// into a prepared statement"). So a cleanup script with a $1 tenant
/// id cannot run as one NpgsqlCommand: it fails, cleanup never runs,
/// and the next test's setup then fails on the leftover rows (for
/// example a duplicate users.email_normalized). Split the script and
/// run each statement as its own command instead.
///
/// Plain multi-statement scripts without parameters do not need this:
/// Npgsql sends those through the simple protocol, which allows them.
/// </summary>
internal static class TestSql
{
    public static async Task ExecuteScriptAsync(
        NpgsqlConnection connection,
        string sql,
        Guid tenantId,
        CancellationToken cancellationToken = default)
    {
        foreach (var statement in sql.Split(
                     ';',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            await using var command = new NpgsqlCommand(statement, connection);
            command.Parameters.AddWithValue(tenantId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
