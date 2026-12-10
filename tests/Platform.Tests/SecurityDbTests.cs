using Npgsql;
using Platform.Infrastructure;
using Platform.Infrastructure.Redis;
using Platform.Modules.Identity;
using Platform.Modules.Security;

namespace Platform.Tests;

/// <summary>
/// Module 4 against real PostgreSQL: migration 003, RLS on the new
/// tables, the permission service end to end (role tree, base profile
/// plus extra set, object/field denies, cache invalidation on edit,
/// landing app), and cross-tenant isolation of roles.
///
/// Needs PostgreSQL running (same setup as LoginTests). If it is not
/// running, the tests fail with a clear message telling you to start
/// it. The RLS checks run as the limited museengine_test_app role,
/// never as a superuser.
/// </summary>
public sealed class SecurityDbTests : IAsyncLifetime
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
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        const string email = "security-user@example.com";
        await using (var tenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2)", admin))
        {
            tenant.Parameters.AddWithValue(tenantId);
            tenant.Parameters.AddWithValue("Security Test Tenant");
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
        await TestSql.ExecuteScriptAsync(admin,
            """
            DELETE FROM user_directory WHERE tenant_id = $1;
            DELETE FROM permission_set_assignments WHERE tenant_id = $1;
            DELETE FROM object_permissions WHERE tenant_id = $1;
            DELETE FROM field_permissions WHERE tenant_id = $1;
            DELETE FROM system_permissions WHERE tenant_id = $1;
            DELETE FROM app_permissions WHERE tenant_id = $1;
            DELETE FROM apps WHERE tenant_id = $1;
            DELETE FROM permission_versions WHERE tenant_id = $1;
            DELETE FROM permission_sets WHERE tenant_id = $1;
            DELETE FROM users WHERE tenant_id = $1;
            DELETE FROM roles WHERE tenant_id = $1;
            DELETE FROM audit_log WHERE tenant_id = $1;
            DELETE FROM tenants WHERE id = $1;
            """,
            tenantId);
    }

    private TenantContext Context => new(tenantId, userId, TenantContext.PlatformAudience);

    private PermissionService Service() => new(
        new TenantConnectionFactory(AppConnectionString),
        new DbPermissionStore(),
        new EffectivePermissionCache(new RedisCache(new RedisOptions(""))),
        new AuditLogWriter());

    [Fact]
    public async Task Migration003_CreatesSecurityTables_WithRlsForced()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await using var check = new NpgsqlCommand(
            """
            SELECT relname FROM pg_class
            WHERE relname IN ('roles', 'permission_sets', 'permission_set_assignments',
                              'object_permissions', 'field_permissions', 'system_permissions',
                              'app_permissions', 'permission_versions')
              AND relrowsecurity AND relforcerowsecurity
            """,
            admin);
        var found = new List<string>();
        await using var reader = await check.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            found.Add(reader.GetString(0));
        }
        Assert.Equal(8, found.Count);
    }

    [Fact]
    public async Task RoleTree_CreateAndAncestors()
    {
        var service = Service();
        var root = await service.CreateRoleAsync(Context, null, "Admin", "Top of the tree");
        var middle = await service.CreateRoleAsync(Context, root, "Manager", "");
        var leaf = await service.CreateRoleAsync(Context, middle, "Staff", "");

        var ancestors = await service.GetRoleAncestorsAsync(Context, leaf);
        Assert.Equal(2, ancestors.Count);
        Assert.Equal(middle, ancestors[0].Id);
        Assert.Equal(root, ancestors[1].Id);

        var roles = await service.GetRolesAsync(Context);
        Assert.Equal(3, roles.Count);
    }

    [Fact]
    public async Task CreateRole_WithMissingParent_IsRefused()
    {
        var service = Service();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateRoleAsync(Context, Guid.NewGuid(), "Orphan", ""));
    }

    [Fact]
    public async Task BaseProfilePlusExtraSet_UnionGrantsBoth()
    {
        var service = Service();
        var baseSet = await service.CreatePermissionSetAsync(Context, "Salesperson", "Base profile", isBaseProfile: true);
        var extraSet = await service.CreatePermissionSetAsync(Context, "Stock Manager", "Extra set", isBaseProfile: false);
        await service.SetObjectPermissionsAsync(Context, baseSet, "sale",
            new ObjectPermissions(CanRead: true, CanCreate: false, CanEdit: false, CanDelete: false, ViewAll: false, ModifyAll: false));
        await service.SetObjectPermissionsAsync(Context, extraSet, "sale",
            new ObjectPermissions(CanRead: false, CanCreate: true, CanEdit: true, CanDelete: false, ViewAll: false, ModifyAll: false));
        await service.AssignPermissionSetAsync(Context, userId, baseSet);
        await service.AssignPermissionSetAsync(Context, userId, extraSet);

        var effective = await service.GetEffectivePermissionsAsync(Context);
        Assert.True(effective.Object("sale").CanRead);
        Assert.True(effective.Object("sale").CanCreate);
        Assert.True(effective.Object("sale").CanEdit);
        Assert.False(effective.Object("sale").CanDelete);
        Assert.False(effective.Object("unknown").CanRead);
    }

    [Fact]
    public async Task SecondBaseProfile_IsRefused()
    {
        var service = Service();
        var first = await service.CreatePermissionSetAsync(Context, "Profile One", "", isBaseProfile: true);
        var second = await service.CreatePermissionSetAsync(Context, "Profile Two", "", isBaseProfile: true);
        await service.AssignPermissionSetAsync(Context, userId, first);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AssignPermissionSetAsync(Context, userId, second));
    }

    [Fact]
    public async Task ObjectReadDenied_WhenUserHasNoPermissionSets()
    {
        var service = Service();
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            service.RequireObjectReadAsync(Context, "sale"));
    }

    [Fact]
    public async Task FieldReadDenied_WhenObjectAllowsButFieldDoesNot()
    {
        var service = Service();
        var baseSet = await service.CreatePermissionSetAsync(Context, "Salesperson", "", isBaseProfile: true);
        await service.SetObjectPermissionsAsync(Context, baseSet, "sale",
            new ObjectPermissions(CanRead: true, CanCreate: false, CanEdit: false, CanDelete: false, ViewAll: false, ModifyAll: false));
        await service.SetFieldPermissionsAsync(Context, baseSet, "sale", "price",
            new FieldPermissions(CanRead: false, CanEdit: false));
        await service.AssignPermissionSetAsync(Context, userId, baseSet);

        // Object read passes, field read does not.
        await service.RequireObjectReadAsync(Context, "sale");
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            service.RequireFieldReadAsync(Context, "sale", "price"));

        // Granting the field read makes it pass.
        await service.SetFieldPermissionsAsync(Context, baseSet, "sale", "price",
            new FieldPermissions(CanRead: true, CanEdit: false));
        await service.RequireFieldReadAsync(Context, "sale", "price");

        // Field edit still needs object edit AND field edit.
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            service.RequireFieldEditAsync(Context, "sale", "price"));
    }

    [Fact]
    public async Task CacheInvalidates_WhenPermissionsChange()
    {
        var service = Service();
        var baseSet = await service.CreatePermissionSetAsync(Context, "Salesperson", "", isBaseProfile: true);
        await service.AssignPermissionSetAsync(Context, userId, baseSet);

        var before = await service.GetEffectivePermissionsAsync(Context);
        Assert.False(before.Object("sale").CanRead);

        // Granting read bumps the permission version, so the next
        // read must not serve the cached "no access" answer.
        await service.SetObjectPermissionsAsync(Context, baseSet, "sale",
            new ObjectPermissions(CanRead: true, CanCreate: false, CanEdit: false, CanDelete: false, ViewAll: false, ModifyAll: false));
        var after = await service.GetEffectivePermissionsAsync(Context);
        Assert.True(after.Object("sale").CanRead);
        Assert.True(after.Version > before.Version);
    }

    [Fact]
    public async Task SystemAndAppPermissions_LoadInTheSameCall_NoDuplicates()
    {
        var service = Service();
        var baseSet = await service.CreatePermissionSetAsync(Context, "Admin", "", isBaseProfile: true);
        var appId = Guid.NewGuid();

        // app_permissions.app_id references apps, so the app must
        // exist before a permission can be granted for it.
        await using var admin = await OpenAdminConnectionAsync();
        await using (var app = new NpgsqlCommand(
            "INSERT INTO apps (tenant_id, id, slug, name, label) VALUES ($1, $2, 'test-app', 'test-app', 'Test App')",
            admin))
        {
            app.Parameters.AddWithValue(tenantId);
            app.Parameters.AddWithValue(appId);
            await app.ExecuteNonQueryAsync();
        }

        await service.SetSystemPermissionAsync(Context, baseSet, "manage_users", granted: true);
        await service.SetAppPermissionAsync(Context, baseSet, appId, "approve_refund", granted: true);
        await service.SetAppPermissionAsync(Context, baseSet, appId, "approve_refund", granted: true);
        await service.AssignPermissionSetAsync(Context, userId, baseSet);

        var effective = await service.GetEffectivePermissionsAsync(Context);
        Assert.True(effective.HasSystemPermission("manage_users"));
        Assert.False(effective.HasSystemPermission("manage_store"));
        Assert.True(effective.HasAppPermission(appId, "approve_refund"));
        Assert.Single(effective.AppPermissions[appId]);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SetSystemPermissionAsync(Context, baseSet, "not_a_real_permission", granted: true));
    }

    [Fact]
    public async Task LandingApp_RoundTrips_PerUser()
    {
        var service = Service();
        Assert.Null(await service.GetLandingAppIdAsync(Context));
        var appId = Guid.NewGuid();
        await service.SetLandingAppIdAsync(Context, appId);
        Assert.Equal(appId, await service.GetLandingAppIdAsync(Context));
        await service.SetLandingAppIdAsync(Context, null);
        Assert.Null(await service.GetLandingAppIdAsync(Context));
    }

    [Fact]
    public async Task Roles_AreIsolatedBetweenTenants()
    {
        var service = Service();
        await service.CreateRoleAsync(Context, null, "Only In This Tenant", "");

        // A second tenant, with its own connection, must not see it.
        var otherTenantId = Guid.NewGuid();
        await using var admin = await OpenAdminConnectionAsync();
        await using (var tenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2)", admin))
        {
            tenant.Parameters.AddWithValue(otherTenantId);
            tenant.Parameters.AddWithValue("Other Tenant");
            await tenant.ExecuteNonQueryAsync();
        }

        try
        {
            var otherContext = new TenantContext(otherTenantId, Guid.NewGuid(), TenantContext.PlatformAudience);
            var otherRoles = await service.GetRolesAsync(otherContext);
            Assert.Empty(otherRoles);
        }
        finally
        {
            await using var cleanup = new NpgsqlCommand(
                "DELETE FROM tenants WHERE id = $1", admin);
            cleanup.Parameters.AddWithValue(otherTenantId);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task IsTenantSuperadmin_TrueOnlyForTenantSuperadmin()
    {
        var service = Service();

        // The test user is ordinary.
        Assert.False(await service.IsTenantSuperadminAsync(Context));

        // A second user flagged as the tenant superadmin is.
        var superadminId = Guid.NewGuid();
        await using var admin = await OpenAdminConnectionAsync();
        await using (var user = new NpgsqlCommand(
            "INSERT INTO users (tenant_id, id, email, password_hash, status, is_tenant_superadmin) VALUES ($1, $2, $3, $4, 'active', true)",
            admin))
        {
            user.Parameters.AddWithValue(tenantId);
            user.Parameters.AddWithValue(superadminId);
            user.Parameters.AddWithValue("security-superadmin@example.com");
            user.Parameters.AddWithValue(PasswordHasher.Hash("correct-password-1"));
            await user.ExecuteNonQueryAsync();
        }
        var superadminContext = new TenantContext(tenantId, superadminId, TenantContext.PlatformAudience);
        Assert.True(await service.IsTenantSuperadminAsync(superadminContext));

        // A superadmin flag in another tenant does not leak: the same
        // user id, flagged as superadmin in a different tenant, is
        // still not this tenant's superadmin.
        var otherTenantId = Guid.NewGuid();
        try
        {
            await using (var tenant = new NpgsqlCommand(
                "INSERT INTO tenants (id, name) VALUES ($1, $2)", admin))
            {
                tenant.Parameters.AddWithValue(otherTenantId);
                tenant.Parameters.AddWithValue("Other Tenant");
                await tenant.ExecuteNonQueryAsync();
            }
            await using (var user = new NpgsqlCommand(
                "INSERT INTO users (tenant_id, id, email, password_hash, status, is_tenant_superadmin) VALUES ($1, $2, $3, $4, 'active', true)",
                admin))
            {
                user.Parameters.AddWithValue(otherTenantId);
                user.Parameters.AddWithValue(userId);
                user.Parameters.AddWithValue("security-user@example.com");
                user.Parameters.AddWithValue(PasswordHasher.Hash("correct-password-1"));
                await user.ExecuteNonQueryAsync();
            }
            Assert.False(await service.IsTenantSuperadminAsync(Context));
        }
        finally
        {
            // One statement per command: Npgsql 9 refuses several
            // statements in one parameterized command (42601).
            await using (var deleteUsers = new NpgsqlCommand(
                "DELETE FROM users WHERE tenant_id = $1", admin))
            {
                deleteUsers.Parameters.AddWithValue(otherTenantId);
                await deleteUsers.ExecuteNonQueryAsync();
            }
            await using (var deleteTenant = new NpgsqlCommand(
                "DELETE FROM tenants WHERE id = $1", admin))
            {
                deleteTenant.Parameters.AddWithValue(otherTenantId);
                await deleteTenant.ExecuteNonQueryAsync();
            }
        }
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
