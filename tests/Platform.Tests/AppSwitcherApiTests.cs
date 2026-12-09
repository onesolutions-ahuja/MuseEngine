using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Platform.Infrastructure;
using Platform.Modules.AppSwitcher;
using Platform.Modules.Identity;

namespace Platform.Tests;

/// <summary>
/// Module 7 over real HTTP through the Platform API: the app list,
/// the landing-app decision (landing app vs setup page fallback),
/// launch, the User Management set-landing-app call, and the 401
/// for calls with no token. Needs PostgreSQL running, as in
/// LoginApiTests.
/// </summary>
public sealed class AppSwitcherApiTests : IClassFixture<WebApplicationFactory<Program>>, IAsyncLifetime
{
    private const string AppRole = "museengine_test_app";
    private const string AppRolePassword = "museengine_test_app";
    private const string TestSigningKey = "test-signing-key-that-is-long-enough-123456";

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

    private readonly WebApplicationFactory<Program> factory;
    private readonly HttpClient client;
    private Guid tenantId;
    private Guid userId;
    private Guid otherUserId;
    private Guid otherTenantId;
    private Guid appId;
    private Guid otherTenantAppId;
    private string token = "";
    private string otherToken = "";

    public AppSwitcherApiTests(WebApplicationFactory<Program> factory)
    {
        Environment.SetEnvironmentVariable("DATABASE_URL", AppConnectionString);
        Environment.SetEnvironmentVariable("MUSEENGINE_TOKEN_SIGNING_KEY", TestSigningKey);
        Environment.SetEnvironmentVariable("MUSEENGINE_KEY_VAULT_KEY", "test-key-vault-key-that-is-long-enough-123456");
        this.factory = factory;
        client = factory.CreateClient();
    }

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
        // The first user is the tenant superadmin, so the first-admin
        // bootstrap applies to them; the second user is ordinary.
        await CreateUserAsync(admin, tenantId, userId, "switcher-api@example.com", isTenantSuperadmin: true);
        await CreateUserAsync(admin, tenantId, otherUserId, "switcher-api-other@example.com");

        token = await LoginAsync("switcher-api@example.com");
        otherToken = await LoginAsync("switcher-api-other@example.com");

        // One published app in this tenant, and one in a second
        // tenant, seeded through the switcher service itself.
        var switcher = factory.Services.GetRequiredService<IAppSwitcherService>();
        var context = new TenantContext(tenantId, userId, TenantContext.PlatformAudience);
        appId = await switcher.RegisterPublishedAppAsync(context, "orders", "Orders", "Take orders", "own", "Orders", 14400);
        await switcher.PublishAppVersionAsync(context, appId, 0, isProtected: true, "{}", "");

        otherTenantId = Guid.NewGuid();
        await using (var tenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2)", admin))
        {
            tenant.Parameters.AddWithValue(otherTenantId);
            tenant.Parameters.AddWithValue("Other Tenant");
            await tenant.ExecuteNonQueryAsync();
        }
        var otherContext = new TenantContext(otherTenantId, Guid.NewGuid(), TenantContext.PlatformAudience);
        otherTenantAppId = await switcher.RegisterPublishedAppAsync(otherContext, "secret", "Secret", "", "own", "", 14400);
        await switcher.PublishAppVersionAsync(otherContext, otherTenantAppId, 0, isProtected: true, "{}", "");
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

        await using var deleteOther = new NpgsqlCommand(
            """
            DELETE FROM app_publications WHERE tenant_id = $1;
            DELETE FROM app_versions WHERE tenant_id = $1;
            DELETE FROM app_settings WHERE tenant_id = $1;
            DELETE FROM apps WHERE tenant_id = $1;
            DELETE FROM audit_log WHERE tenant_id = $1;
            DELETE FROM tenants WHERE id = $1;
            """,
            admin);
        deleteOther.Parameters.AddWithValue(otherTenantId);
        await deleteOther.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task ListApps_WithoutToken_IsUnauthorized()
    {
        using var response = await client.GetAsync("/api/apps");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ListApps_ReturnsPublishedApp()
    {
        using var response = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/apps", token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"slug\":\"orders\"", body);
        Assert.Contains("\"url\":\"/apps/orders\"", body);
        Assert.DoesNotContain("secret", body);
    }

    [Fact]
    public async Task LandingApp_NoneSet_FallsBackToSetup()
    {
        using var response = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/apps/landing", token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"landingApp\":null", body);
        Assert.Contains("\"fallback\":\"setup\"", body);
        Assert.Contains("\"setupUrl\":\"/setup\"", body);
    }

    [Fact]
    public async Task LandingApp_SetByAdmin_ReturnsApp()
    {
        // Bootstrap is open for the tenant superadmin (nobody holds
        // manage_users yet), so they may set another user's landing app.
        var put = Authenticated(HttpMethod.Put, $"/api/security/users/{otherUserId}/landing-app", token);
        put.Content = JsonContent.Create(new { landingAppId = appId });
        using var saved = await client.SendAsync(put);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        using var landing = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/apps/landing", otherToken));
        var body = await landing.Content.ReadAsStringAsync();
        Assert.Contains(appId.ToString(), body);
        Assert.Contains("\"url\":\"/apps/orders\"", body);
    }

    [Fact]
    public async Task SetLandingApp_NonAdminAfterBootstrap_IsForbidden()
    {
        // Close the bootstrap: give the first user manage_users.
        var createSet = Authenticated(HttpMethod.Post, "/api/security/permission-sets", token);
        createSet.Content = JsonContent.Create(new { name = "Admin Profile", description = "", isBaseProfile = true });
        using var created = await client.SendAsync(createSet);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdBody = await created.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        var setId = createdBody!["id"]!.ToString()!;

        var grant = Authenticated(HttpMethod.Put, $"/api/security/permission-sets/{setId}/system/manage_users", token);
        grant.Content = JsonContent.Create(new { granted = true });
        using var granted = await client.SendAsync(grant);
        Assert.Equal(HttpStatusCode.OK, granted.StatusCode);

        var assign = Authenticated(HttpMethod.Post, $"/api/security/permission-sets/{setId}/assign", token);
        assign.Content = JsonContent.Create(new { userId });
        using var assigned = await client.SendAsync(assign);
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);

        // The second user has no manage_users: setting a landing app
        // for someone else is refused with 403.
        var put = Authenticated(HttpMethod.Put, $"/api/security/users/{userId}/landing-app", otherToken);
        put.Content = JsonContent.Create(new { landingAppId = appId });
        using var denied = await client.SendAsync(put);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Launch_OtherTenantsApp_IsNotFound()
    {
        using var response = await client.SendAsync(Authenticated(HttpMethod.Get, $"/api/apps/{otherTenantAppId}/launch", token));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Launch_UnknownApp_IsNotFound()
    {
        using var response = await client.SendAsync(Authenticated(HttpMethod.Get, $"/api/apps/{Guid.NewGuid()}/launch", token));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Launch_PublishedApp_ReturnsUrl()
    {
        using var response = await client.SendAsync(Authenticated(HttpMethod.Get, $"/api/apps/{appId}/launch", token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"url\":\"/apps/orders\"", body);
        Assert.Contains("\"landingPage\":\"Orders\"", body);
    }

    private async Task CreateUserAsync(NpgsqlConnection admin, Guid tenant, Guid id, string email, bool isTenantSuperadmin = false)
    {
        await using (var tenantRow = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2) ON CONFLICT (id) DO NOTHING", admin))
        {
            tenantRow.Parameters.AddWithValue(tenant);
            tenantRow.Parameters.AddWithValue("Switcher API Test Tenant");
            await tenantRow.ExecuteNonQueryAsync();
        }

        await using (var user = new NpgsqlCommand(
            "INSERT INTO users (tenant_id, id, email, password_hash, status, is_tenant_superadmin) VALUES ($1, $2, $3, $4, 'active', $5)",
            admin))
        {
            user.Parameters.AddWithValue(tenant);
            user.Parameters.AddWithValue(id);
            user.Parameters.AddWithValue(email);
            user.Parameters.AddWithValue(PasswordHasher.Hash("correct-password-1"));
            user.Parameters.AddWithValue(isTenantSuperadmin);
            await user.ExecuteNonQueryAsync();
        }

        await using (var directory = new NpgsqlCommand(
            "INSERT INTO user_directory (email, tenant_id, user_id) VALUES ($1, $2, $3)", admin))
        {
            directory.Parameters.AddWithValue(email);
            directory.Parameters.AddWithValue(tenant);
            directory.Parameters.AddWithValue(id);
            await directory.ExecuteNonQueryAsync();
        }
    }

    private async Task<string> LoginAsync(string email)
    {
        using var step2 = await client.PostAsJsonAsync("/api/login/step2", new { email, password = "correct-password-1" });
        Assert.Equal(HttpStatusCode.OK, step2.StatusCode);
        var body = await step2.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        Assert.True(body!.TryGetValue("token", out var token));
        return token!.ToString()!;
    }

    private HttpRequestMessage Authenticated(HttpMethod method, string url, string bearer)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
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
