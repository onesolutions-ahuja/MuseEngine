using System.Text.Json;
using Npgsql;
using Platform.Infrastructure;
using Platform.Infrastructure.Redis;
using Platform.Modules.Identity;
using Platform.Modules.Metadata;
using Platform.Modules.Security;
using Platform.Modules.Store;

namespace Platform.Tests;

/// <summary>
/// Module 5 against real PostgreSQL: Publish Global, install (upsert,
/// never delete), the editable copy, version 0 protection, versions
/// 1-10 rotation, and no global updates to an edited copy.
/// Needs PostgreSQL running (same setup as LoginTests). If it is not
/// running, the tests fail with a clear message telling you to start
/// it. The RLS checks run as the limited museengine_test_app role,
/// never as a superuser.
/// </summary>
public sealed class StoreDbTests : IAsyncLifetime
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
    private Guid otherTenantId;
    private Guid otherUserId;
    private IStoreService storeService = null!;
    private IMetadataService metadataService = null!;

    private TenantContext Context => new(tenantId, userId, TenantContext.PlatformAudience);
    private TenantContext OtherContext => new(otherTenantId, otherUserId, TenantContext.PlatformAudience);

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
            GRANT SELECT, INSERT, UPDATE, DELETE ON store_packages TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON store_package_versions TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON apps TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON app_versions TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON app_publications TO museengine_test_app;
            GRANT USAGE, SELECT ON SEQUENCE metadata_field_seq TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        otherTenantId = Guid.NewGuid();
        otherUserId = Guid.NewGuid();
        // Both tenants' first users are tenant superadmins, so the
        // first-admin bootstrap applies to publishing and installing.
        await CreateTenantUserAsync(admin, tenantId, userId, "store-user@example.com", "Store Test Tenant", isTenantSuperadmin: true);
        await CreateTenantUserAsync(admin, otherTenantId, otherUserId, "store-other@example.com", "Store Other Tenant", isTenantSuperadmin: true);

        var factory = new TenantConnectionFactory(AppConnectionString);
        var permissions = new PermissionService(
            factory,
            new DbPermissionStore(),
            new EffectivePermissionCache(new RedisCache(new RedisOptions(""))),
            new AuditLogWriter());
        metadataService = new MetadataService(
            factory,
            new DbMetadataStore(),
            permissions,
            new AuditLogWriter());
        storeService = new StoreService(
            factory,
            new DbStoreStore(),
            metadataService,
            permissions,
            new AuditLogWriter());
    }

    public async Task DisposeAsync()
    {
        await using var admin = await OpenAdminConnectionAsync();
        foreach (var tenant in new[] { otherTenantId, tenantId }) // installer first: its installed apps point at the publisher tenant
        {
            await TestSql.ExecuteScriptAsync(admin,
                """
                DELETE FROM app_publications WHERE tenant_id = $1;
                DELETE FROM app_versions WHERE tenant_id = $1;
                DELETE FROM app_settings WHERE tenant_id = $1;
                DELETE FROM app_permissions WHERE tenant_id = $1;
                DELETE FROM apps WHERE tenant_id = $1;
                DELETE FROM store_package_versions WHERE package_id IN (SELECT id FROM store_packages WHERE publisher_tenant_id = $1);
                DELETE FROM store_packages WHERE publisher_tenant_id = $1;
                DELETE FROM record_index WHERE tenant_id = $1;
                DELETE FROM records WHERE tenant_id = $1;
                DELETE FROM metadata_dependencies WHERE tenant_id = $1;
                DELETE FROM field_set_members WHERE tenant_id = $1;
                DELETE FROM field_sets WHERE tenant_id = $1;
                UPDATE objects SET name_field_id = NULL WHERE tenant_id = $1;
                DELETE FROM fields WHERE tenant_id = $1;
                DELETE FROM objects WHERE tenant_id = $1;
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
                tenant);
        }
    }

    [Fact]
    public async Task PublishGlobal_CreatesVersion1_ThenVersion2()
    {
        var (packageId, v1) = await storeService.PublishGlobalAsync(Context, "orders_app", "Orders", "Orders app", SampleDefinition());
        Assert.Equal(1, v1);
        var (samePackageId, v2) = await storeService.PublishGlobalAsync(Context, "orders_app", "Orders", "Orders app v2", SampleDefinition());
        Assert.Equal(packageId, samePackageId);
        Assert.Equal(2, v2);

        var detail = await storeService.GetPackageAsync(Context, packageId);
        Assert.Equal(2, detail.Versions.Count);
        Assert.Equal("orders_app", detail.Package.Name);
    }

    [Fact]
    public async Task PublishGlobal_SameNameByOtherTenant_IsRefused()
    {
        await storeService.PublishGlobalAsync(Context, "orders_app", "Orders", "", SampleDefinition());
        await Assert.ThrowsAsync<StoreConflictException>(() =>
            storeService.PublishGlobalAsync(OtherContext, "orders_app", "Orders", "", SampleDefinition()));
    }

    [Fact]
    public async Task PublishGlobal_BadDefinition_IsRejected()
    {
        var bad = JsonDocument.Parse("""{"landingPage": "Orders"}""").RootElement;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storeService.PublishGlobalAsync(Context, "bad_app", "Bad", "", bad));
    }

    [Fact]
    public async Task Install_CreatesAppVersion0ProtectedAndLive_WithUpsertedData()
    {
        var (packageId, _) = await storeService.PublishGlobalAsync(Context, "orders_app", "Orders", "", SampleDefinition());

        // Install from the other tenant: the publisher and the
        // installer are different tenants, as in real life.
        var result = await storeService.InstallAsync(OtherContext, packageId, versionNo: null);

        Assert.True(result.IsNewApp);
        Assert.Equal(0, result.InstalledVersion.VersionNo);
        Assert.True(result.InstalledVersion.IsProtected);
        Assert.Equal(1, result.ObjectsUpserted);
        Assert.True(result.FieldsUpserted >= 2);
        Assert.Equal(1, result.RecordsUpserted);
        Assert.Equal(0, result.RecordsUpdated);
        Assert.Equal(packageId, result.App.SourcePackageId);
        Assert.Equal(1, result.App.SourcePackageVersion);

        var versions = await storeService.GetAppVersionsAsync(OtherContext, result.App.Id);
        Assert.Single(versions);

        // The seeded record is really there, in the installing tenant.
        var page = await metadataService.ListRecordsAsync(OtherContext, "sale",
            new Dictionary<string, string>(), null, false, 1, 10);
        Assert.Equal(1, page.TotalCount);
        Assert.Equal("Sample sale", page.Records[0].Name);
    }

    [Fact]
    public async Task Install_SameVersionTwice_IsIdempotent()
    {
        var (packageId, _) = await storeService.PublishGlobalAsync(Context, "orders_app", "Orders", "", SampleDefinition());
        var first = await storeService.InstallAsync(OtherContext, packageId, null);
        var second = await storeService.InstallAsync(OtherContext, packageId, null);

        Assert.Equal(first.App.Id, second.App.Id);
        Assert.False(second.IsNewApp);
        Assert.Equal(0, second.ObjectsUpserted);
        Assert.Equal(0, second.RecordsUpserted);

        var apps = await storeService.ListTenantAppsAsync(OtherContext);
        Assert.Single(apps);
    }

    [Fact]
    public async Task Install_UpdatesExistingRecordInsteadOfDuplicating()
    {
        var (packageId, _) = await storeService.PublishGlobalAsync(Context, "orders_app", "Orders", "", SampleDefinition("Sample sale", 25.5m));
        await storeService.InstallAsync(OtherContext, packageId, null);

        // The publisher changes the seed data and releases version 2.
        await storeService.PublishGlobalAsync(Context, "orders_app", "Orders", "", SampleDefinition("Sample sale", 40m));
        var result = await storeService.InstallAsync(OtherContext, packageId, 2);

        Assert.Equal(1, result.RecordsUpdated);
        Assert.Equal(0, result.RecordsUpserted);
        var page = await metadataService.ListRecordsAsync(OtherContext, "sale",
            new Dictionary<string, string>(), null, false, 1, 10);
        Assert.Equal(1, page.TotalCount);
        Assert.Equal(40m, Convert.ToDecimal(page.Records[0].Values["total"]));
    }

    [Fact]
    public async Task Install_ReusesExistingObjectAndField()
    {
        // The installing tenant already made a Sale object themselves.
        var existing = await metadataService.CreateObjectAsync(OtherContext, "Sale");
        _ = existing;

        var (packageId, _) = await storeService.PublishGlobalAsync(Context, "orders_app", "Orders", "", SampleDefinition());
        var result = await storeService.InstallAsync(OtherContext, packageId, null);

        Assert.Equal(0, result.ObjectsUpserted);
        Assert.Equal(1, result.RecordsUpserted);
    }

    [Fact]
    public async Task Install_NewerVersion_DoesNotTouchEditedCopy()
    {
        var (packageId, _) = await storeService.PublishGlobalAsync(Context, "orders_app", "Orders", "", SampleDefinition("Sample sale", 25.5m));
        var installed = await storeService.InstallAsync(OtherContext, packageId, null);

        // The tenant edits the app: version 1, their own copy.
        var edited = SampleDefinition("Sample sale", 25.5m);
        _ = edited;
        var editedDefinition = JsonDocument.Parse("""{"label": "Orders edited", "landingPage": "Orders"}""").RootElement;
        var v1 = await storeService.SaveEditedVersionAsync(OtherContext, installed.App.Id, editedDefinition);
        Assert.Equal(1, v1.VersionNo);

        // Publisher releases version 2; the tenant installs it.
        await storeService.PublishGlobalAsync(Context, "orders_app", "Orders", "", SampleDefinition("Sample sale", 40m));
        var updated = await storeService.InstallAsync(OtherContext, packageId, 2);

        // The new definition arrived as a new, not-live version...
        Assert.Equal(2, updated.InstalledVersion.VersionNo);
        Assert.False(updated.InstalledVersion.IsProtected);
        // ...but version 0 (the installed snapshot) is unchanged...
        var versions = await storeService.GetAppVersionsAsync(OtherContext, installed.App.Id);
        Assert.Equal(3, versions.Count);
        Assert.Equal("Orders", versions[0].Definition.GetProperty("label").GetString());
        // ...and the tenant's edited version 1 is untouched.
        Assert.Equal("Orders edited", versions[1].Definition.GetProperty("label").GetString());
        // The seed data did get upserted.
        Assert.Equal(1, updated.RecordsUpdated);
    }

    [Fact]
    public async Task DeleteVersion0_IsRefused_DeleteVersion1_Works()
    {
        var (packageId, _) = await storeService.PublishGlobalAsync(Context, "orders_app", "Orders", "", SampleDefinition());
        var installed = await storeService.InstallAsync(OtherContext, packageId, null);
        var editedDefinition = JsonDocument.Parse("""{"label": "Orders edited", "landingPage": "Orders"}""").RootElement;
        await storeService.SaveEditedVersionAsync(OtherContext, installed.App.Id, editedDefinition);

        await Assert.ThrowsAsync<StoreConflictException>(() =>
            storeService.DeleteAppVersionAsync(OtherContext, installed.App.Id, 0));

        await storeService.DeleteAppVersionAsync(OtherContext, installed.App.Id, 1);
        var versions = await storeService.GetAppVersionsAsync(OtherContext, installed.App.Id);
        Assert.Single(versions);
        Assert.Equal(0, versions[0].VersionNo);
    }

    [Fact]
    public async Task Rotation_SavingVersion11DeletesVersion1()
    {
        var (packageId, _) = await storeService.PublishGlobalAsync(Context, "orders_app", "Orders", "", SampleDefinition());
        var installed = await storeService.InstallAsync(OtherContext, packageId, null);

        for (var i = 1; i <= 11; i++)
        {
            var definition = JsonDocument.Parse($"{{\"label\": \"Orders edit {i}\", \"landingPage\": \"Orders\"}}").RootElement;
            var saved = await storeService.SaveEditedVersionAsync(OtherContext, installed.App.Id, definition);
            Assert.Equal(i, saved.VersionNo);
        }

        var versions = await storeService.GetAppVersionsAsync(OtherContext, installed.App.Id);
        // Version 0 (protected) plus 10 edited versions: 2 to 11.
        Assert.Equal(11, versions.Count);
        Assert.Equal(0, versions[0].VersionNo);
        Assert.True(versions[0].IsProtected);
        Assert.Equal(2, versions[1].VersionNo);
        Assert.Equal(11, versions[^1].VersionNo);
    }

    [Fact]
    public async Task CrossTenant_InstalledAppNotVisible()
    {
        var (packageId, _) = await storeService.PublishGlobalAsync(Context, "orders_app", "Orders", "", SampleDefinition());
        var installed = await storeService.InstallAsync(OtherContext, packageId, null);

        // The publisher tenant has no apps of its own: the install
        // lives only in the installing tenant.
        var publisherApps = await storeService.ListTenantAppsAsync(Context);
        Assert.Empty(publisherApps);

        // And the installing tenant cannot see the publisher's apps.
        var otherApps = await storeService.ListTenantAppsAsync(OtherContext);
        Assert.Single(otherApps);
        Assert.Equal(installed.App.Id, otherApps[0].Id);
    }

    [Fact]
    public async Task Unlist_RemovesFromList_AndBlocksInstall()
    {
        var (packageId, _) = await storeService.PublishGlobalAsync(Context, "orders_app", "Orders", "", SampleDefinition());
        await storeService.UnlistPackageAsync(Context, packageId);

        var packages = await storeService.ListPackagesAsync(OtherContext);
        Assert.Empty(packages);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storeService.InstallAsync(OtherContext, packageId, null));
    }

    /// <summary>
    /// A small Orders package: one required object (Sale, with Total
    /// and Status fields) and one seed record, matched on the Name
    /// field. The definition is what Publish Global stores.
    /// </summary>
    internal static JsonElement SampleDefinition(string name = "Sample sale", decimal total = 25.5m)
    {
        var totalText = total.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var json = $$"""
            {
              "label": "Orders",
              "landingPage": "Orders",
              "tokenLifetimeSeconds": 86400,
              "requiredObjects": [
                {
                  "label": "Sale",
                  "fields": [
                    { "label": "Total", "type": "currency", "required": false, "unique": false, "indexed": true },
                    { "label": "Status", "type": "picklist", "required": false, "unique": false, "indexed": false, "picklistValues": ["Open", "Closed"] }
                  ]
                }
              ],
              "requiredData": [
                { "objectApiName": "sale", "matchField": "name", "values": { "name": "{{name}}", "total": {{totalText}}, "status": "Open" } }
              ],
              "pages": []
            }
            """;
        return JsonDocument.Parse(json).RootElement;
    }

    private async Task CreateTenantUserAsync(NpgsqlConnection admin, Guid tenant, Guid user, string email, string tenantName, bool isTenantSuperadmin = false)
    {
        await using (var insertTenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2) ON CONFLICT (id) DO NOTHING", admin))
        {
            insertTenant.Parameters.AddWithValue(tenant);
            insertTenant.Parameters.AddWithValue(tenantName);
            await insertTenant.ExecuteNonQueryAsync();
        }

        await using (var userCommand = new NpgsqlCommand(
            "INSERT INTO users (tenant_id, id, email, password_hash, status, is_tenant_superadmin) VALUES ($1, $2, $3, $4, 'active', $5)",
            admin))
        {
            userCommand.Parameters.AddWithValue(tenant);
            userCommand.Parameters.AddWithValue(user);
            userCommand.Parameters.AddWithValue(email);
            userCommand.Parameters.AddWithValue(PasswordHasher.Hash("correct-password-1"));
            userCommand.Parameters.AddWithValue(isTenantSuperadmin);
            await userCommand.ExecuteNonQueryAsync();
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

    private static async Task<NpgsqlConnection> OpenAdminConnectionAsync()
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
        throw new DirectoryNotFoundException("Could not find db/migrations. Run from the repo root.");
    }
}
