using Npgsql;
using Platform.Infrastructure;

namespace Platform.Tests;

/// <summary>
/// The Phase 1 proof, from the plan: "a test proves tenant A can never
/// read tenant B's rows, even with a query that forgets the filter."
///
/// How it works: audit_log has row-level security enabled AND forced, with
/// a policy that only matches the tenant set on the transaction
/// (SET LOCAL app.tenant_id). The tests connect as a limited app role —
/// never as the postgres superuser, which bypasses RLS — and run a plain
/// SELECT with no WHERE tenant_id filter at all.
///
/// The test needs PostgreSQL running. It reads the connection string from
/// MUSEENGINE_TEST_CONNECTION_STRING, or uses the local default
/// (Host=localhost, database museengine_test, user postgres). If the
/// database is not reachable, the test fails with a clear message
/// telling you how to start it — it never silently passes without
/// checking anything.
/// </summary>
public sealed class TenantIsolationTests
{
    private const string AppRole = "museengine_test_app";
    private const string AppRolePassword = "museengine_test_app";

    private static string AdminConnectionString =>
        Environment.GetEnvironmentVariable("MUSEENGINE_TEST_CONNECTION_STRING")
        ?? "Host=localhost;Port=5432;Database=museengine_test;Username=postgres;Password=postgres";

    private static string AppConnectionString
    {
        get
        {
            var builder = new NpgsqlConnectionStringBuilder(AdminConnectionString)
            {
                Username = AppRole,
                Password = AppRolePassword,
            };
            return builder.ConnectionString;
        }
    }

    private static string FindMigrationsDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && directory is not null; i++)
        {
            var candidate = Path.Combine(directory.FullName, "db", "migrations");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            "Could not find db/migrations under the test run directory.");
    }

    private static async Task<NpgsqlConnection> OpenAdminConnectionAsync()
    {
        var connection = new NpgsqlConnection(AdminConnectionString);
        try
        {
            await connection.OpenAsync();
            return connection;
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            await connection.DisposeAsync();
            throw new InvalidOperationException(
                "PostgreSQL is not reachable, so the tenant-isolation test cannot run. " +
                "Start PostgreSQL and set MUSEENGINE_TEST_CONNECTION_STRING to run it. " +
                $"Underlying error: {ex.Message}", ex);
        }
    }

    private static async Task PrepareDatabaseAsync(NpgsqlConnection admin)
    {
        await MigrationRunner.ApplyAsync(
            AdminConnectionString, FindMigrationsDirectory());

        // A limited role, like the real app role: it can read and write
        // audit_log, but it is not a superuser and cannot bypass RLS.
        await using var createRole = new NpgsqlCommand(
            """
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'museengine_test_app') THEN
                    CREATE ROLE museengine_test_app LOGIN PASSWORD 'museengine_test_app';
                END IF;
            END
            $$;
            GRANT USAGE ON SCHEMA public TO museengine_test_app;
            GRANT SELECT, INSERT ON audit_log TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();
    }

    private static async Task<Guid> CreateTenantAsync(NpgsqlConnection admin, string name)
    {
        await using var command = new NpgsqlCommand(
            "INSERT INTO tenants (name) VALUES ($1) RETURNING id", admin);
        command.Parameters.AddWithValue(name);
        return (Guid)(await command.ExecuteScalarAsync())!;
    }

    private static async Task InsertAuditRowAsync(
        NpgsqlConnection admin, Guid tenantId, string action)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO audit_log (tenant_id, action, entity_type, entity_id)
            VALUES ($1, $2, 'test', 'test-row')
            """,
            admin);
        command.Parameters.AddWithValue(tenantId);
        command.Parameters.AddWithValue(action);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<Guid>> ReadAuditTenantsAsAppRoleAsync(Guid tenantId)
    {
        // The production path: TenantConnectionFactory sets the tenant
        // with SET LOCAL inside a transaction. The query below has NO
        // WHERE tenant_id filter at all — RLS is the only thing that
        // can stop tenant B's rows from coming back.
        var factory = new TenantConnectionFactory(AppConnectionString);
        var tenant = new TenantContext(tenantId, Guid.NewGuid(), TenantContext.PlatformAudience);
        await using var tenantConnection =
            await factory.CreateTenantConnectionAsync(tenant);

        await using var command = new NpgsqlCommand(
            "SELECT tenant_id FROM audit_log", tenantConnection.Connection,
            tenantConnection.Transaction);
        await using var reader = await command.ExecuteReaderAsync();

        var seen = new List<Guid>();
        while (await reader.ReadAsync())
        {
            seen.Add(reader.GetGuid(0));
        }

        return seen;
    }

    [Fact]
    public async Task Tenant_A_Cannot_Read_Tenant_B_Rows_Even_Without_A_Filter()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await PrepareDatabaseAsync(admin);

        var tenantA = await CreateTenantAsync(admin, "Isolation Test Tenant A " + Guid.NewGuid());
        var tenantB = await CreateTenantAsync(admin, "Isolation Test Tenant B " + Guid.NewGuid());
        try
        {
            await InsertAuditRowAsync(admin, tenantA, "tenant-a-first");
            await InsertAuditRowAsync(admin, tenantA, "tenant-a-second");
            await InsertAuditRowAsync(admin, tenantB, "tenant-b-first");

            var seenAsTenantA = await ReadAuditTenantsAsAppRoleAsync(tenantA);

            Assert.Equal(2, seenAsTenantA.Count);
            Assert.All(seenAsTenantA, id => Assert.Equal(tenantA, id));
            Assert.DoesNotContain(tenantB, seenAsTenantA);
        }
        finally
        {
            await CleanupAsync(admin, tenantA, tenantB);
        }
    }

    [Fact]
    public async Task Tenant_A_Cannot_Insert_A_Row_For_Tenant_B()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await PrepareDatabaseAsync(admin);

        var tenantA = await CreateTenantAsync(admin, "Isolation Test Tenant A " + Guid.NewGuid());
        var tenantB = await CreateTenantAsync(admin, "Isolation Test Tenant B " + Guid.NewGuid());
        try
        {
            var factory = new TenantConnectionFactory(AppConnectionString);
            var tenant = new TenantContext(tenantA, Guid.NewGuid(), TenantContext.PlatformAudience);
            await using var tenantConnection =
                await factory.CreateTenantConnectionAsync(tenant);

            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO audit_log (tenant_id, action, entity_type, entity_id)
                VALUES ($1, 'sneaky-insert', 'test', 'test-row')
                """,
                tenantConnection.Connection, tenantConnection.Transaction);
            insert.Parameters.AddWithValue(tenantB);

            // The RLS WITH CHECK policy refuses the insert.
            var exception = await Assert.ThrowsAsync<PostgresException>(
                () => insert.ExecuteNonQueryAsync());
            Assert.Equal("42501", exception.SqlState);
        }
        finally
        {
            await CleanupAsync(admin, tenantA, tenantB);
        }
    }

    [Fact]
    public async Task No_Tenant_Set_Sees_No_Rows()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await PrepareDatabaseAsync(admin);

        var tenantA = await CreateTenantAsync(admin, "Isolation Test Tenant A " + Guid.NewGuid());
        try
        {
            await InsertAuditRowAsync(admin, tenantA, "tenant-a-first");

            // Plain connection as the app role, no SET LOCAL at all.
            await using var connection = new NpgsqlConnection(AppConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT tenant_id FROM audit_log", connection);
            await using var reader = await command.ExecuteReaderAsync();

            var seen = new List<Guid>();
            while (await reader.ReadAsync())
            {
                seen.Add(reader.GetGuid(0));
            }

            Assert.Empty(seen);
        }
        finally
        {
            await CleanupAsync(admin, tenantA, Guid.Empty);
        }
    }

    private static async Task CleanupAsync(NpgsqlConnection admin, Guid tenantA, Guid tenantB)
    {
        await using var deleteRows = new NpgsqlCommand(
            "DELETE FROM audit_log WHERE tenant_id = $1 OR tenant_id = $2", admin);
        deleteRows.Parameters.AddWithValue(tenantA);
        deleteRows.Parameters.AddWithValue(tenantB);
        await deleteRows.ExecuteNonQueryAsync();

        await using var deleteTenants = new NpgsqlCommand(
            "DELETE FROM tenants WHERE id = $1 OR id = $2", admin);
        deleteTenants.Parameters.AddWithValue(tenantA);
        deleteTenants.Parameters.AddWithValue(tenantB);
        await deleteTenants.ExecuteNonQueryAsync();
    }
}
