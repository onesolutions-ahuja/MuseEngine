using System.Text.Json;
using Npgsql;
using Platform.Infrastructure;
using Platform.Infrastructure.Redis;
using Platform.Modules.CompanySetting;
using Platform.Modules.Identity;
using Platform.Modules.Metadata;
using Platform.Modules.Security;

namespace Platform.Tests;

/// <summary>
/// Module 6 against real PostgreSQL: migration 005, the tenant system
/// object and its single record, custom fields read as @tenant.*,
/// the non-deletable rule, the tenant_id lock, and cross-tenant
/// isolation. Needs PostgreSQL running (same setup as the other DB
/// tests). If it is not running, the tests fail with a clear message
/// telling you to start it. The RLS checks run as the limited
/// museengine_test_app role, never as a superuser.
/// </summary>
public sealed class CompanySettingDbTests : IAsyncLifetime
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

    private Guid tenantId;
    private Guid userId;
    private Guid tenantBId;
    private Guid userBId;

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
            GRANT USAGE, SELECT ON SEQUENCE metadata_field_seq TO museengine_test_app;
            GRANT SELECT, UPDATE ON tenants TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        // Tenant A's user is the tenant superadmin, so the first-admin
        // bootstrap applies to them.
        await CreateTenantAndUserAsync(admin, tenantId, userId, "Acme Ltd", "company-a@example.com", isTenantSuperadmin: true);
        tenantBId = Guid.NewGuid();
        userBId = Guid.NewGuid();
        await CreateTenantAndUserAsync(admin, tenantBId, userBId, "Beta Ltd", "company-b@example.com");
    }

    public async Task DisposeAsync()
    {
        await using var admin = await OpenAdminConnectionAsync();
        foreach (var tenant in new[] { tenantId, tenantBId })
        {
            await using var delete = new NpgsqlCommand(
                """
                DELETE FROM record_index WHERE tenant_id = $1;
                DELETE FROM records WHERE tenant_id = $1;
                DELETE FROM metadata_dependencies WHERE tenant_id = $1;
                DELETE FROM field_set_members WHERE tenant_id = $1;
                DELETE FROM field_sets WHERE tenant_id = $1;
                DELETE FROM fields WHERE tenant_id = $1;
                DELETE FROM objects WHERE tenant_id = $1;
                DELETE FROM user_directory WHERE tenant_id = $1;
                DELETE FROM permission_set_assignments WHERE tenant_id = $1;
                DELETE FROM object_permissions WHERE tenant_id = $1;
                DELETE FROM field_permissions WHERE tenant_id = $1;
                DELETE FROM system_permissions WHERE tenant_id = $1;
                DELETE FROM app_permissions WHERE tenant_id = $1;
                DELETE FROM permission_versions WHERE tenant_id = $1;
                DELETE FROM permission_sets WHERE tenant_id = $1;
                DELETE FROM users WHERE tenant_id = $1;
                DELETE FROM roles WHERE tenant_id = $1;
                DELETE FROM audit_log WHERE tenant_id = $1;
                DELETE FROM tenants WHERE id = $1;
                """,
                admin);
            delete.Parameters.AddWithValue(tenant);
            await delete.ExecuteNonQueryAsync();
        }
    }

    private static async Task CreateTenantAndUserAsync(NpgsqlConnection admin, Guid tenant, Guid user, string tenantName, string email, bool isTenantSuperadmin = false)
    {
        await using (var insertTenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2) ON CONFLICT (id) DO NOTHING", admin))
        {
            insertTenant.Parameters.AddWithValue(tenant);
            insertTenant.Parameters.AddWithValue(tenantName);
            await insertTenant.ExecuteNonQueryAsync();
        }

        await using (var insertUser = new NpgsqlCommand(
            "INSERT INTO users (tenant_id, id, email, password_hash, status, is_tenant_superadmin) VALUES ($1, $2, $3, $4, 'active', $5)",
            admin))
        {
            insertUser.Parameters.AddWithValue(tenant);
            insertUser.Parameters.AddWithValue(user);
            insertUser.Parameters.AddWithValue(email);
            insertUser.Parameters.AddWithValue(PasswordHasher.Hash("correct-password-1"));
            insertUser.Parameters.AddWithValue(isTenantSuperadmin);
            await insertUser.ExecuteNonQueryAsync();
        }

        await using (var directory = new NpgsqlCommand(
            "INSERT INTO user_directory (email, tenant_id, user_id) VALUES ($1, $2, $3)", admin))
        {
            directory.Parameters.AddWithValue(email);
            directory.Parameters.AddWithValue(tenant);
            directory.Parameters.AddWithValue(user);
            await directory.ExecuteNonQueryAsync();
        }
    }

    private TenantContext Context => new(tenantId, userId, TenantContext.PlatformAudience);

    private TenantContext ContextB => new(tenantBId, userBId, TenantContext.PlatformAudience);

    private CompanySettingService CompanySetting() => new(
        new TenantConnectionFactory(AppConnectionString),
        new DbMetadataStore(),
        new PermissionService(
            new TenantConnectionFactory(AppConnectionString),
            new DbPermissionStore(),
            new EffectivePermissionCache(new RedisCache(new RedisOptions(""))),
            new AuditLogWriter()),
        new AuditLogWriter());

    private MetadataService Metadata() => new(
        new TenantConnectionFactory(AppConnectionString),
        new DbMetadataStore(),
        new PermissionService(
            new TenantConnectionFactory(AppConnectionString),
            new DbPermissionStore(),
            new EffectivePermissionCache(new RedisCache(new RedisOptions(""))),
            new AuditLogWriter()),
        new AuditLogWriter());

    private PermissionService Permissions() => new(
        new TenantConnectionFactory(AppConnectionString),
        new DbPermissionStore(),
        new EffectivePermissionCache(new RedisCache(new RedisOptions(""))),
        new AuditLogWriter());

    private static Dictionary<string, JsonElement> Values(params (string ApiName, object? Value)[] pairs)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (apiName, value) in pairs)
        {
            result[apiName] = JsonSerializer.SerializeToElement(value);
        }
        return result;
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
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "db", "migrations");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Could not find db/migrations.");
    }

    [Fact]
    public async Task Migration005_RelaxesReservedNameCheck_ForSystemObjectsOnly()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await using var check = new NpgsqlCommand(
            "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid = 'objects'::regclass AND contype = 'c' AND conname = 'objects_reserved_api_name_check'",
            admin);
        var definition = await check.ExecuteScalarAsync() as string;
        Assert.NotNull(definition);
        Assert.Contains("is_system", definition);
    }

    [Fact]
    public async Task GetTenant_CreatesTenantObjectAndSingleRecord()
    {
        var setting = await CompanySetting().GetTenantAsync(Context);

        Assert.Equal(tenantId, setting.TenantId);
        Assert.Equal("Acme Ltd", setting.Name);
        Assert.Null(setting.TaxNumber);
        Assert.Equal(tenantId.ToString(), setting.Values["tenant_id"]!.ToString());
        Assert.Equal("Acme Ltd", setting.Values["name"]!.ToString());
        Assert.Contains(setting.Fields, f => f.ApiName == "name");
        Assert.Contains(setting.Fields, f => f.ApiName == "tenant_id");
        Assert.Contains(setting.Fields, f => f.ApiName == "tax_number");

        var definition = await CompanySetting().GetTenantObjectAsync(Context);
        Assert.Equal("tenant", definition.ApiName);
        Assert.True(definition.IsSystem);
        Assert.False(definition.IsDeletable);

        // One record, and only one, for this tenant's tenant object.
        await using var admin = await OpenAdminConnectionAsync();
        await using var count = new NpgsqlCommand(
            "SELECT COUNT(*) FROM records r JOIN objects o ON o.id = r.object_id WHERE r.tenant_id = $1 AND o.api_name = 'tenant' AND NOT r.is_deleted",
            admin);
        count.Parameters.AddWithValue(tenantId);
        Assert.Equal(1L, await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task GetTenant_IsIdempotent_SecondCallReturnsSameRecord()
    {
        var first = await CompanySetting().GetTenantAsync(Context);
        var second = await CompanySetting().GetTenantAsync(Context);
        Assert.Equal(first.RecordId, second.RecordId);
    }

    [Fact]
    public async Task AddCustomField_ThenReadItAsTenantField()
    {
        var metadata = Metadata();
        await metadata.CreateFieldAsync(Context, "tenant", "Company Logo", "url",
            required: false, isUnique: false, indexed: false,
            lookupObjectApiName: null, picklistValues: [], isSecret: false);

        var updated = await CompanySetting().UpdateTenantAsync(Context,
            Values(("company_logo", "https://example.com/logo.png"), ("tax_number", "GB123456789")));
        Assert.Equal("https://example.com/logo.png", updated.Values["company_logo"]!.ToString());
        Assert.Equal("GB123456789", updated.TaxNumber);

        var again = await CompanySetting().GetTenantAsync(Context);
        Assert.Equal("https://example.com/logo.png", again.Values["company_logo"]!.ToString());
        Assert.Contains(again.Fields, f => f.ApiName == "company_logo");
    }

    [Fact]
    public async Task UpdateTenant_ChangesNameInTenantsTableToo()
    {
        var updated = await CompanySetting().UpdateTenantAsync(Context, Values(("name", "Acme Renamed Ltd")));
        Assert.Equal("Acme Renamed Ltd", updated.Name);

        await using var admin = await OpenAdminConnectionAsync();
        await using var check = new NpgsqlCommand("SELECT name FROM tenants WHERE id = $1", admin);
        check.Parameters.AddWithValue(tenantId);
        Assert.Equal("Acme Renamed Ltd", await check.ExecuteScalarAsync());
    }

    [Fact]
    public async Task UpdateTenant_RefusesTenantIdChange()
    {
        var otherTenant = Guid.NewGuid();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CompanySetting().UpdateTenantAsync(Context, Values(("tenant_id", otherTenant.ToString()))));
        Assert.Contains("cannot be changed", exception.Message);
    }

    [Fact]
    public async Task UpdateTenant_RefusesUnknownField()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CompanySetting().UpdateTenantAsync(Context, Values(("no_such_field", "x"))));
        Assert.Contains("was not found", exception.Message);
    }

    [Fact]
    public async Task DeleteTenantObject_AlwaysRefused()
    {
        await CompanySetting().GetTenantAsync(Context);
        var exception = await Assert.ThrowsAsync<ObjectInUseException>(async () =>
            await CompanySetting().DeleteTenantObjectAsync(Context));
        Assert.Contains("cannot be deleted", exception.Message);

        // The Object Manager refuses it too: the tenant object is a system object.
        var metadataException = await Assert.ThrowsAsync<ObjectInUseException>(async () =>
            await Metadata().DeleteObjectAsync(Context, "tenant"));
        Assert.Contains("system object", metadataException.Message);
    }

    [Fact]
    public async Task CrossTenantRead_Blocked_TenantBSeesOnlyItsOwnRecord()
    {
        var a = await CompanySetting().GetTenantAsync(Context);
        var b = await CompanySetting().GetTenantAsync(ContextB);
        Assert.NotEqual(a.RecordId, b.RecordId);
        Assert.Equal("Beta Ltd", b.Name);
        Assert.Equal(tenantBId.ToString(), b.Values["tenant_id"]!.ToString());

        // Direct check under tenant B's RLS scope: only B's tenant record is visible.
        await using var app = new NpgsqlConnection(AppConnectionString);
        await app.OpenAsync();
        await using var setTenant = new NpgsqlCommand("SELECT set_config('app.tenant_id', $1, false)", app);
        setTenant.Parameters.AddWithValue(tenantBId.ToString());
        await setTenant.ExecuteScalarAsync();
        await using var count = new NpgsqlCommand(
            "SELECT COUNT(*) FROM records r JOIN objects o ON o.id = r.object_id WHERE o.api_name = 'tenant' AND NOT r.is_deleted",
            app);
        Assert.Equal(1L, await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task EditPermission_BootstrapThenDeniedOnceSomeoneHoldsIt()
    {
        // Bootstrap: nobody holds manage_company_setting yet, so the
        // tenant superadmin may edit.
        var updated = await CompanySetting().UpdateTenantAsync(Context, Values(("tax_number", "GB111")));
        Assert.Equal("GB111", updated.TaxNumber);

        // Give manage_company_setting to the first user, on a base profile.
        var permissions = Permissions();
        var setId = await permissions.CreatePermissionSetAsync(Context, "Company Admins", "", isBaseProfile: true);
        await permissions.SetSystemPermissionAsync(Context, setId, "manage_company_setting", granted: true);
        await permissions.AssignPermissionSetAsync(Context, userId, setId);

        // A second user in the same tenant, with no permission sets, is now denied.
        var secondUserId = Guid.NewGuid();
        await using var admin = await OpenAdminConnectionAsync();
        await CreateTenantAndUserAsync(admin, tenantId, secondUserId, "Acme Ltd", "company-a-second@example.com");
        var secondContext = new TenantContext(tenantId, secondUserId, TenantContext.PlatformAudience);
        var exception = await Assert.ThrowsAsync<PermissionDeniedException>(async () =>
            await CompanySetting().UpdateTenantAsync(secondContext, Values(("tax_number", "GB222"))));
        Assert.Contains("do not have permission", exception.Message);

        // But the second user can still read their own company's settings.
        var read = await CompanySetting().GetTenantAsync(secondContext);
        Assert.Equal("Acme Ltd", read.Name);
    }

    [Fact]
    public async Task SecretField_ValueIsSetButNeverReturned()
    {
        var metadata = Metadata();
        await metadata.CreateFieldAsync(Context, "tenant", "Internal Note", "secret",
            required: false, isUnique: false, indexed: false,
            lookupObjectApiName: null, picklistValues: [], isSecret: true);

        await CompanySetting().UpdateTenantAsync(Context, Values(("internal_note", "do-not-show")));
        var setting = await CompanySetting().GetTenantAsync(Context);
        Assert.DoesNotContain(setting.Values, kv => kv.Key == "internal_note");
        Assert.Contains(setting.Fields, f => f.ApiName == "internal_note" && f.IsSecret);
    }
}
