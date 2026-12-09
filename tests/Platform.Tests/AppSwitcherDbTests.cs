using Npgsql;
using Platform.Infrastructure;
using Platform.Infrastructure.Redis;
using Platform.Modules.AppSwitcher;
using Platform.Modules.Identity;
using Platform.Modules.Security;

namespace Platform.Tests;

/// <summary>
/// Module 7 against real PostgreSQL: migration 006 (unified
/// registry), RLS on the apps registry, the switcher service end
/// to end (register, publish, list live only, landing app,
/// restricted apps, admin set-landing-app), and cross-tenant
/// isolation of apps. The unified-registry tests cover the
/// Module 5 Store seam: registering a store app keeps its package
/// origin, publishing sets the app-level is_live flag, an own
/// app's name defaults to its slug, and duplicate names and
/// package-less store apps are refused.
///
/// Needs PostgreSQL running (same setup as LoginTests). If it is not
/// running, the tests fail with a clear message telling you to start
/// it. The RLS checks run as the limited museengine_test_app role,
/// never as a superuser.
/// </summary>
public sealed class AppSwitcherDbTests : IAsyncLifetime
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
    private Guid otherUserId;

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
            GRANT SELECT, INSERT, UPDATE ON apps TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON app_settings TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON app_versions TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON app_publications TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        otherUserId = Guid.NewGuid();
        await CreateUserAsync(admin, userId, "switcher-user@example.com");
        await CreateUserAsync(admin, otherUserId, "switcher-other@example.com");
    }

    public async Task DisposeAsync()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await using var delete = new NpgsqlCommand(
            """
            DELETE FROM app_publications WHERE tenant_id = $1;
            DELETE FROM app_versions WHERE tenant_id = $1;
            DELETE FROM app_settings WHERE tenant_id = $1;
            DELETE FROM app_permissions WHERE tenant_id = $1;
            DELETE FROM apps WHERE tenant_id = $1;
            DELETE FROM user_directory WHERE tenant_id = $1;
            DELETE FROM permission_set_assignments WHERE tenant_id = $1;
            DELETE FROM object_permissions WHERE tenant_id = $1;
            DELETE FROM field_permissions WHERE tenant_id = $1;
            DELETE FROM system_permissions WHERE tenant_id = $1;
            DELETE FROM permission_versions WHERE tenant_id = $1;
            DELETE FROM permission_sets WHERE tenant_id = $1;
            DELETE FROM users WHERE tenant_id = $1;
            DELETE FROM roles WHERE tenant_id = $1;
            DELETE FROM audit_log WHERE tenant_id = $1;
            DELETE FROM tenants WHERE id = $1;
            """,
            admin);
        delete.Parameters.AddWithValue(tenantId);
        await delete.ExecuteNonQueryAsync();
    }

    private TenantContext Context => new(tenantId, userId, TenantContext.PlatformAudience);

    private AppSwitcherService Switcher() => new(
        new TenantConnectionFactory(AppConnectionString),
        new DbAppSwitcherStore(),
        Permissions(),
        new DbPermissionStore(),
        new AuditLogWriter());

    private PermissionService Permissions() => new(
        new TenantConnectionFactory(AppConnectionString),
        new DbPermissionStore(),
        new EffectivePermissionCache(new RedisCache(new RedisOptions(""))),
        new AuditLogWriter());

    [Fact]
    public async Task Migration006_CreatesUnifiedRegistry_WithRlsForced()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await using var check = new NpgsqlCommand(
            """
            SELECT relname FROM pg_class
            WHERE relname IN ('apps', 'app_settings', 'app_versions', 'app_publications')
              AND relrowsecurity AND relforcerowsecurity
            """,
            admin);
        var found = new List<string>();
        await using var reader = await check.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            found.Add(reader.GetString(0));
        }
        Assert.Equal(4, found.Count);

        // The unified columns from both modules must exist: Module 7's
        // slug, Module 5's name / publisher / source package / is_live,
        // and Module 7's bundle_uri on publications.
        await using var cols = new NpgsqlCommand(
            """
            SELECT table_name, column_name FROM information_schema.columns
            WHERE table_name IN ('apps', 'app_publications')
              AND column_name IN ('slug', 'name', 'publisher_tenant_id',
                  'source_package_id', 'source_package_version', 'is_live', 'bundle_uri')
            """,
            admin);
        var columns = new List<string>();
        await using var colReader = await cols.ExecuteReaderAsync();
        while (await colReader.ReadAsync())
        {
            columns.Add(colReader.GetString(0) + "." + colReader.GetString(1));
        }
        Assert.Contains("apps.slug", columns);
        Assert.Contains("apps.name", columns);
        Assert.Contains("apps.publisher_tenant_id", columns);
        Assert.Contains("apps.source_package_id", columns);
        Assert.Contains("apps.source_package_version", columns);
        Assert.Contains("apps.is_live", columns);
        Assert.Contains("app_publications.bundle_uri", columns);
    }

    // --- Unified registry (Modules 5 + 7 merged) -------------------

    [Fact]
    public async Task RegisterStoreApp_KeepsPackageOrigin_AndPublishSetsIsLive()
    {
        var switcher = Switcher();
        var packageId = Guid.NewGuid();
        var appId = await switcher.RegisterPublishedAppAsync(
            Context, "till", "Till", "Till from the Store", "store", "Till", 86400,
            name: "till", publisherTenantId: tenantId,
            sourcePackageId: packageId, sourcePackageVersion: 2);

        // Not live before any version is published.
        Assert.Empty(await switcher.ListAppsAsync(Context));

        await switcher.PublishAppVersionAsync(Context, appId, 0, isProtected: true, "{}", "");

        var app = Assert.Single(await switcher.ListAppsAsync(Context));
        Assert.Equal("till", app.Name);
        Assert.Equal("store", app.Source);
        Assert.Equal(packageId, app.SourcePackageId);
        Assert.Equal(2, app.SourcePackageVersion);
        Assert.Equal(tenantId, app.PublisherTenantId);
        Assert.True(app.IsLive);

        await using var admin = await OpenAdminConnectionAsync();
        await using var check = new NpgsqlCommand(
            "SELECT is_live FROM apps WHERE id = $1", admin);
        check.Parameters.AddWithValue(appId);
        Assert.Equal(true, await check.ExecuteScalarAsync());
    }

    [Fact]
    public async Task OwnApp_NameDefaultsToSlug_AndPublisherIsOwnTenant()
    {
        var switcher = Switcher();
        var appId = await switcher.RegisterPublishedAppAsync(Context, "orders", "Orders", "", "own", "Orders", 14400);
        await switcher.PublishAppVersionAsync(Context, appId, 0, isProtected: true, "{}", "");

        var app = Assert.Single(await switcher.ListAppsAsync(Context));
        Assert.Equal("orders", app.Name);
        Assert.Equal(tenantId, app.PublisherTenantId);
        Assert.Null(app.SourcePackageId);
        Assert.True(app.IsLive); // published above, so live
    }

    [Fact]
    public async Task DuplicateName_IsRefused()
    {
        var switcher = Switcher();
        await switcher.RegisterPublishedAppAsync(Context, "till-one", "Till", "", "own", "", 14400);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            switcher.RegisterPublishedAppAsync(Context, "till-two", "Till 2", "", "own", "", 14400,
                name: "till-one"));
    }

    [Fact]
    public async Task StoreApp_WithoutPackage_IsRefused()
    {
        var switcher = Switcher();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            switcher.RegisterPublishedAppAsync(Context, "till", "Till", "", "store", "", 14400));
    }

    [Fact]
    public async Task RegisterAndPublish_ListShowsLiveApp()
    {
        var switcher = Switcher();
        var appId = await switcher.RegisterPublishedAppAsync(Context, "orders", "Orders", "Take orders", "own", "Orders", 14400);
        await switcher.PublishAppVersionAsync(Context, appId, 0, isProtected: true, "{}", "");

        var apps = await switcher.ListAppsAsync(Context);
        var app = Assert.Single(apps);
        Assert.Equal(appId, app.Id);
        Assert.Equal("orders", app.Slug);
        Assert.Equal("/apps/orders", app.Url);
        Assert.Equal("Orders", app.LandingPage);
        Assert.False(app.IsLandingApp);

        var launch = await switcher.GetLaunchTargetAsync(Context, appId);
        Assert.NotNull(launch);
        Assert.Equal("/apps/orders", launch!.Url);
    }

    [Fact]
    public async Task UnpublishedApp_IsNotListed()
    {
        var switcher = Switcher();
        await switcher.RegisterPublishedAppAsync(Context, "draft", "Draft", "", "own", "", 14400);

        Assert.Empty(await switcher.ListAppsAsync(Context));
        Assert.Null(await switcher.GetLandingAppAsync(Context));
    }

    [Fact]
    public async Task DuplicateSlug_IsRefused()
    {
        var switcher = Switcher();
        await switcher.RegisterPublishedAppAsync(Context, "orders", "Orders", "", "own", "", 14400);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            switcher.RegisterPublishedAppAsync(Context, "orders", "Orders Again", "", "own", "", 14400));
    }

    [Fact]
    public async Task BadSlug_IsRefused()
    {
        var switcher = Switcher();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            switcher.RegisterPublishedAppAsync(Context, "Bad Slug!", "Bad", "", "own", "", 14400));
    }

    [Fact]
    public async Task SecondPublish_SupersedesFirst_ListStillShowsOneApp()
    {
        var switcher = Switcher();
        var appId = await switcher.RegisterPublishedAppAsync(Context, "orders", "Orders", "", "own", "", 14400);
        await switcher.PublishAppVersionAsync(Context, appId, 0, isProtected: true, "{}", "");
        await switcher.PublishAppVersionAsync(Context, appId, 1, isProtected: false, "{}", "");

        Assert.Single(await switcher.ListAppsAsync(Context));

        // Exactly one live publication per app: the old one is superseded.
        await using var admin = await OpenAdminConnectionAsync();
        await using var check = new NpgsqlCommand(
            "SELECT COUNT(*) FROM app_publications WHERE app_id = $1 AND is_live",
            admin);
        check.Parameters.AddWithValue(appId);
        Assert.Equal(1L, await check.ExecuteScalarAsync());
    }

    [Fact]
    public async Task LandingApp_SetAndReturned_ThenFallsBackWhenNotOpenable()
    {
        var switcher = Switcher();
        var appId = await switcher.RegisterPublishedAppAsync(Context, "orders", "Orders", "", "own", "Orders", 14400);
        await switcher.PublishAppVersionAsync(Context, appId, 0, isProtected: true, "{}", "");

        Assert.Null(await switcher.GetLandingAppAsync(Context));

        await switcher.SetLandingAppForUserAsync(Context, userId, appId);
        var landing = await switcher.GetLandingAppAsync(Context);
        Assert.NotNull(landing);
        Assert.Equal(appId, landing!.AppId);
        Assert.Equal("/apps/orders", landing.Url);

        // A landing app that was never published cannot be opened:
        // login falls back to the setup page instead of erroring.
        var draftId = await switcher.RegisterPublishedAppAsync(Context, "draft", "Draft", "", "own", "", 14400);
        await switcher.SetLandingAppForUserAsync(Context, userId, draftId);
        Assert.Null(await switcher.GetLandingAppAsync(Context));

        // Clearing it also falls back to the setup page.
        await switcher.SetLandingAppForUserAsync(Context, userId, null);
        Assert.Null(await switcher.GetLandingAppAsync(Context));
    }

    [Fact]
    public async Task RestrictedApp_HiddenWithoutOpen_ThenShownWithOpen()
    {
        var switcher = Switcher();
        var permissions = Permissions();
        var appId = await switcher.RegisterPublishedAppAsync(Context, "orders", "Orders", "", "own", "", 14400);
        await switcher.PublishAppVersionAsync(Context, appId, 0, isProtected: true, "{}", "");

        // Open to everyone while nothing restricts it.
        Assert.Single(await switcher.ListAppsAsync(Context));

        // As soon as any permission set says anything about the app,
        // it is restricted: a different app permission does not open it.
        var baseSet = await permissions.CreatePermissionSetAsync(Context, "Staff", "", isBaseProfile: true);
        await permissions.SetAppPermissionAsync(Context, baseSet, appId, "approve_refund", granted: true);
        await permissions.AssignPermissionSetAsync(Context, userId, baseSet);
        Assert.Empty(await switcher.ListAppsAsync(Context));
        Assert.Null(await switcher.GetLaunchTargetAsync(Context, appId));

        await permissions.SetAppPermissionAsync(Context, baseSet, appId, "open", granted: true);
        Assert.Single(await switcher.ListAppsAsync(Context));
    }

    [Fact]
    public async Task ManageApps_SeesRestrictedApp()
    {
        var switcher = Switcher();
        var permissions = Permissions();
        var appId = await switcher.RegisterPublishedAppAsync(Context, "orders", "Orders", "", "own", "", 14400);
        await switcher.PublishAppVersionAsync(Context, appId, 0, isProtected: true, "{}", "");

        var baseSet = await permissions.CreatePermissionSetAsync(Context, "Staff", "", isBaseProfile: true);
        await permissions.SetAppPermissionAsync(Context, baseSet, appId, "approve_refund", granted: true);
        await permissions.AssignPermissionSetAsync(Context, userId, baseSet);
        Assert.Empty(await switcher.ListAppsAsync(Context));

        await permissions.SetSystemPermissionAsync(Context, baseSet, "manage_apps", granted: true);
        Assert.Single(await switcher.ListAppsAsync(Context));
    }

    [Fact]
    public async Task AdminSetLandingApp_ForAnotherUser()
    {
        var switcher = Switcher();
        var appId = await switcher.RegisterPublishedAppAsync(Context, "orders", "Orders", "", "own", "", 14400);
        await switcher.PublishAppVersionAsync(Context, appId, 0, isProtected: true, "{}", "");

        await switcher.SetLandingAppForUserAsync(Context, otherUserId, appId);

        var otherContext = new TenantContext(tenantId, otherUserId, TenantContext.PlatformAudience);
        var landing = await switcher.GetLandingAppAsync(otherContext);
        Assert.NotNull(landing);
        Assert.Equal(appId, landing!.AppId);

        // And the first user still has no landing app of their own.
        Assert.Null(await switcher.GetLandingAppAsync(Context));
    }

    [Fact]
    public async Task OtherTenantApps_AreNotListedOrLaunchable()
    {
        var switcher = Switcher();
        var appId = await switcher.RegisterPublishedAppAsync(Context, "orders", "Orders", "", "own", "", 14400);
        await switcher.PublishAppVersionAsync(Context, appId, 0, isProtected: true, "{}", "");

        // A second tenant, with its own app, must not leak into
        // this tenant's list or launch.
        var otherTenantId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        await using var admin = await OpenAdminConnectionAsync();
        await using (var tenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2)", admin))
        {
            tenant.Parameters.AddWithValue(otherTenantId);
            tenant.Parameters.AddWithValue("Other Tenant");
            await tenant.ExecuteNonQueryAsync();
        }

        var otherContext = new TenantContext(otherTenantId, otherUserId, TenantContext.PlatformAudience);
        var otherAppId = await switcher.RegisterPublishedAppAsync(otherContext, "secret", "Secret", "", "own", "", 14400);
        await switcher.PublishAppVersionAsync(otherContext, otherAppId, 0, isProtected: true, "{}", "");

        var mine = await switcher.ListAppsAsync(Context);
        Assert.Single(mine);
        Assert.Equal(appId, mine[0].Id);
        Assert.Null(await switcher.GetLaunchTargetAsync(Context, otherAppId));

        await using var cleanup = new NpgsqlCommand(
            """
            DELETE FROM app_publications WHERE tenant_id = $1;
            DELETE FROM app_versions WHERE tenant_id = $1;
            DELETE FROM app_settings WHERE tenant_id = $1;
            DELETE FROM apps WHERE tenant_id = $1;
            DELETE FROM audit_log WHERE tenant_id = $1;
            DELETE FROM tenants WHERE id = $1;
            """,
            admin);
        cleanup.Parameters.AddWithValue(otherTenantId);
        await cleanup.ExecuteNonQueryAsync();
    }

    private async Task CreateUserAsync(NpgsqlConnection admin, Guid id, string email)
    {
        await using (var tenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2) ON CONFLICT (id) DO NOTHING", admin))
        {
            tenant.Parameters.AddWithValue(tenantId);
            tenant.Parameters.AddWithValue("Switcher Test Tenant");
            await tenant.ExecuteNonQueryAsync();
        }

        await using (var user = new NpgsqlCommand(
            "INSERT INTO users (tenant_id, id, email, password_hash, status) VALUES ($1, $2, $3, $4, 'active')",
            admin))
        {
            user.Parameters.AddWithValue(tenantId);
            user.Parameters.AddWithValue(id);
            user.Parameters.AddWithValue(email);
            user.Parameters.AddWithValue(PasswordHasher.Hash("correct-password-1"));
            await user.ExecuteNonQueryAsync();
        }

        await using (var directory = new NpgsqlCommand(
            "INSERT INTO user_directory (email, tenant_id, user_id) VALUES ($1, $2, $3)", admin))
        {
            directory.Parameters.AddWithValue(email);
            directory.Parameters.AddWithValue(tenantId);
            directory.Parameters.AddWithValue(id);
            await directory.ExecuteNonQueryAsync();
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
