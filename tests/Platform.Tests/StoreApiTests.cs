using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Platform.Infrastructure;
using Platform.Modules.Identity;

namespace Platform.Tests;

/// <summary>
/// Module 5 over real HTTP through the Platform API: publish a
/// package, list it, install it from another tenant, save and delete
/// app versions, and the 401 / 404 / 409 cases. Needs PostgreSQL
/// running, as in LoginApiTests.
/// </summary>
public sealed class StoreApiTests : IClassFixture<WebApplicationFactory<Program>>, IAsyncLifetime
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
    private Guid otherTenantId;
    private Guid otherUserId;
    private string token = "";
    private string otherToken = "";

    public StoreApiTests(WebApplicationFactory<Program> factory)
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
        await CreateUserAsync(admin, tenantId, userId, "store-api@example.com", isTenantSuperadmin: true);
        await CreateUserAsync(admin, otherTenantId, otherUserId, "store-api-other@example.com", isTenantSuperadmin: true);
        token = await LoginAsync("store-api@example.com");
        otherToken = await LoginAsync("store-api-other@example.com");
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
    public async Task NoToken_Returns401()
    {
        using var response = await client.GetAsync("/api/store/packages");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Publish_Install_Versions_ThroughApi()
    {
        // Tenant A publishes.
        var publish = Authenticated(HttpMethod.Post, "/api/store/packages", token);
        publish.Content = JsonContent.Create(new
        {
            name = "orders_app",
            label = "Orders",
            description = "Orders app",
            definition = StoreDbTests.SampleDefinition(),
        });
        using var published = await client.SendAsync(publish);
        Assert.Equal(HttpStatusCode.Created, published.StatusCode);
        var publishedBody = await published.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        var packageId = publishedBody!["packageId"]!.ToString()!;

        // Tenant B sees it listed and installs it.
        var list = Authenticated(HttpMethod.Get, "/api/store/packages", otherToken);
        using var listed = await client.SendAsync(list);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var listedBody = await listed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, listedBody.GetArrayLength());

        var install = Authenticated(HttpMethod.Post, $"/api/store/packages/{packageId}/install", otherToken);
        install.Content = JsonContent.Create(new { });
        using var installed = await client.SendAsync(install);
        Assert.Equal(HttpStatusCode.OK, installed.StatusCode);
        var installedBody = await installed.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        Assert.True(((JsonElement)installedBody!["isNewApp"]).GetBoolean());
        var appId = ((JsonElement)installedBody!["app"]).GetProperty("id").GetString()!;

        // Tenant B's apps list has the installed app; tenant A has none.
        var myApps = Authenticated(HttpMethod.Get, "/api/store/apps", otherToken);
        using var myAppsResponse = await client.SendAsync(myApps);
        Assert.Equal(HttpStatusCode.OK, myAppsResponse.StatusCode);
        var myAppsBody = await myAppsResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, myAppsBody.GetArrayLength());

        var publisherApps = Authenticated(HttpMethod.Get, "/api/store/apps", token);
        using var publisherAppsResponse = await client.SendAsync(publisherApps);
        var publisherAppsBody = await publisherAppsResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, publisherAppsBody.GetArrayLength());

        // Version 0 is protected: deleting it is a 409.
        var deleteV0 = Authenticated(HttpMethod.Delete, $"/api/store/apps/{appId}/versions/0", otherToken);
        using var deleteV0Response = await client.SendAsync(deleteV0);
        Assert.Equal(HttpStatusCode.Conflict, deleteV0Response.StatusCode);

        // Saving an edited version works, and the new version shows up.
        var save = Authenticated(HttpMethod.Post, $"/api/store/apps/{appId}/versions", otherToken);
        save.Content = JsonContent.Create(new
        {
            definition = JsonDocument.Parse("""{"label": "Orders edited", "landingPage": "Orders"}""").RootElement,
        });
        using var saved = await client.SendAsync(save);
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);

        var versions = Authenticated(HttpMethod.Get, $"/api/store/apps/{appId}/versions", otherToken);
        using var versionsResponse = await client.SendAsync(versions);
        var versionsBody = await versionsResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, versionsBody.GetArrayLength());
    }

    [Fact]
    public async Task Install_UnknownPackage_Returns404()
    {
        var install = Authenticated(HttpMethod.Post, $"/api/store/packages/{Guid.NewGuid()}/install", otherToken);
        install.Content = JsonContent.Create(new { });
        using var response = await client.SendAsync(install);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Publish_BadDefinition_Returns400()
    {
        var publish = Authenticated(HttpMethod.Post, "/api/store/packages", token);
        publish.Content = JsonContent.Create(new
        {
            name = "bad_app",
            label = "Bad",
            description = "",
            definition = JsonDocument.Parse("""{"landingPage": "Orders"}""").RootElement,
        });
        using var response = await client.SendAsync(publish);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private async Task CreateUserAsync(NpgsqlConnection admin, Guid tenant, Guid id, string email, bool isTenantSuperadmin = false)
    {
        await using (var insertTenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2) ON CONFLICT (id) DO NOTHING", admin))
        {
            insertTenant.Parameters.AddWithValue(tenant);
            insertTenant.Parameters.AddWithValue("Store API Test Tenant");
            await insertTenant.ExecuteNonQueryAsync();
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
        Assert.True(body!.TryGetValue("token", out var tokenValue));
        return tokenValue!.ToString()!;
    }

    private HttpRequestMessage Authenticated(HttpMethod method, string url, string bearerToken)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        return request;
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
