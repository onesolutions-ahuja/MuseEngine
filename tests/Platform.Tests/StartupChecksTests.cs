using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Platform.Infrastructure;
using Platform.Infrastructure.Redis;
using Platform.Infrastructure.Security;

namespace Platform.Tests;

/// <summary>
/// The startup guard against real PostgreSQL: a limited app login
/// passes, a superuser login refuses to start, and a missing key-vault
/// master key fails startup. Needs PostgreSQL running (same setup as
/// the other DB tests). The checks run as the limited
/// museengine_test_app role for the passing case, never as a
/// superuser.
/// </summary>
public sealed class StartupChecksTests : IAsyncLifetime
{
    private const string AppRole = "museengine_test_app";
    private const string AppRolePassword = "museengine_test_app";
    private const string KeyVaultKey = "test-key-vault-key-that-is-long-enough-123456";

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

    public async Task InitializeAsync()
    {
        Environment.SetEnvironmentVariable(LocalDevKeyVault.DevMasterKeyVariable, KeyVaultKey);
        await using var admin = await OpenAdminConnectionAsync();
        await using var createRole = new NpgsqlCommand(
            """
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'museengine_test_app') THEN
                    CREATE ROLE museengine_test_app LOGIN PASSWORD 'museengine_test_app';
                END IF;
            END
            $$;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task StartAsync_LimitedAppRole_Passes()
    {
        var guard = Guard(AppConnectionString);
        await guard.StartAsync(CancellationToken.None);
        await guard.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StartAsync_SuperuserRole_RefusesToStart()
    {
        var guard = Guard(AdminConnectionString);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            guard.StartAsync(CancellationToken.None));
        Assert.Contains("superuser", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StartAsync_KeyVaultWithoutKey_FailsFast()
    {
        // The guard must fail startup when the key vault has no master
        // key. A fake vault that throws the same way LocalDevKeyVault
        // does proves the wiring; the real vault's missing-key message
        // is asserted on the constant below, because unsetting the
        // process-wide variable here could race with other test
        // classes starting their hosts in parallel.
        Assert.Equal("MUSEENGINE_KEY_VAULT_KEY", LocalDevKeyVault.DevMasterKeyVariable);

        var guard = new StartupChecksHostedService(
            new TenantConnectionFactory(AppConnectionString),
            new RedisOptions(""),
            new ThrowingKeyVault(),
            new TestLifetime(),
            NullLogger<StartupChecksHostedService>.Instance);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            guard.StartAsync(CancellationToken.None));
        Assert.Contains("MUSEENGINE_KEY_VAULT_KEY", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalDevKeyVault_WithKey_ReturnsPerTenantKey()
    {
        var vault = new LocalDevKeyVault();
        var tenantId = Guid.NewGuid();
        var key = await vault.GetDataKeyAsync(tenantId);
        Assert.Equal(tenantId, key.TenantId);
        Assert.Equal(32, key.KeyMaterial.Length);

        // A different tenant gets a different key.
        var other = await vault.GetDataKeyAsync(Guid.NewGuid());
        Assert.NotEqual(key.KeyMaterial, other.KeyMaterial);
    }

    private static StartupChecksHostedService Guard(string connectionString) => new(
        new TenantConnectionFactory(connectionString),
        new RedisOptions(""),
        new LocalDevKeyVault(),
        new TestLifetime(),
        NullLogger<StartupChecksHostedService>.Instance);

    private sealed class ThrowingKeyVault : IKeyVault
    {
        public Task<TenantDataKey> GetDataKeyAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "LocalDevKeyVault needs the environment variable " +
                "MUSEENGINE_KEY_VAULT_KEY to be set. " +
                "This is a development-only key vault. Do not use it with real data.");
    }

    private sealed class TestLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { Stopped = true; }
        public bool Stopped { get; private set; }
    }

    private static async Task<NpgsqlConnection> OpenAdminConnectionAsync()
    {
        var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        return connection;
    }
}
