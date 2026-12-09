using Npgsql;
using Platform.Infrastructure;
using Platform.Infrastructure.Redis;
using Platform.Infrastructure.Security;
using Platform.Modules.Identity;
using Platform.Modules.Metadata;
using Platform.Modules.NamedCredentials;
using Platform.Modules.Security;

namespace Platform.Tests;

/// <summary>
/// Module 8 against real PostgreSQL: migration 005, RLS on the new
/// tables, credentials with auto API names, secrets stored encrypted
/// and never returned, the delete lock (including old saved versions),
/// cross-tenant isolation, and the @credential path resolver.
/// Needs PostgreSQL running (same setup as LoginTests). If it is not
/// running, the tests fail with a clear message telling you to start
/// it. The RLS checks run as the limited museengine_test_app role,
/// never as a superuser.
/// </summary>
public sealed class CredentialDbTests : IAsyncLifetime
{
    private const string AppRole = "museengine_test_app";
    private const string AppRolePassword = "museengine_test_app";
    private const string DevMasterKey = "test-dev-master-key-for-credential-db-tests";

    private static string AdminConnectionString =>
        Environment.GetEnvironmentVariable("MUSEENGINE_TEST_CONNECTION_STRING")
        ?? "Host=localhost;Port=5432;Database=museengine_test;Username=postgres;Password=<redacted>";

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

    private Guid tenantId;
    private Guid userId;
    private readonly List<Guid> extraTenantIds = [];

    public async Task InitializeAsync()
    {
        Environment.SetEnvironmentVariable(LocalDevKeyVault.DevMasterKeyVariable, DevMasterKey);
        await using var admin = await OpenAdminConnectionAsync();
        await MigrationRunner.ApplyAsync(AdminConnectionString, FindMigrationsDirectory());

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
            GRANT SELECT ON user_directory TO museengine_test_app;
            GRANT SELECT, INSERT ON audit_log TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON users TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON roles TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON permission_sets TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON permission_set_assignments TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON object_permissions TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON field_permissions TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON system_permissions TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON app_permissions TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON permission_versions TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON objects TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON fields TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON field_sets TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON field_set_members TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON records TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON record_index TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON metadata_dependencies TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON named_credentials TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON credential_secrets TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON credential_oauth_states TO museengine_test_app;
            GRANT USAGE, SELECT ON SEQUENCE metadata_field_seq TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        const string email = "credential-user@example.com";
        await using (var tenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2)", admin))
        {
            tenant.Parameters.AddWithValue(tenantId);
            tenant.Parameters.AddWithValue("Credential Test Tenant");
            await tenant.ExecuteNonQueryAsync();
        }

        await using (var user = new NpgsqlCommand(
            "INSERT INTO users (tenant_id, id, email, password_hash, status) VALUES ($1, $2, $3, $4, 'active')",
            admin))
        {
            user.Parameters.AddWithValue(tenantId);
            user.Parameters.AddWithValue(userId);
            user.Parameters.AddWithValue(email);
            user.Parameters.AddWithValue(PasswordHasher.Hash("correct-password-1"));
            await user.ExecuteNonQueryAsync();
        }

        await using (var directory = new NpgsqlCommand(
            "INSERT INTO user_directory (email, tenant_id, user_id) VALUES ($1, $2, $3)", admin))
        {
            directory.Parameters.AddWithValue(email);
            directory.Parameters.AddWithValue(tenantId);
            directory.Parameters.AddWithValue(userId);
            await directory.ExecuteNonQueryAsync();
        }
    }

    public async Task DisposeAsync()
    {
        await using var admin = await OpenAdminConnectionAsync();
        var tenantIds = new List<Guid> { tenantId };
        tenantIds.AddRange(extraTenantIds);
        foreach (var id in tenantIds)
        {
            // One statement per command: Npgsql refuses several
            // statements in one prepared command (42601).
            foreach (var table in new[]
            {
                "credential_oauth_states", "credential_secrets", "named_credentials",
                "metadata_dependencies", "user_directory", "permission_set_assignments",
                "object_permissions", "field_permissions", "system_permissions",
                "app_permissions", "permission_versions", "permission_sets",
                "users", "roles", "audit_log",
            })
            {
                await using var delete = new NpgsqlCommand(
                    $"DELETE FROM {table} WHERE tenant_id = $1", admin);
                delete.Parameters.AddWithValue(id);
                await delete.ExecuteNonQueryAsync();
            }
            await using var deleteTenant = new NpgsqlCommand(
                "DELETE FROM tenants WHERE id = $1", admin);
            deleteTenant.Parameters.AddWithValue(id);
            await deleteTenant.ExecuteNonQueryAsync();
        }
    }

    private TenantContext Context => new(tenantId, userId, TenantContext.PlatformAudience);

    private static ICredentialEncryption Encryption() =>
        new AesGcmCredentialEncryption(new LocalDevKeyVault());

    private CredentialService Credentials() => new(
        new TenantConnectionFactory(AppConnectionString),
        new DbCredentialStore(),
        Encryption(),
        new CalloutGateway(
            new HttpClient(),
            new TenantConnectionFactory(AppConnectionString),
            new DbCredentialStore(),
            Encryption()),
        new AuditLogWriter());

    [Fact]
    public async Task Migration005_CreatesCredentialTables_WithRlsForced()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await using var check = new NpgsqlCommand(
            """
            SELECT relname, relrowsecurity, relforcerowsecurity
            FROM pg_class WHERE relname IN ('named_credentials', 'credential_secrets', 'credential_oauth_states')
            ORDER BY relname
            """,
            admin);
        await using var reader = await check.ExecuteReaderAsync();
        var found = new List<string>();
        while (await reader.ReadAsync())
        {
            Assert.True(reader.GetBoolean(1), $"{reader.GetString(0)} must have RLS enabled.");
            Assert.True(reader.GetBoolean(2), $"{reader.GetString(0)} must have RLS forced.");
            found.Add(reader.GetString(0));
        }
        Assert.Equal(3, found.Count);
    }

    [Fact]
    public async Task CreateCredential_ApiNameFromLabel_AndValidation()
    {
        var credentials = Credentials();

        var uber = await credentials.CreateCredentialAsync(Context, "Uber", "api_key",
            "https://api.uber.com", tokenUrl: null, authorizationUrl: null, scopes: null, apiKeyHeader: null);
        Assert.Equal("uber", uber.ApiName);
        Assert.Equal("Uber", uber.Label);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            credentials.CreateCredentialAsync(Context, "Uber", "api_key",
                "https://api.uber.com", null, null, null, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            credentials.CreateCredentialAsync(Context, "Deliveroo", "magic",
                "https://api.deliveroo.com", null, null, null, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            credentials.CreateCredentialAsync(Context, "Plain", "api_key",
                "http://api.example.com", null, null, null, null));
    }

    [Fact]
    public async Task SetSecret_StoredEncrypted_NeverReturnedInPlaintext()
    {
        var credentials = Credentials();
        var uber = await credentials.CreateCredentialAsync(Context, "Uber", "api_key",
            "https://api.uber.com", null, null, null, "X-Api-Key");
        await credentials.SetSecretAsync(Context, "uber", "api_key", "sk-live-12345");

        // The list only ever names secrets — no values anywhere.
        var names = await credentials.ListSecretNamesAsync(Context, "uber");
        var named = Assert.Single(names);
        Assert.Equal("api_key", named.Name);

        // The stored value is ciphertext, not the secret.
        await using var admin = await OpenAdminConnectionAsync();
        await using var read = new NpgsqlCommand(
            "SELECT ciphertext FROM credential_secrets WHERE credential_id = $1 AND name = 'api_key'", admin);
        read.Parameters.AddWithValue(uber.Id);
        var stored = (byte[]?)await read.ExecuteScalarAsync();
        Assert.NotNull(stored);
        Assert.DoesNotContain("sk-live-12345", Convert.ToBase64String(stored));

        // Only server-side code can read the value back.
        Assert.Equal("sk-live-12345",
            await credentials.GetSecretValueAsync(Context, "uber", "api_key"));

        // Setting it again replaces it.
        await credentials.SetSecretAsync(Context, "uber", "api_key", "sk-live-67890");
        Assert.Equal("sk-live-67890",
            await credentials.GetSecretValueAsync(Context, "uber", "api_key"));
        Assert.Single(await credentials.ListSecretNamesAsync(Context, "uber"));
    }

    [Fact]
    public async Task CrossTenant_Isolation()
    {
        var credentials = Credentials();
        await credentials.CreateCredentialAsync(Context, "Uber", "api_key",
            "https://api.uber.com", null, null, null, null);

        // The same API name in another tenant is a different
        // credential: names are unique per tenant, not globally — and
        // the other tenant cannot see this tenant's credential.
        var otherTenantId = Guid.NewGuid();
        extraTenantIds.Add(otherTenantId);
        await using var admin = await OpenAdminConnectionAsync();
        await using (var tenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2)", admin))
        {
            tenant.Parameters.AddWithValue(otherTenantId);
            tenant.Parameters.AddWithValue("Other Tenant");
            await tenant.ExecuteNonQueryAsync();
        }
        var otherContext = new TenantContext(otherTenantId, Guid.NewGuid(), TenantContext.PlatformAudience);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            credentials.GetCredentialAsync(otherContext, "uber"));
        var other = await credentials.CreateCredentialAsync(otherContext, "Uber", "api_key",
            "https://api.uber.com", null, null, null, null);
        Assert.Equal("uber", other.ApiName);
    }

    [Fact]
    public async Task DeleteCredential_BlockedWhenUsed_UnusedDeletes()
    {
        var credentials = Credentials();
        await credentials.CreateCredentialAsync(Context, "Uber", "api_key",
            "https://api.uber.com", null, null, null, null);
        await credentials.CreateCredentialAsync(Context, "Gmail", "oauth2_authorization_code",
            "https://gmail.googleapis.com", "https://oauth2.googleapis.com/token",
            "https://accounts.google.com/o/oauth2/auth", "https://www.googleapis.com/auth/gmail.readonly", null);

        var appId = Guid.NewGuid();
        await credentials.RecordUsageAsync(Context, "app_version", appId, 0, "Orders App", "uber");

        var blocked = await Assert.ThrowsAsync<CredentialInUseException>(() =>
            credentials.DeleteCredentialAsync(Context, "uber"));
        Assert.Contains("Orders App", blocked.Message);
        Assert.Contains("version 0", blocked.Message);
        Assert.Single(blocked.UsedBy);

        // The credential is still there after a refused delete.
        Assert.Equal("uber", (await credentials.GetCredentialAsync(Context, "uber")).ApiName);

        // An unused credential deletes cleanly, with its secrets.
        await credentials.SetSecretAsync(Context, "gmail", "client_secret", "gmail-secret");
        await credentials.DeleteCredentialAsync(Context, "gmail");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            credentials.GetCredentialAsync(Context, "gmail"));
    }

    [Fact]
    public async Task ResolveCredentialPath()
    {
        var credentials = Credentials();
        await credentials.CreateCredentialAsync(Context, "Uber", "api_key",
            "https://api.uber.com", null, null, null, null);

        var resolved = await credentials.ResolveCredentialPathAsync(Context, "@credential.uber");
        Assert.Equal("uber", resolved.ApiName);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            credentials.ResolveCredentialPathAsync(Context, "@credential"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            credentials.ResolveCredentialPathAsync(Context, "@credential.uber.client_id"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            credentials.ResolveCredentialPathAsync(Context, "@sale.item"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            credentials.ResolveCredentialPathAsync(Context, "@credential.missing"));
    }

    [Fact]
    public async Task BeginOAuth_ReturnsUrlWithState_UnknownState_CompletesFalse()
    {
        var credentials = Credentials();
        await credentials.CreateCredentialAsync(Context, "Uber", "oauth2_authorization_code",
            "https://api.uber.com", "https://login.uber.com/oauth/v2/token",
            "https://login.uber.com/oauth/v2/authorize", "profile", null);
        await credentials.SetSecretAsync(Context, "uber", "client_id", "uber-client-id");
        await credentials.SetSecretAsync(Context, "uber", "client_secret", "uber-client-secret");

        var (authorizationUrl, state) = await credentials.BeginOAuthAsync(
            Context, "uber", "https://app.example.com/oauth/callback");
        Assert.StartsWith("https://login.uber.com/oauth/v2/authorize?", authorizationUrl);
        Assert.Contains("response_type=code", authorizationUrl);
        Assert.Contains("code_challenge=", authorizationUrl);
        Assert.Contains("code_challenge_method=S256", authorizationUrl);
        Assert.Contains("client_id=uber-client-id", authorizationUrl);
        Assert.NotEmpty(state);

        // A state that was never issued cannot complete.
        Assert.False(await credentials.CompleteOAuthAsync(
            Context, "never-issued-state", "some-code", "https://app.example.com/oauth/callback"));
    }

    private async Task<NpgsqlConnection> OpenAdminConnectionAsync()
    {
        var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        return connection;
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
}
