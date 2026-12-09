using System.Security.Cryptography;
using Npgsql;
using Platform.Infrastructure;
using Platform.Infrastructure.Redis;
using Platform.Modules.Identity;
using Platform.Modules.Security;
using Platform.Modules.Superadmin;

namespace Platform.Tests;

/// <summary>
/// Superadmin against real PostgreSQL: the one-time platform
/// bootstrap, tenant creation with auto-created tenant superadmin
/// and platform email, short-name numbering, the two hats (a tenant
/// superadmin can never list tenants), password reset by the platform
/// superadmin, temporary passwords that must be changed, and soft
/// delete. Runs as the limited museengine_test_app role, never as a
/// superuser, so RLS is active.
/// </summary>
public sealed class SuperadminDbTests : IAsyncLifetime
{
    private const string AppRole = "museengine_test_app";
    private const string AppRolePassword = "museengine_test_app";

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

    private readonly List<Guid> createdTenantIds = [];
    private Guid platformTenantId;
    private Guid supportUserId;
    private string bootstrapTemporaryPassword = "";

    public async Task InitializeAsync()
    {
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
            GRANT SELECT, INSERT, UPDATE, DELETE ON tenants TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON users TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON roles TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON permission_sets TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON permission_set_assignments TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON object_permissions TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON field_permissions TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON system_permissions TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON app_permissions TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON permission_versions TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        // The app role also needs INSERT on user_directory: creating a
        // tenant superadmin registers its email there.
        await using var directoryGrant = new NpgsqlCommand(
            "GRANT SELECT, INSERT ON user_directory TO museengine_test_app", admin);
        await directoryGrant.ExecuteNonQueryAsync();

        var bootstrap = await SuperadminService().BootstrapPlatformAsync();
        platformTenantId = bootstrap.TenantId;
        supportUserId = bootstrap.UserId;
        bootstrapTemporaryPassword = bootstrap.TemporaryPassword;
        createdTenantIds.Add(platformTenantId);
    }

    public async Task DisposeAsync()
    {
        // One statement per command: Npgsql 9 refuses several
        // statements in one parameterized command (42601).
        await using var admin = await OpenAdminConnectionAsync();
        foreach (var tenantId in createdTenantIds)
        {
            await DeleteOneAsync(admin, "DELETE FROM user_directory WHERE tenant_id = $1", tenantId);
            await DeleteOneAsync(admin, "DELETE FROM permission_set_assignments WHERE tenant_id = $1", tenantId);
            await DeleteOneAsync(admin, "DELETE FROM object_permissions WHERE tenant_id = $1", tenantId);
            await DeleteOneAsync(admin, "DELETE FROM field_permissions WHERE tenant_id = $1", tenantId);
            await DeleteOneAsync(admin, "DELETE FROM system_permissions WHERE tenant_id = $1", tenantId);
            await DeleteOneAsync(admin, "DELETE FROM app_permissions WHERE tenant_id = $1", tenantId);
            await DeleteOneAsync(admin, "DELETE FROM permission_versions WHERE tenant_id = $1", tenantId);
            await DeleteOneAsync(admin, "DELETE FROM permission_sets WHERE tenant_id = $1", tenantId);
            await DeleteOneAsync(admin, "DELETE FROM users WHERE tenant_id = $1", tenantId);
            await DeleteOneAsync(admin, "DELETE FROM roles WHERE tenant_id = $1", tenantId);
            await DeleteOneAsync(admin, "DELETE FROM audit_log WHERE tenant_id = $1", tenantId);
            await DeleteOneAsync(admin, "DELETE FROM tenants WHERE id = $1", tenantId);
        }
    }

    private static async Task DeleteOneAsync(NpgsqlConnection admin, string sql, Guid tenantId)
    {
        await using var command = new NpgsqlCommand(sql, admin);
        command.Parameters.AddWithValue(tenantId);
        await command.ExecuteNonQueryAsync();
    }

    private TenantContext PlatformContext => new(platformTenantId, supportUserId, TenantContext.PlatformAudience);

    private static IPermissionService PermissionService() => new PermissionService(
        new TenantConnectionFactory(AppConnectionString),
        new DbPermissionStore(),
        new EffectivePermissionCache(new RedisCache(new RedisOptions(""))),
        new AuditLogWriter());

    private static ISuperadminService SuperadminService() => new SuperadminService(
        new TenantConnectionFactory(AppConnectionString),
        PermissionService(),
        new AuditLogWriter());

    private static ILoginService LoginService() => new LoginService(
        new TenantConnectionFactory(AppConnectionString),
        new PlatformTokenService(RandomNumberGenerator.GetBytes(32)),
        new InMemoryTokenRevocationStore(),
        new AuditLogWriter());

    [Fact]
    public async Task Migration009_AddsSuperadminColumns()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await using var check = new NpgsqlCommand(
            """
            SELECT table_name, column_name FROM information_schema.columns
            WHERE (table_name = 'tenants' AND column_name IN ('slug', 'platform_email', 'is_platform'))
               OR (table_name = 'users' AND column_name IN ('must_change_password', 'is_tenant_superadmin'))
            """,
            admin);
        var found = new List<string>();
        await using var reader = await check.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            found.Add(reader.GetString(0) + "." + reader.GetString(1));
        }
        Assert.Equal(5, found.Count);
    }

    [Fact]
    public async Task Bootstrap_CreatesSupportUser_WithManageTenants_AndSecondBootstrapRefused()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await using (var user = new NpgsqlCommand(
            "SELECT email, is_tenant_superadmin, status FROM users WHERE id = $1", admin))
        {
            user.Parameters.AddWithValue(supportUserId);
            await using var reader = await user.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("support@unesolutions.co.uk", reader.GetString(0));
            // The support user is a platform superadmin, not a tenant
            // superadmin. (The temporary-password flag is not asserted
            // here: another test in this class changes the password,
            // and tests may run in any order.)
            Assert.False(reader.GetBoolean(1));
            Assert.Equal("active", reader.GetString(2));
        }

        var effective = await PermissionService().GetEffectivePermissionsAsync(PlatformContext);
        Assert.True(effective.HasSystemPermission("manage_tenants"));
        Assert.True(effective.HasSystemPermission("manage_users"));
        Assert.True(effective.IsSuperadmin);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SuperadminService().BootstrapPlatformAsync());
    }

    [Fact]
    public async Task CreateTenant_MetaTechnologies_AutoCreatesSuperadminAndPlatformEmail()
    {
        var created = await SuperadminService().CreateTenantAsync(
            PlatformContext, "Meta Technologies", null, null);
        createdTenantIds.Add(created.Id);

        Assert.Equal("meta", created.Slug);
        Assert.Equal("meta@unesolutions.co.uk", created.PlatformEmail);
        Assert.Equal("superadmin@meta", created.SuperadminEmail);
        // A fresh random temporary password, different for every
        // user: 16 letters and digits, never the old shared default.
        Assert.Equal(16, created.TemporaryPassword.Length);
        Assert.All(created.TemporaryPassword, c => Assert.True(char.IsLetterOrDigit(c)));
        Assert.NotEqual("temp1234", created.TemporaryPassword);
        Assert.True(created.MustChangePassword);

        await using var admin = await OpenAdminConnectionAsync();
        await using var user = new NpgsqlCommand(
            "SELECT email, must_change_password, is_tenant_superadmin, status FROM users WHERE tenant_id = $1 AND is_tenant_superadmin",
            admin);
        user.Parameters.AddWithValue(created.Id);
        await using var reader = await user.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("superadmin@meta", reader.GetString(0));
        Assert.True(reader.GetBoolean(1));
        Assert.True(reader.GetBoolean(2));
        Assert.Equal("active", reader.GetString(3));
    }

    [Fact]
    public async Task CreateTenant_DuplicateFirstWord_GetsNumber()
    {
        var first = await SuperadminService().CreateTenantAsync(
            PlatformContext, "Quantum Foods", null, null);
        createdTenantIds.Add(first.Id);
        var second = await SuperadminService().CreateTenantAsync(
            PlatformContext, "Quantum Retail", null, null);
        createdTenantIds.Add(second.Id);

        Assert.Equal("quantum", first.Slug);
        Assert.Equal("quantum2", second.Slug);
        Assert.Equal("superadmin@quantum2", second.SuperadminEmail);
        Assert.Equal("quantum2@unesolutions.co.uk", second.PlatformEmail);
        // Two tenants get two different temporary passwords.
        Assert.NotEqual(first.TemporaryPassword, second.TemporaryPassword);
    }

    [Fact]
    public async Task CreateTenant_WithAdminEmail_UsesItAsSuperadmin()
    {
        var created = await SuperadminService().CreateTenantAsync(
            PlatformContext, "Acme Ltd", null, "acme@unesolutions.co.uk");
        createdTenantIds.Add(created.Id);

        Assert.Equal("acme", created.Slug);
        Assert.Equal("acme@unesolutions.co.uk", created.SuperadminEmail);
        Assert.Equal("acme@unesolutions.co.uk", created.PlatformEmail);
    }

    [Fact]
    public async Task CreateTenant_DuplicateAdminEmail_IsRefused()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SuperadminService().CreateTenantAsync(
                PlatformContext, "Copycat Ltd", null, "support@unesolutions.co.uk"));
    }

    [Fact]
    public async Task TenantSuperadmin_CannotListTenants_TwoHatsStaySeparate()
    {
        var created = await SuperadminService().CreateTenantAsync(
            PlatformContext, "Northwind Traders", null, null);
        createdTenantIds.Add(created.Id);

        var superadminUserId = await FindTenantSuperadminIdAsync(created.Id);
        var tenantContext = new TenantContext(created.Id, superadminUserId, TenantContext.PlatformAudience);

        // The tenant superadmin has full access inside its own tenant
        // — including manage_users — but never manage_tenants.
        var effective = await PermissionService().GetEffectivePermissionsAsync(tenantContext);
        Assert.True(effective.HasSystemPermission("manage_users"));
        Assert.False(effective.HasSystemPermission("manage_tenants"));

        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            SuperadminService().ListTenantsAsync(tenantContext));
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            SuperadminService().CreateTenantAsync(tenantContext, "Another Ltd", null, null));
    }

    [Fact]
    public async Task GetTenant_ReturnsSuperadminEmail()
    {
        var created = await SuperadminService().CreateTenantAsync(
            PlatformContext, "Harbor Lights", null, null);
        createdTenantIds.Add(created.Id);

        var detail = await SuperadminService().GetTenantAsync(PlatformContext, created.Id);
        Assert.Equal("superadmin@harbor", detail.SuperadminEmail);
        Assert.Equal("harbor@unesolutions.co.uk", detail.PlatformEmail);
        Assert.False(detail.IsPlatform);
    }

    [Fact]
    public async Task TemporaryPassword_MustBeChangedBeforeLogin()
    {
        var login = LoginService();

        // The old shared default password no longer works anywhere.
        Assert.Null(await login.AuthenticateAsync(
            "support@unesolutions.co.uk", "temp1234"));

        var refused = await login.AuthenticateAsync(
            "support@unesolutions.co.uk", bootstrapTemporaryPassword);
        Assert.NotNull(refused);
        Assert.True(refused!.MustChangePassword);
        Assert.Equal("", refused.Token);

        Assert.False(await login.ChangePasswordAsync(
            "support@unesolutions.co.uk", "wrong-current-1", "new-password-1"));
        Assert.True(await login.ChangePasswordAsync(
            "support@unesolutions.co.uk", bootstrapTemporaryPassword, "new-password-1"));

        var signedIn = await login.AuthenticateAsync("support@unesolutions.co.uk", "new-password-1");
        Assert.NotNull(signedIn);
        Assert.False(signedIn!.MustChangePassword);
        Assert.NotEqual("", signedIn.Token);
    }

    [Fact]
    public async Task ResetPassword_ByPlatformAdmin_RestoresTemporaryPassword()
    {
        var created = await SuperadminService().CreateTenantAsync(
            PlatformContext, "Blue River Ltd", null, null);
        createdTenantIds.Add(created.Id);

        var login = LoginService();
        Assert.True(await login.ChangePasswordAsync(
            "superadmin@blue", created.TemporaryPassword, "tenant-password-1"));

        var reset = await SuperadminService().ResetTenantSuperadminPasswordAsync(
            PlatformContext, created.Id, null);
        Assert.Equal("superadmin@blue", reset.Email);
        // A fresh random temporary password, not the one the user was
        // created with and never the old shared default.
        Assert.NotNull(reset.TemporaryPassword);
        Assert.Equal(16, reset.TemporaryPassword!.Length);
        Assert.All(reset.TemporaryPassword, c => Assert.True(char.IsLetterOrDigit(c)));
        Assert.NotEqual("temp1234", reset.TemporaryPassword);
        Assert.NotEqual(created.TemporaryPassword, reset.TemporaryPassword);
        Assert.True(reset.MustChangePassword);

        var refused = await login.AuthenticateAsync("superadmin@blue", "tenant-password-1");
        Assert.Null(refused);
        var mustChange = await login.AuthenticateAsync("superadmin@blue", reset.TemporaryPassword);
        Assert.NotNull(mustChange);
        Assert.True(mustChange!.MustChangePassword);
    }

    [Fact]
    public async Task DeleteTenant_DisablesUsers_AndPlatformTenantCannotBeDeleted()
    {
        var created = await SuperadminService().CreateTenantAsync(
            PlatformContext, "Delete Me Ltd", null, null);
        createdTenantIds.Add(created.Id);

        await SuperadminService().DeleteTenantAsync(PlatformContext, created.Id);
        var detail = await SuperadminService().GetTenantAsync(PlatformContext, created.Id);
        Assert.Equal("deleted", detail.Status);

        var login = LoginService();
        // Disabled users cannot sign in, even with the right password.
        var signedIn = await login.AuthenticateAsync("superadmin@delete", created.TemporaryPassword);
        Assert.Null(signedIn);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SuperadminService().DeleteTenantAsync(PlatformContext, platformTenantId));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SuperadminService().DeleteTenantAsync(PlatformContext, created.Id));
    }

    private async Task<Guid> FindTenantSuperadminIdAsync(Guid tenantId)
    {
        await using var admin = await OpenAdminConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT id FROM users WHERE tenant_id = $1 AND is_tenant_superadmin", admin);
        command.Parameters.AddWithValue(tenantId);
        var value = await command.ExecuteScalarAsync();
        return value is Guid id ? id : throw new InvalidOperationException("Tenant superadmin not found.");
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
