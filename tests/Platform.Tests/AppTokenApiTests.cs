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
/// The per-app token over real HTTP through the Platform API: issue
/// (POST /api/apps/{slug}/token), the 401 without a platform token,
/// the 404 for an unknown slug or another tenant's app, the app token
/// working on the data endpoint past the platform token's 4 hours in
/// spirit (24-hour lifetime), the wrong-slug refusal, and the batch
/// resolve shape. Needs PostgreSQL running, as in LoginApiTests.
/// </summary>
public sealed class AppTokenApiTests : IClassFixture<WebApplicationFactory<Program>>, IAsyncLifetime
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

    public AppTokenApiTests(WebApplicationFactory<Program> factory)
    {
        Environment.SetEnvironmentVariable("DATABASE_URL", AppConnectionString);
        Environment.SetEnvironmentVariable("MUSEENGINE_TOKEN_SIGNING_KEY", TestSigningKey);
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
            GRANT SELECT, INSERT, UPDATE, DELETE ON apps TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON app_versions TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON app_settings TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON app_publications TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON studio_publish_jobs TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON studio_app_custom_permissions TO museengine_test_app;
            GRANT USAGE, SELECT ON SEQUENCE metadata_field_seq TO museengine_test_app;
            GRANT SELECT, UPDATE ON tenants TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        otherTenantId = Guid.NewGuid();
        otherUserId = Guid.NewGuid();
        await CreateUserAsync(admin, tenantId, userId, "apptoken-user@example.com", "App Token Test Tenant");
        await CreateUserAsync(admin, otherTenantId, otherUserId, "apptoken-other@example.com", "App Token Other Tenant");
        token = await LoginAsync("apptoken-user@example.com");
        otherToken = await LoginAsync("apptoken-other@example.com");
    }

    public async Task DisposeAsync()
    {
        await using var admin = await OpenAdminConnectionAsync();
        foreach (var tenant in new[] { tenantId, otherTenantId })
        {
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
            delete.Parameters.AddWithValue(tenant);
            await delete.ExecuteNonQueryAsync();
        }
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

    /// <summary>Creates an app through the Studio API and sets its token lifetime. Returns its slug.</summary>
    private async Task<string> CreateAppAsync(string platformToken, string name, int lifetimeHours)
    {
        using var create = await client.SendAsync(Authenticated(HttpMethod.Post, "/api/studio/apps", platformToken, new
        {
            name,
            design = Design(),
        }));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        var appId = created.RootElement.GetProperty("app").GetProperty("id").GetGuid();
        var slug = created.RootElement.GetProperty("app").GetProperty("slug").GetString()!;

        using var lifetime = await client.SendAsync(Authenticated(HttpMethod.Put, $"/api/studio/apps/{appId}/token-lifetime", platformToken, new
        {
            hours = lifetimeHours,
        }));
        Assert.Equal(HttpStatusCode.OK, lifetime.StatusCode);
        return slug;
    }

    [Fact]
    public async Task Token_WithoutPlatformToken_Is401()
    {
        using var response = await client.PostAsync("/api/apps/till/token", null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Token_UnknownSlug_Is404()
    {
        using var response = await client.SendAsync(Authenticated(HttpMethod.Post, "/api/apps/no-such-app/token", token));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Token_OtherTenantsApp_Is404()
    {
        var otherSlug = await CreateAppAsync(otherToken, "Other", 4);

        // The slug exists — in another tenant. It is answered exactly
        // like an unknown slug, so slugs cannot be probed.
        using var response = await client.SendAsync(Authenticated(HttpMethod.Post, $"/api/apps/{otherSlug}/token", token));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Token_ReturnsAppToken_WithConfiguredLifetime()
    {
        var slug = await CreateAppAsync(token, "Till", 24);

        using var response = await client.SendAsync(Authenticated(HttpMethod.Post, $"/api/apps/{slug}/token", token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(slug, body.RootElement.GetProperty("slug").GetString());

        var appToken = body.RootElement.GetProperty("token").GetString()!;
        var expiresAt = body.RootElement.GetProperty("expiresAtUtc").GetDateTimeOffset();
        Assert.InRange(expiresAt - DateTimeOffset.UtcNow, TimeSpan.FromHours(23), TimeSpan.FromHours(24).Add(TimeSpan.FromMinutes(5)));

        // The token really is an app token for this app, not a
        // platform token in disguise.
        var tokens = new PlatformTokenService(System.Text.Encoding.UTF8.GetBytes(TestSigningKey));
        var claims = tokens.ValidateAppToken(appToken);
        Assert.NotNull(claims);
        Assert.Equal(slug, claims!.AppSlug);
        Assert.Equal(tenantId, claims.TenantId);
        Assert.Null(tokens.ValidateAppToken(
            new PlatformTokenService(System.Text.Encoding.UTF8.GetBytes(TestSigningKey))
                .Issue(tenantId, userId, TenantContext.PlatformAudience, IPlatformTokenService.PlatformTokenLifetime)));
    }

    [Fact]
    public async Task Resolve_WithAppToken_Works_AndWrongSlug_Is401()
    {
        var slug = await CreateAppAsync(token, "Till", 24);
        using var appTokenResponse = await client.SendAsync(Authenticated(HttpMethod.Post, $"/api/apps/{slug}/token", token));
        var appToken = JsonDocument.Parse(await appTokenResponse.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;

        // The tenant record must exist before @tenant can be read.
        using var company = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/company-setting", token));
        Assert.Equal(HttpStatusCode.OK, company.StatusCode);

        using var ok = await client.SendAsync(Authenticated(HttpMethod.Post, "/api/studio/resolve", appToken, new
        {
            path = "@tenant.name",
            appSlug = slug,
        }));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var body = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
        Assert.Equal("App Token Test Tenant", body.RootElement.GetProperty("value").GetString());

        // The same token, claiming to be another app, is refused.
        using var wrong = await client.SendAsync(Authenticated(HttpMethod.Post, "/api/studio/resolve", appToken, new
        {
            path = "@tenant.name",
            appSlug = "some-other-app",
        }));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
    }

    [Fact]
    public async Task Resolve_Batch_ReturnsOneValuePerPath()
    {
        using var company = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/company-setting", token));
        Assert.Equal(HttpStatusCode.OK, company.StatusCode);

        using var response = await client.SendAsync(Authenticated(HttpMethod.Post, "/api/studio/resolve", token, new
        {
            paths = new[] { "@tenant.name", "@tenant.tax_number" },
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var values = body.RootElement.GetProperty("values");
        Assert.Equal("App Token Test Tenant", values.GetProperty("@tenant.name").GetProperty("value").GetString());
        Assert.True(values.TryGetProperty("@tenant.tax_number", out _));
        Assert.Equal("@tenant.tax_number", values.GetProperty("@tenant.tax_number").GetProperty("path").GetString());
    }

    [Fact]
    public async Task Resolve_SinglePath_ShapeIsUnchanged()
    {
        using var company = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/company-setting", token));
        Assert.Equal(HttpStatusCode.OK, company.StatusCode);

        using var response = await client.SendAsync(Authenticated(HttpMethod.Post, "/api/studio/resolve", token, new
        {
            path = "@tenant.name",
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("@tenant.name", body.RootElement.GetProperty("path").GetString());
        Assert.Equal("App Token Test Tenant", body.RootElement.GetProperty("value").GetString());
    }

    private async Task CreateUserAsync(NpgsqlConnection admin, Guid tenant, Guid user, string email, string tenantName)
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

    private async Task<string> LoginAsync(string email)
    {
        using var step2 = await client.PostAsJsonAsync("/api/login/step2", new { email, password = "correct-password-1" });
        Assert.Equal(HttpStatusCode.OK, step2.StatusCode);
        var body = await step2.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        Assert.True(body!.TryGetValue("token", out var tokenValue));
        return tokenValue!.ToString()!;
    }

    private static HttpRequestMessage Authenticated(HttpMethod method, string url, string bearerToken, object? json = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        if (json is not null)
        {
            request.Content = JsonContent.Create(json);
        }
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
