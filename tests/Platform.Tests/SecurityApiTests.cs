using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Platform.Infrastructure;
using Platform.Modules.Identity;

namespace Platform.Tests;

/// <summary>
/// Module 4 over real HTTP through the Platform API: the single
/// /api/security/me/permissions call, the first-admin bootstrap rule
/// (while nobody holds manage_users, only the tenant superadmin may
/// create the first permission set; afterwards only manage_users
/// holders may), the 403 for everyone else, and the
/// per-user landing app. Needs PostgreSQL running, as in LoginApiTests.
/// </summary>
public sealed class SecurityApiTests : IClassFixture<WebApplicationFactory<Program>>, IAsyncLifetime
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
    private readonly List<Guid> extraTenantIds = [];
    private Guid tenantId;
    private Guid userId;
    private Guid otherUserId;
    private string token = "";
    private string otherToken = "";

    public SecurityApiTests(WebApplicationFactory<Program> factory)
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
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        otherUserId = Guid.NewGuid();
        // The first user is the tenant superadmin, so the first-admin
        // bootstrap applies to them; the second user is ordinary, so
        // it must never open for them.
        await CreateUserAsync(admin, userId, "security-api@example.com", isTenantSuperadmin: true);
        await CreateUserAsync(admin, otherUserId, "security-api-other@example.com");

        token = await LoginAsync("security-api@example.com");
        otherToken = await LoginAsync("security-api-other@example.com");
    }

    public async Task DisposeAsync()
    {
        await using var admin = await OpenAdminConnectionAsync();
        var tenantIds = new List<Guid> { tenantId };
        tenantIds.AddRange(extraTenantIds);
        foreach (var doomed in tenantIds)
        {
            await using var delete = new NpgsqlCommand(
                """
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
            delete.Parameters.AddWithValue(doomed);
            await delete.ExecuteNonQueryAsync();
        }
    }

    private async Task CreateUserAsync(NpgsqlConnection admin, Guid id, string email, bool isTenantSuperadmin = false)
        => await CreateUserInTenantAsync(admin, tenantId, id, email, isTenantSuperadmin);

    private async Task CreateUserInTenantAsync(NpgsqlConnection admin, Guid tenant, Guid id, string email, bool isTenantSuperadmin = false)
    {
        await using (var tenantCommand = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2) ON CONFLICT (id) DO NOTHING", admin))
        {
            tenantCommand.Parameters.AddWithValue(tenant);
            tenantCommand.Parameters.AddWithValue("Security API Test Tenant");
            await tenantCommand.ExecuteNonQueryAsync();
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

    [Fact]
    public async Task MePermissions_ReturnsEmptySet_ForUserWithNoSets()
    {
        using var response = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/security/me/permissions", token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"version\"", body);
        Assert.Contains("\"objects\":{}", body);
    }

    [Fact]
    public async Task MePermissions_WithoutToken_IsUnauthorized()
    {
        using var response = await client.GetAsync("/api/security/me/permissions");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Bootstrap_FirstSetAllowed_ThenOnlyManageUsersMayAdminister()
    {
        // No permission sets exist yet, so the tenant superadmin may
        // create the first one (first-admin bootstrap).
        var createSet = Authenticated(HttpMethod.Post, "/api/security/permission-sets", token);
        createSet.Content = JsonContent.Create(new { name = "First Profile", description = "", isBaseProfile = true });
        using var create = await client.SendAsync(createSet);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        // A set now exists, and the second user has no manage_users:
        // creating a role must be refused with 403.
        var roleRequest = Authenticated(HttpMethod.Post, "/api/security/roles", otherToken);
        roleRequest.Content = JsonContent.Create(new { name = "Should Fail", description = "" });
        using var denied = await client.SendAsync(roleRequest);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Bootstrap_OrdinaryUserMayNotAdminister()
    {
        // A brand-new tenant where nobody holds manage_users yet: an
        // ordinary signed-in user still gets 403 — the bootstrap is
        // for the tenant superadmin only, so a second user cannot
        // make themself admin.
        var freshTenantId = Guid.NewGuid();
        extraTenantIds.Add(freshTenantId);
        var ordinaryUserId = Guid.NewGuid();
        var superadminUserId = Guid.NewGuid();
        await using var admin = await OpenAdminConnectionAsync();
        await CreateUserInTenantAsync(admin, freshTenantId, ordinaryUserId, "fresh-ordinary@example.com");
        await CreateUserInTenantAsync(admin, freshTenantId, superadminUserId, "fresh-superadmin@example.com", isTenantSuperadmin: true);
        var ordinaryToken = await LoginAsync("fresh-ordinary@example.com");
        var superadminToken = await LoginAsync("fresh-superadmin@example.com");

        var denied = Authenticated(HttpMethod.Post, "/api/security/permission-sets", ordinaryToken);
        denied.Content = JsonContent.Create(new { name = "Should Fail", description = "", isBaseProfile = true });
        using var forbidden = await client.SendAsync(denied);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        // The tenant superadmin may create the first set.
        var allowed = Authenticated(HttpMethod.Post, "/api/security/permission-sets", superadminToken);
        allowed.Content = JsonContent.Create(new { name = "First Profile", description = "", isBaseProfile = true });
        using var created = await client.SendAsync(allowed);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    }

    [Fact]
    public async Task AdminFlow_GrantManageUsersThenCreateRole()
    {
        // Bootstrap: the tenant superadmin creates the first base profile.
        var createSet = Authenticated(HttpMethod.Post, "/api/security/permission-sets", token);
        createSet.Content = JsonContent.Create(new { name = "Admin Profile", description = "", isBaseProfile = true });
        using var created = await client.SendAsync(createSet);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdBody = await created.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        var setId = createdBody!["id"]!.ToString()!;

        // Nobody holds manage_users yet, so the bootstrap is still
        // open for the tenant superadmin: they may grant themself
        // manage_users.
        var grant = Authenticated(HttpMethod.Put, $"/api/security/permission-sets/{setId}/system/manage_users", token);
        grant.Content = JsonContent.Create(new { granted = true });
        using var granted = await client.SendAsync(grant);
        Assert.Equal(HttpStatusCode.OK, granted.StatusCode);

        var assign = Authenticated(HttpMethod.Post, $"/api/security/permission-sets/{setId}/assign", token);
        assign.Content = JsonContent.Create(new { userId });
        using var assigned = await client.SendAsync(assign);
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);

        // The bootstrap is now closed: the second user still gets 403.
        var denied = Authenticated(HttpMethod.Post, "/api/security/roles", otherToken);
        denied.Content = JsonContent.Create(new { name = "Should Fail", description = "" });
        using var deniedResponse = await client.SendAsync(denied);
        Assert.Equal(HttpStatusCode.Forbidden, deniedResponse.StatusCode);

        // And the admin can now create a role through the API.
        using var me = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/security/me/permissions", token));
        Assert.Contains("manage_users", await me.Content.ReadAsStringAsync());

        var createRole = Authenticated(HttpMethod.Post, "/api/security/roles", token);
        createRole.Content = JsonContent.Create(new { name = "Admin Role", description = "" });
        using var roleCreated = await client.SendAsync(createRole);
        Assert.Equal(HttpStatusCode.Created, roleCreated.StatusCode);
    }

    [Fact]
    public async Task LandingApp_SetAndRead_PerUser()
    {
        var appId = Guid.NewGuid();
        var put = Authenticated(HttpMethod.Put, "/api/security/me/landing-app", token);
        put.Content = JsonContent.Create(new { landingAppId = appId });
        using var saved = await client.SendAsync(put);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        using var read = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/security/me/landing-app", token));
        var body = await read.Content.ReadAsStringAsync();
        Assert.Contains(appId.ToString(), body);

        // The other user has no landing app set.
        using var otherRead = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/security/me/landing-app", otherToken));
        var otherBody = await otherRead.Content.ReadAsStringAsync();
        Assert.DoesNotContain(appId.ToString(), otherBody);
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
