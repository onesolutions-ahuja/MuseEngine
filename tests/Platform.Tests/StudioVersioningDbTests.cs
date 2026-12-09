using System.Text.Json;
using Npgsql;
using Platform.DataResolver;
using Platform.Infrastructure;
using Platform.Infrastructure.Redis;
using Platform.Modules.Identity;
using Platform.Modules.Metadata;
using Platform.Modules.Security;
using Platform.Modules.Studio;

namespace Platform.Tests;

/// <summary>
/// App Studio versioning against real PostgreSQL: version 0
/// protected plus 10 edited versions (v1 to v10), the 11th edited
/// version deleting v1 first — the same rule as the Store — and the
/// first publish publishing version 0. Needs PostgreSQL running
/// (same setup as StoreDbTests). The checks run as the limited
/// museengine_test_app role, never as a superuser.
/// </summary>
public sealed class StudioVersioningDbTests : IAsyncLifetime
{
    private const string AppRole = "museengine_test_app";
    private const string AppRolePassword = "museengine_test_app";

    private static string AdminConnectionString =>
        Environment.GetEnvironmentVariable("MUSEENGINE_TEST_CONNECTION_STRING")
        ?? "Host=localhost;Port=5432;Database=museengine_test;Username=postgres;Password = AppRolePassword,";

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
    private IStudioService studioService = null!;

    private TenantContext Context => new(tenantId, userId, TenantContext.PlatformAudience);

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
            GRANT SELECT, INSERT, UPDATE, DELETE ON apps TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON app_versions TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON app_settings TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON app_publications TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON studio_publish_jobs TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON studio_app_custom_permissions TO museengine_test_app;
            GRANT USAGE, SELECT ON SEQUENCE metadata_field_seq TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        await CreateTenantUserAsync(admin, tenantId, userId, "studio-version-user@example.com", "Studio Version Test Tenant");

        var factory = new TenantConnectionFactory(AppConnectionString);
        var permissions = new PermissionService(
            factory,
            new DbPermissionStore(),
            new EffectivePermissionCache(new RedisCache(new RedisOptions(""))),
            new AuditLogWriter());
        var metadataStore = new DbMetadataStore();
        studioService = new StudioService(
            factory,
            new DbStudioStore(),
            metadataStore,
            new global::Platform.DataResolver.DataResolver(factory, metadataStore, permissions),
            permissions,
            new StudioDesignValidator(),
            new AuditLogWriter());
    }

    public async Task DisposeAsync()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await using var delete = new NpgsqlCommand(
            """
            DELETE FROM studio_publish_jobs WHERE tenant_id = $1;
            DELETE FROM studio_app_custom_permissions WHERE tenant_id = $1;
            DELETE FROM app_publications WHERE tenant_id = $1;
            DELETE FROM app_versions WHERE tenant_id = $1;
            DELETE FROM app_settings WHERE tenant_id = $1;
            DELETE FROM app_permissions WHERE tenant_id = $1;
            DELETE FROM apps WHERE tenant_id = $1;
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

    private static JsonElement Design() => JsonSerializer.Deserialize<JsonElement>("""
        {
            "id": "app-1", "name": "Till", "slug": "till",
            "landingPageId": "home", "tokenLifetimeHours": null,
            "pages": [
                {
                    "id": "home", "name": "Home", "isLandingPage": true,
                    "layout": "desktop", "width": 1280, "height": 800,
                    "components": []
                }
            ]
        }
        """);

    [Fact]
    public async Task SaveVersion_ElevenEditedVersions_KeepsV0AndDeletesV1()
    {
        var (app, v0, _) = await studioService.CreateAppAsync(Context, "Till", "Till", Design());
        Assert.Equal(0, v0.VersionNo);
        Assert.True(v0.IsProtected);

        // Ten edited versions fill the shelf: v0 plus v1 to v10.
        for (var i = 0; i < 10; i++)
        {
            var (version, _) = await studioService.SaveVersionAsync(Context, app.Id, Design());
            Assert.Equal(i + 1, version.VersionNo);
        }
        var full = await studioService.ListVersionsAsync(Context, app.Id);
        Assert.Equal(11, full.Count);

        // The 11th edited version rotates: v1 goes, v11 arrives.
        var (eleventh, _) = await studioService.SaveVersionAsync(Context, app.Id, Design());
        Assert.Equal(11, eleventh.VersionNo);

        var versions = await studioService.ListVersionsAsync(Context, app.Id);
        Assert.Equal(11, versions.Count);
        Assert.Contains(versions, v => v.VersionNo == 0 && v.IsProtected);
        Assert.DoesNotContain(versions, v => v.VersionNo == 1);
        Assert.Equal(
            new[] { 0, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 },
            versions.Select(v => v.VersionNo).OrderBy(n => n));
    }

    [Fact]
    public async Task Publish_FirstPublishOfV0_IsAllowed_V11IsRefused()
    {
        var (app, _, _) = await studioService.CreateAppAsync(Context, "Till", "Till", Design());

        // The first publish publishes version 0 — the same as the
        // Store's install, which makes its version 0 live.
        var job = await studioService.PublishAsync(Context, app.Id, 0);
        Assert.Equal(0, job.VersionNo);
        Assert.Equal("queued", job.Status);

        // A version that was never saved cannot publish.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            studioService.PublishAsync(Context, app.Id, 11));
    }

    private async Task CreateTenantUserAsync(NpgsqlConnection admin, Guid tenant, Guid user, string email, string tenantName)
    {
        await using (var insertTenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2) ON CONFLICT (id) DO NOTHING", admin))
        {
            insertTenant.Parameters.AddWithValue(tenant);
            insertTenant.Parameters.AddWithValue(tenantName);
            await insertTenant.ExecuteNonQueryAsync();
        }

        await using (var userCommand = new NpgsqlCommand(
            "INSERT INTO users (tenant_id, id, email, password_hash, status) VALUES ($1, $2, $3, $4, 'active')",
            admin))
        {
            userCommand.Parameters.AddWithValue(tenant);
            userCommand.Parameters.AddWithValue(user);
            userCommand.Parameters.AddWithValue(email);
            userCommand.Parameters.AddWithValue(PasswordHasher.Hash("correct-password-1"));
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
        throw new DirectoryNotFoundException("Could not find db/migrations.");
    }
}
