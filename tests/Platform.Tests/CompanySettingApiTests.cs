using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Platform.Infrastructure;
using Platform.Modules.Identity;

namespace Platform.Tests;

/// <summary>
/// Module 6 over real HTTP through the Platform API: Company Setting
/// read and update, the @tenant fields list, the 400 for changing
/// tenant_id, the 401 without a token, and the 409 when the tenant
/// object is deleted through the Object Manager. Needs PostgreSQL
/// running, as in LoginApiTests.
/// </summary>
public sealed class CompanySettingApiTests : IClassFixture<WebApplicationFactory<Program>>, IAsyncLifetime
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
    private string token = "";

    public CompanySettingApiTests(WebApplicationFactory<Program> factory)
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
            GRANT USAGE, SELECT ON SEQUENCE metadata_field_seq TO museengine_test_app;
            GRANT SELECT, UPDATE ON tenants TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        await CreateUserAsync(admin, userId, "company-api@example.com");
        token = await LoginAsync("company-api@example.com");
    }

    public async Task DisposeAsync()
    {
        await using var admin = await OpenAdminConnectionAsync();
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
        delete.Parameters.AddWithValue(tenantId);
        await delete.ExecuteNonQueryAsync();
    }

    private async Task CreateUserAsync(NpgsqlConnection admin, Guid id, string email)
    {
        await using (var tenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2) ON CONFLICT (id) DO NOTHING", admin))
        {
            tenant.Parameters.AddWithValue(tenantId);
            tenant.Parameters.AddWithValue("Company API Test Tenant");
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

    private async Task<string> LoginAsync(string email)
    {
        using var step2 = await client.PostAsJsonAsync("/api/login/step2", new { email, password = "correct-password-1" });
        Assert.Equal(HttpStatusCode.OK, step2.StatusCode);
        var body = await step2.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        Assert.True(body!.TryGetValue("token", out var tokenValue));
        return tokenValue!.ToString()!;
    }

    private HttpRequestMessage Authenticated(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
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

    [Fact]
    public async Task GetCompanySetting_WithoutToken_Is401()
    {
        using var response = await client.GetAsync("/api/company-setting");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GetCompanySetting_ReturnsTenantBasicsAndFields()
    {
        using var response = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/company-setting"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"tenantId\"", body);
        Assert.Contains("Company API Test Tenant", body);
        Assert.Contains("\"taxNumber\"", body);
        Assert.Contains("@tenant.tax_number", body);
        Assert.Contains("@tenant.name", body);
        Assert.Contains("\"tenant_id\"", body);
    }

    [Fact]
    public async Task PutCompanySetting_UpdatesTaxNumber()
    {
        var update = Authenticated(HttpMethod.Put, "/api/company-setting");
        update.Content = JsonContent.Create(new { tax_number = "GB999888777" });
        using var response = await client.SendAsync(update);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("GB999888777", body);

        using var again = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/company-setting"));
        var againBody = await again.Content.ReadAsStringAsync();
        Assert.Contains("GB999888777", againBody);
    }

    [Fact]
    public async Task PutCompanySetting_ChangingTenantId_Is400()
    {
        var update = Authenticated(HttpMethod.Put, "/api/company-setting");
        update.Content = JsonContent.Create(new { tenant_id = Guid.NewGuid().ToString() });
        using var response = await client.SendAsync(update);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PutCompanySetting_UnknownField_Is400()
    {
        var update = Authenticated(HttpMethod.Put, "/api/company-setting");
        update.Content = JsonContent.Create(new { no_such_field = "x" });
        using var response = await client.SendAsync(update);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task GetCompanySettingFields_ListsAtPaths()
    {
        using var response = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/company-setting/fields"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("@tenant.name", body);
        Assert.Contains("@tenant.tenant_id", body);
        Assert.Contains("@tenant.tax_number", body);
    }

    [Fact]
    public async Task DeleteTenantObject_ThroughObjectManager_Is409()
    {
        // Read first, so the tenant object exists.
        using var get = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/company-setting"));
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);

        using var response = await client.SendAsync(Authenticated(HttpMethod.Delete, "/api/objects/tenant"));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }
}
