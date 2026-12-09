using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Platform.Infrastructure;
using Platform.Modules.Identity;

namespace Platform.Tests;

/// <summary>
/// Superadmin over real HTTP through the Platform API: the one-time
/// bootstrap, tenant creation with auto-created tenant superadmin,
/// the 403 for any non-platform user, the temporary password that
/// must be changed before login, password reset by the platform
/// superadmin, and soft delete. Needs PostgreSQL running, as in
/// SecurityApiTests. The RLS checks run as the limited
/// museengine_test_app role, never as a superuser.
/// </summary>
public sealed class SuperadminApiTests : IClassFixture<WebApplicationFactory<Program>>, IAsyncLifetime
{
    private const string AppRole = "museengine_test_app";
    private const string AppRolePassword = "museengine_test_app";
    private const string TestSigningKey = "test-signing-key-that-is-long-enough-123456";
    private const string SupportEmail = "support@unesolutions.co.uk";
    private const string NewSupportPassword = "support-new-password-1";
    private const string NewTenantPassword = "tenant-new-password-1";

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
    private readonly List<Guid> createdTenantIds = [];
    private Guid platformTenantId;
    private string platformToken = "";
    private string bootstrapTemporaryPassword = "";

    public SuperadminApiTests(WebApplicationFactory<Program> factory)
    {
        Environment.SetEnvironmentVariable("DATABASE_URL", AppConnectionString);
        Environment.SetEnvironmentVariable("MUSEENGINE_TOKEN_SIGNING_KEY", TestSigningKey);
        Environment.SetEnvironmentVariable("MUSEENGINE_KEY_VAULT_KEY", "test-key-vault-key-that-is-long-enough-123456");
        // Bootstrap is off by default: enable it for this test class,
        // which bootstraps once per test in InitializeAsync.
        Environment.SetEnvironmentVariable("MUSEENGINE_ALLOW_PLATFORM_BOOTSTRAP", "true");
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
            GRANT SELECT, INSERT, UPDATE ON apps TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON app_settings TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON app_versions TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE ON app_publications TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        await using var directoryGrant = new NpgsqlCommand(
            "GRANT SELECT, INSERT ON user_directory TO museengine_test_app", admin);
        await directoryGrant.ExecuteNonQueryAsync();

        // One-time platform setup, then the support user changes the
        // temporary password and signs in as the platform superadmin.
        using var bootstrap = await client.PostAsync("/api/admin/bootstrap", null);
        Assert.Equal(HttpStatusCode.Created, bootstrap.StatusCode);
        var bootstrapBody = await bootstrap.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        platformTenantId = Guid.Parse(bootstrapBody!["tenantId"]!.ToString()!);
        bootstrapTemporaryPassword = bootstrapBody!["temporaryPassword"]!.ToString()!;
        createdTenantIds.Add(platformTenantId);

        using var change = await client.PostAsJsonAsync("/api/login/change-password",
            new { email = SupportEmail, currentPassword = bootstrapTemporaryPassword, newPassword = NewSupportPassword });
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);

        platformToken = await LoginAsync(SupportEmail, NewSupportPassword);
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

    [Fact]
    public async Task Bootstrap_SecondCall_IsConflict()
    {
        using var response = await client.PostAsync("/api/admin/bootstrap", null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Bootstrap_DisabledByDefault_Returns403()
    {
        // Bootstrap is off unless MUSEENGINE_ALLOW_PLATFORM_BOOTSTRAP
        // is "true": with the flag off, the endpoint refuses before
        // it even looks at whether a platform superadmin exists.
        try
        {
            Environment.SetEnvironmentVariable("MUSEENGINE_ALLOW_PLATFORM_BOOTSTRAP", "false");
            using var response = await client.PostAsync("/api/admin/bootstrap", null);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUSEENGINE_ALLOW_PLATFORM_BOOTSTRAP", "true");
        }
    }

    [Fact]
    public async Task Bootstrap_OldDefaultPassword_DoesNotWork()
    {
        // "temp1234" was the old shared default temporary password.
        // It must never sign anyone in.
        using var refused = await client.PostAsJsonAsync("/api/login/step2",
            new { email = SupportEmail, password = "temp1234" });
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.DoesNotContain("Password change required", await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ListTenants_PlatformAdmin_SeesPlatformTenant()
    {
        using var response = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/admin/tenants", platformToken));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("UNESolutions", body);
        Assert.Contains(platformTenantId.ToString(), body);
    }

    [Fact]
    public async Task ListTenants_WithoutToken_IsUnauthorized()
    {
        using var response = await client.GetAsync("/api/admin/tenants");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task CreateTenant_MetaTechnologies_AutoCreatesSuperadmin()
    {
        var created = await CreateTenantAsync("Meta Technologies", null);
        Assert.Equal("meta", created.Slug);
        Assert.Equal("meta@unesolutions.co.uk", created.PlatformEmail);
        Assert.Equal("superadmin@meta", created.SuperadminEmail);
        // A fresh random temporary password: 16 letters and digits,
        // never the old shared default.
        Assert.Equal(16, created.TemporaryPassword.Length);
        Assert.All(created.TemporaryPassword, c => Assert.True(char.IsLetterOrDigit(c)));
        Assert.NotEqual("temp1234", created.TemporaryPassword);

        using var detail = await client.SendAsync(Authenticated(HttpMethod.Get, $"/api/admin/tenants/{created.Id}", platformToken));
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var body = await detail.Content.ReadAsStringAsync();
        Assert.Contains("superadmin@meta", body);
    }

    [Fact]
    public async Task TenantSuperadmin_MustChangeTemporaryPassword_ThenSeesOnlyOwnTenant()
    {
        var created = await CreateTenantAsync("Northwind Traders", null);

        // The temporary password does not sign in.
        using var refused = await client.PostAsJsonAsync("/api/login/step2",
            new { email = "superadmin@northwind", password = created.TemporaryPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Contains("Password change required", await refused.Content.ReadAsStringAsync());

        // Change it, then sign in.
        using var change = await client.PostAsJsonAsync("/api/login/change-password",
            new { email = "superadmin@northwind", currentPassword = created.TemporaryPassword, newPassword = NewTenantPassword });
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        var tenantToken = await LoginAsync("superadmin@northwind", NewTenantPassword);

        using var me = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/me", tenantToken));
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.Contains(created.Id.ToString(), await me.Content.ReadAsStringAsync());

        // The tenant superadmin can never list tenants: two hats.
        using var denied = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/admin/tenants", tenantToken));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task TenantSuperadmin_CannotCreateTenants()
    {
        var created = await CreateTenantAsync("Blue River Ltd", null);
        var tenantToken = await SignInTenantSuperadminAsync("superadmin@blue", created.TemporaryPassword);

        var request = Authenticated(HttpMethod.Post, "/api/admin/tenants", tenantToken);
        request.Content = JsonContent.Create(new { name = "Another Ltd" });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        _ = created;
    }

    [Fact]
    public async Task CreateTenant_DuplicateFirstWord_GetsNumber()
    {
        var first = await CreateTenantAsync("Quantum Foods", null);
        var second = await CreateTenantAsync("Quantum Retail", null);
        Assert.Equal("quantum", first.Slug);
        Assert.Equal("quantum2", second.Slug);
        Assert.Equal("superadmin@quantum2", second.SuperadminEmail);
    }

    [Fact]
    public async Task CreateTenant_WithAdminEmail_UsesItAsSuperadmin()
    {
        var created = await CreateTenantAsync("Acme Ltd", "acme@unesolutions.co.uk");
        Assert.Equal("acme@unesolutions.co.uk", created.SuperadminEmail);
    }

    [Fact]
    public async Task ResetPassword_ByPlatformAdmin_RestoresTemporaryPassword()
    {
        var created = await CreateTenantAsync("Harbor Lights", null);
        await SignInTenantSuperadminAsync("superadmin@harbor", created.TemporaryPassword);

        var request = Authenticated(HttpMethod.Post, $"/api/admin/tenants/{created.Id}/superadmin/reset-password", platformToken);
        request.Content = JsonContent.Create(new { });
        using var reset = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        var resetBody = await reset.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        var resetTemporaryPassword = resetBody!["temporaryPassword"]!.ToString()!;
        // A fresh random temporary password, not the one the user was
        // created with and never the old shared default.
        Assert.Equal(16, resetTemporaryPassword.Length);
        Assert.All(resetTemporaryPassword, c => Assert.True(char.IsLetterOrDigit(c)));
        Assert.NotEqual("temp1234", resetTemporaryPassword);
        Assert.NotEqual(created.TemporaryPassword, resetTemporaryPassword);

        // The old password no longer works; the temporary one does,
        // but only as far as "change your password".
        using var oldLogin = await client.PostAsJsonAsync("/api/login/step2",
            new { email = "superadmin@harbor", password = NewTenantPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);
        using var tempLogin = await client.PostAsJsonAsync("/api/login/step2",
            new { email = "superadmin@harbor", password = resetTemporaryPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, tempLogin.StatusCode);
        Assert.Contains("Password change required", await tempLogin.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DeleteTenant_DisablesLogin_AndPlatformTenantCannotBeDeleted()
    {
        var created = await CreateTenantAsync("Delete Me Ltd", null);

        using var deleted = await client.SendAsync(Authenticated(HttpMethod.Delete, $"/api/admin/tenants/{created.Id}", platformToken));
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        using var login = await client.PostAsJsonAsync("/api/login/step2",
            new { email = "superadmin@delete", password = created.TemporaryPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        Assert.DoesNotContain("Password change required", await login.Content.ReadAsStringAsync());

        using var platformDelete = await client.SendAsync(Authenticated(HttpMethod.Delete, $"/api/admin/tenants/{platformTenantId}", platformToken));
        Assert.Equal(HttpStatusCode.BadRequest, platformDelete.StatusCode);
    }

    [Fact]
    public async Task ChangePassword_WrongCurrent_IsUnauthorized()
    {
        using var response = await client.PostAsJsonAsync("/api/login/change-password",
            new { email = SupportEmail, currentPassword = "wrong-current-1", newPassword = "another-password-1" });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GetTenant_UnknownId_IsNotFound()
    {
        using var response = await client.SendAsync(Authenticated(HttpMethod.Get, $"/api/admin/tenants/{Guid.NewGuid()}", platformToken));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private async Task<(Guid Id, string Slug, string PlatformEmail, string SuperadminEmail, string TemporaryPassword)> CreateTenantAsync(
        string name, string? adminEmail)
    {
        var request = Authenticated(HttpMethod.Post, "/api/admin/tenants", platformToken);
        request.Content = JsonContent.Create(new { name, adminEmail });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        var id = Guid.Parse(body!["id"]!.ToString()!);
        createdTenantIds.Add(id);
        return (
            id,
            body["slug"]!.ToString()!,
            body["platformEmail"]!.ToString()!,
            body["superadminEmail"]!.ToString()!,
            body["temporaryPassword"]!.ToString()!);
    }

    private async Task<string> SignInTenantSuperadminAsync(string email, string temporaryPassword)
    {
        using var change = await client.PostAsJsonAsync("/api/login/change-password",
            new { email, currentPassword = temporaryPassword, newPassword = NewTenantPassword });
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        return await LoginAsync(email, NewTenantPassword);
    }

    private async Task<string> LoginAsync(string email, string password)
    {
        using var step2 = await client.PostAsJsonAsync("/api/login/step2", new { email, password });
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
