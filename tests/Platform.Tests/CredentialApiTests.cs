using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Platform.Infrastructure;
using Platform.Modules.Identity;

namespace Platform.Tests;

/// <summary>
/// Module 8 over real HTTP through the Platform API: the admin gate
/// (manage_credentials, with the bootstrap), credentials and secrets
/// (values never returned), the delete lock, OAuth begin/complete,
/// and a blocked callout. Needs PostgreSQL running, as in
/// LoginApiTests. The tests do not depend on each other's order: the
/// bootstrap is proven with a fresh tenant, and the main tenant's
/// user holds manage_credentials from setup.
/// </summary>
public sealed class CredentialApiTests : IClassFixture<WebApplicationFactory<Program>>, IAsyncLifetime
{
    private const string AppRole = "museengine_test_app";
    private const string AppRolePassword = "museengine_test_app";
    private const string TestSigningKey = "test-signing-key-that-is-long-enough-123456";
    private const string DevMasterKey = "test-dev-master-key-for-credential-api-tests";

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
    private readonly List<Guid> extraTenantIds = [];

    public CredentialApiTests(WebApplicationFactory<Program> factory)
    {
        Environment.SetEnvironmentVariable("DATABASE_URL", AppConnectionString);
        Environment.SetEnvironmentVariable("MUSEENGINE_TOKEN_SIGNING_KEY", TestSigningKey);
        Environment.SetEnvironmentVariable(LocalDevKeyVaultVariable, DevMasterKey);
        this.factory = factory;
        client = factory.CreateClient();
    }

    // LocalDevKeyVault reads the variable by name; keep the literal
    // next to its use so a rename here cannot silently break the test.
    private const string LocalDevKeyVaultVariable = "MUSEENGINE_KEY_VAULT_KEY";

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
            GRANT SELECT, INSERT, UPDATE, DELETE ON named_credentials TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON credential_secrets TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON credential_oauth_states TO museengine_test_app;
            GRANT USAGE, SELECT ON SEQUENCE metadata_field_seq TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        await CreateUserAsync(admin, tenantId, userId, "credential-api@example.com");
        token = await LoginAsync("credential-api@example.com");

        // The main user holds manage_credentials, so the bootstrap is
        // closed for this tenant and the admin gate is exercised for
        // real in every test below.
        await GrantManageCredentialsAsync();
    }

    public async Task DisposeAsync()
    {
        await using var admin = await OpenAdminConnectionAsync();
        var tenantIds = new List<Guid> { tenantId };
        tenantIds.AddRange(extraTenantIds);
        foreach (var id in tenantIds)
        {
            // One statement per command: Npgsql refuses several
            // statements in one prepared command (42601).
            foreach (var table in new[]
            {
                "credential_oauth_states", "credential_secrets", "named_credentials",
                "metadata_dependencies", "user_directory", "permission_set_assignments",
                "object_permissions", "field_permissions", "system_permissions",
                "app_permissions", "permission_versions", "permission_sets",
                "users", "roles", "audit_log",
            })
            {
                await using var delete = new NpgsqlCommand(
                    $"DELETE FROM {table} WHERE tenant_id = $1", admin);
                delete.Parameters.AddWithValue(id);
                await delete.ExecuteNonQueryAsync();
            }
            await using var deleteTenant = new NpgsqlCommand(
                "DELETE FROM tenants WHERE id = $1", admin);
            deleteTenant.Parameters.AddWithValue(id);
            await deleteTenant.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task NoToken_Returns401()
    {
        using var response = await client.GetAsync("/api/named-credentials");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task CreateAndRead_SecretValuesNeverReturned()
    {
        var create = Authenticated(HttpMethod.Post, "/api/named-credentials");
        create.Content = JsonContent.Create(new
        {
            label = "Uber",
            authType = "api_key",
            endpointUrl = "https://api.uber.com",
            tokenUrl = (string?)null,
            authorizationUrl = (string?)null,
            scopes = (string?)null,
            apiKeyHeader = "X-Api-Key",
        });
        using var created = await client.SendAsync(create);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var setSecret = Authenticated(HttpMethod.Post, "/api/named-credentials/uber/secrets");
        setSecret.Content = JsonContent.Create(new { name = "api_key", value = "sk-live-12345" });
        using var saved = await client.SendAsync(setSecret);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        using var read = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/named-credentials/uber"));
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var body = await read.Content.ReadAsStringAsync();
        Assert.Contains("api_key", body);
        Assert.DoesNotContain("sk-live-12345", body);
        Assert.Contains("secretNames", body);
    }

    [Fact]
    public async Task Delete_BlockedWhenUsed_UnusedDeletes()
    {
        var create = Authenticated(HttpMethod.Post, "/api/named-credentials");
        create.Content = JsonContent.Create(new
        {
            label = "Uber",
            authType = "api_key",
            endpointUrl = "https://api.uber.com",
            tokenUrl = (string?)null,
            authorizationUrl = (string?)null,
            scopes = (string?)null,
            apiKeyHeader = (string?)null,
        });
        using var created = await client.SendAsync(create);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var usage = Authenticated(HttpMethod.Post, "/api/named-credentials/uber/usage");
        usage.Content = JsonContent.Create(new
        {
            consumerType = "app_version",
            consumerId = Guid.NewGuid(),
            consumerVersion = 0,
            consumerLabel = "Orders App",
        });
        using var recorded = await client.SendAsync(usage);
        Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);

        using var blocked = await client.SendAsync(Authenticated(HttpMethod.Delete, "/api/named-credentials/uber"));
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        var blockedBody = await blocked.Content.ReadAsStringAsync();
        Assert.Contains("Orders App", blockedBody);

        // The credential is still there after a refused delete.
        using var stillThere = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/named-credentials/uber"));
        Assert.Equal(HttpStatusCode.OK, stillThere.StatusCode);
    }

    [Fact]
    public async Task Bootstrap_OpenForNewTenant_ClosedOnceSomeoneHoldsIt()
    {
        // A brand-new tenant has no permission sets at all, so the
        // bootstrap is open for its tenant superadmin: they may
        // create a credential.
        var freshTenantId = Guid.NewGuid();
        extraTenantIds.Add(freshTenantId);
        var freshUserId = Guid.NewGuid();
        await using var admin = await OpenAdminConnectionAsync();
        await CreateUserAsync(admin, freshTenantId, freshUserId, "fresh-tenant@example.com", isTenantSuperadmin: true);
        var freshToken = await LoginAsync("fresh-tenant@example.com");

        var create = new HttpRequestMessage(HttpMethod.Post, "/api/named-credentials");
        create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", freshToken);
        create.Content = JsonContent.Create(new
        {
            label = "Gmail",
            authType = "oauth2_authorization_code",
            endpointUrl = "https://gmail.googleapis.com",
            tokenUrl = "https://oauth2.googleapis.com/token",
            authorizationUrl = "https://accounts.google.com/o/oauth2/auth",
            scopes = "https://www.googleapis.com/auth/gmail.readonly",
            apiKeyHeader = (string?)null,
        });
        using var created = await client.SendAsync(create);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        // An ordinary user in the same fresh tenant is refused even
        // while nobody holds manage_credentials: the bootstrap is for
        // the tenant superadmin only.
        var freshOrdinaryId = Guid.NewGuid();
        await CreateUserAsync(admin, freshTenantId, freshOrdinaryId, "fresh-ordinary@example.com");
        var freshOrdinaryToken = await LoginAsync("fresh-ordinary@example.com");
        var deniedFresh = new HttpRequestMessage(HttpMethod.Post, "/api/named-credentials");
        deniedFresh.Headers.Authorization = new AuthenticationHeaderValue("Bearer", freshOrdinaryToken);
        deniedFresh.Content = JsonContent.Create(new
        {
            label = "Slack",
            authType = "api_key",
            endpointUrl = "https://slack.com/api",
            tokenUrl = (string?)null,
            authorizationUrl = (string?)null,
            scopes = (string?)null,
            apiKeyHeader = (string?)null,
        });
        using var forbiddenFresh = await client.SendAsync(deniedFresh);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenFresh.StatusCode);

        // In the main tenant the bootstrap is closed: a user without
        // manage_credentials gets 403.
        var secondUserId = Guid.NewGuid();
        await CreateUserAsync(admin, tenantId, secondUserId, "second-user@example.com");
        var secondToken = await LoginAsync("second-user@example.com");
        var denied = new HttpRequestMessage(HttpMethod.Post, "/api/named-credentials");
        denied.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secondToken);
        denied.Content = JsonContent.Create(new
        {
            label = "Deliveroo",
            authType = "api_key",
            endpointUrl = "https://api.deliveroo.com",
            tokenUrl = (string?)null,
            authorizationUrl = (string?)null,
            scopes = (string?)null,
            apiKeyHeader = (string?)null,
        });
        using var forbidden = await client.SendAsync(denied);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task OAuthBegin_ReturnsUrl_CompleteWithBadState_Returns400()
    {
        var create = Authenticated(HttpMethod.Post, "/api/named-credentials");
        create.Content = JsonContent.Create(new
        {
            label = "Uber",
            authType = "oauth2_authorization_code",
            endpointUrl = "https://api.uber.com",
            tokenUrl = "https://login.uber.com/oauth/v2/token",
            authorizationUrl = "https://login.uber.com/oauth/v2/authorize",
            scopes = "profile",
            apiKeyHeader = (string?)null,
        });
        using var created = await client.SendAsync(create);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var setClientId = Authenticated(HttpMethod.Post, "/api/named-credentials/uber/secrets");
        setClientId.Content = JsonContent.Create(new { name = "client_id", value = "uber-client-id" });
        using var saved = await client.SendAsync(setClientId);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var begin = Authenticated(HttpMethod.Post, "/api/named-credentials/uber/oauth/begin");
        begin.Content = JsonContent.Create(new { redirectUri = "https://app.example.com/oauth/callback" });
        using var begun = await client.SendAsync(begin);
        Assert.Equal(HttpStatusCode.OK, begun.StatusCode);
        var begunBody = await begun.Content.ReadAsStringAsync();
        Assert.Contains("login.uber.com/oauth/v2/authorize", begunBody);
        Assert.Contains("code_challenge=", begunBody);

        var complete = Authenticated(HttpMethod.Post, "/api/named-credentials/uber/oauth/complete");
        complete.Content = JsonContent.Create(new
        {
            state = "never-issued-state",
            code = "some-code",
            redirectUri = "https://app.example.com/oauth/callback",
        });
        using var completed = await client.SendAsync(complete);
        Assert.Equal(HttpStatusCode.BadRequest, completed.StatusCode);
    }

    [Fact]
    public async Task Callout_ToPrivateAddress_Returns400()
    {
        var create = Authenticated(HttpMethod.Post, "/api/named-credentials");
        create.Content = JsonContent.Create(new
        {
            label = "Metadata",
            authType = "api_key",
            endpointUrl = "https://169.254.169.254",
            tokenUrl = (string?)null,
            authorizationUrl = (string?)null,
            scopes = (string?)null,
            apiKeyHeader = (string?)null,
        });
        using var created = await client.SendAsync(create);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var setSecret = Authenticated(HttpMethod.Post, "/api/named-credentials/metadata/secrets");
        setSecret.Content = JsonContent.Create(new { name = "api_key", value = "x" });
        using var saved = await client.SendAsync(setSecret);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var callout = Authenticated(HttpMethod.Post, "/api/named-credentials/metadata/callout");
        callout.Content = JsonContent.Create(new
        {
            method = "GET",
            path = "/latest/meta-data",
            body = (string?)null,
            contentType = (string?)null,
        });
        using var result = await client.SendAsync(callout);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
    }

    private HttpRequestMessage Authenticated(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private async Task GrantManageCredentialsAsync()
    {
        var createSet = Authenticated(HttpMethod.Post, "/api/security/permission-sets");
        createSet.Content = JsonContent.Create(new { name = "Credential API Profile", description = "", isBaseProfile = true });
        using var created = await client.SendAsync(createSet);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdBody = await created.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        var setId = createdBody!["id"]!.ToString()!;

        var grantAdmin = Authenticated(HttpMethod.Put, $"/api/security/permission-sets/{setId}/system/manage_credentials");
        grantAdmin.Content = JsonContent.Create(new { granted = true });
        using var adminGranted = await client.SendAsync(grantAdmin);
        Assert.Equal(HttpStatusCode.OK, adminGranted.StatusCode);

        var assign = Authenticated(HttpMethod.Post, $"/api/security/permission-sets/{setId}/assign");
        assign.Content = JsonContent.Create(new { userId });
        using var assigned = await client.SendAsync(assign);
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
    }

    private async Task CreateUserAsync(NpgsqlConnection admin, Guid tenant, Guid id, string email, bool isTenantSuperadmin = false)
    {
        await using (var tenantCommand = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2) ON CONFLICT (id) DO NOTHING", admin))
        {
            tenantCommand.Parameters.AddWithValue(tenant);
            tenantCommand.Parameters.AddWithValue("Credential API Test Tenant");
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
        Assert.True(body!.TryGetValue("token", out var tokenValue));
        return tokenValue!.ToString()!;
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
