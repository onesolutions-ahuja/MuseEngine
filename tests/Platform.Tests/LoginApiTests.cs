using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Platform.Infrastructure;
using Platform.Modules.Identity;

namespace Platform.Tests;

/// <summary>
/// Module 1 login, tested over real HTTP through the Platform API
/// (WebApplicationFactory). These are the same checks as LoginTests,
/// but at the endpoint level: the JSON the client actually sees, the
/// status codes, and the token working on /api/me and after logout.
///
/// Needs PostgreSQL running (same setup as LoginTests). The API is
/// pointed at the test database through the DATABASE_URL environment
/// variable, and a fixed test signing key through
/// MUSEENGINE_TOKEN_SIGNING_KEY, so tokens are stable across the
/// factory's app instances.
/// </summary>
public sealed class LoginApiTests : IClassFixture<WebApplicationFactory<Program>>, IAsyncLifetime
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

    public LoginApiTests(WebApplicationFactory<Program> factory)
    {
        // The factory builds the API on first use, so the environment
        // variables must be set before CreateClient is called.
        Environment.SetEnvironmentVariable("DATABASE_URL", AppConnectionString);
        Environment.SetEnvironmentVariable("MUSEENGINE_TOKEN_SIGNING_KEY", TestSigningKey);
        Environment.SetEnvironmentVariable("MUSEENGINE_KEY_VAULT_KEY", "test-key-vault-key-that-is-long-enough-123456");
        this.factory = factory;
        client = factory.CreateClient();
    }

    public async Task InitializeAsync()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await MigrationRunner.ApplyAsync(
            AdminConnectionString, FindMigrationsDirectory());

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
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        const string email = "api-user@example.com";
        await using (var tenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2)", admin))
        {
            tenant.Parameters.AddWithValue(tenantId);
            tenant.Parameters.AddWithValue("Login API Test Tenant");
            await tenant.ExecuteNonQueryAsync();
        }

        await using (var user = new NpgsqlCommand(
            "INSERT INTO users (tenant_id, id, email, password_hash, status) VALUES ($1, $2, $3, $4, 'active')",
            admin))
        {
            user.Parameters.AddWithValue(tenantId);
            user.Parameters.AddWithValue(userId);
            user.Parameters.AddWithValue(email);
            user.Parameters.AddWithValue(PasswordHasher.Hash("correct-password-1"));
            await user.ExecuteNonQueryAsync();
        }

        await using (var directory = new NpgsqlCommand(
            "INSERT INTO user_directory (email, tenant_id, user_id) VALUES ($1, $2, $3)",
            admin))
        {
            directory.Parameters.AddWithValue(email);
            directory.Parameters.AddWithValue(tenantId);
            directory.Parameters.AddWithValue(userId);
            await directory.ExecuteNonQueryAsync();
        }
    }

    public async Task DisposeAsync()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await using var deleteDirectory = new NpgsqlCommand(
            "DELETE FROM user_directory WHERE user_id = $1", admin);
        deleteDirectory.Parameters.AddWithValue(userId);
        await deleteDirectory.ExecuteNonQueryAsync();

        await using var deleteUsers = new NpgsqlCommand(
            "DELETE FROM users WHERE id = $1", admin);
        deleteUsers.Parameters.AddWithValue(userId);
        await deleteUsers.ExecuteNonQueryAsync();

        await using var deleteAudit = new NpgsqlCommand(
            "DELETE FROM audit_log WHERE tenant_id = $1", admin);
        deleteAudit.Parameters.AddWithValue(tenantId);
        await deleteAudit.ExecuteNonQueryAsync();

        await using var deleteTenant = new NpgsqlCommand(
            "DELETE FROM tenants WHERE id = $1", admin);
        deleteTenant.Parameters.AddWithValue(tenantId);
        await deleteTenant.ExecuteNonQueryAsync();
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

    private static async Task<NpgsqlConnection> OpenAdminConnectionAsync()
    {
        var connection = new NpgsqlConnection(AdminConnectionString);
        try
        {
            await connection.OpenAsync();
            return connection;
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            await connection.DisposeAsync();
            throw new InvalidOperationException(
                "PostgreSQL is not reachable, so the login API tests cannot run. " +
                "Start PostgreSQL and set MUSEENGINE_TEST_CONNECTION_STRING to run them. " +
                $"Underlying error: {ex.Message}", ex);
        }
    }

    private async Task<string> LoginAndGetTokenAsync()
    {
        using var response = await client.PostAsJsonAsync(
            "/api/login/step2",
            new { email = "api-user@example.com", password = "correct-password-1" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        Assert.NotNull(body);
        Assert.True(body!.TryGetValue("token", out var token));
        return token!.ToString()!;
    }

    [Fact]
    public async Task Step1_Same_Reply_For_Known_And_Unknown_Email()
    {
        using var known = await client.PostAsJsonAsync(
            "/api/login/step1", new { email = "api-user@example.com" });
        using var unknown = await client.PostAsJsonAsync(
            "/api/login/step1", new { email = "nobody@example.com" });

        Assert.Equal(HttpStatusCode.OK, known.StatusCode);
        Assert.Equal(HttpStatusCode.OK, unknown.StatusCode);
        Assert.Equal(
            await known.Content.ReadAsStringAsync(),
            await unknown.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Step2_Wrong_Password_And_Unknown_Email_Get_The_Same_401()
    {
        using var wrongPassword = await client.PostAsJsonAsync(
            "/api/login/step2",
            new { email = "api-user@example.com", password = "wrong-password" });
        using var unknownEmail = await client.PostAsJsonAsync(
            "/api/login/step2",
            new { email = "ghost@example.com", password = "correct-password-1" });

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownEmail.StatusCode);
        Assert.Equal(
            await wrongPassword.Content.ReadAsStringAsync(),
            await unknownEmail.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Step2_Correct_Login_Returns_Token_With_Four_Hour_Lifetime()
    {
        using var response = await client.PostAsJsonAsync(
            "/api/login/step2",
            new { email = "api-user@example.com", password = "correct-password-1" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        Assert.NotNull(body);
        Assert.True(body!.TryGetValue("token", out var token));
        Assert.False(string.IsNullOrWhiteSpace(token!.ToString()));
        Assert.Equal("14400", body["expiresInSeconds"].ToString());
        Assert.Equal(tenantId.ToString(), body["tenantId"].ToString());
        Assert.Equal(userId.ToString(), body["userId"].ToString());
    }

    [Fact]
    public async Task Me_Returns_Tenant_For_A_Valid_Token_And_401_Without_One()
    {
        using var noToken = await client.GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);

        var token = await LoginAndGetTokenAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        Assert.Equal(tenantId.ToString(), body!["tenantId"].ToString());
        Assert.Equal(userId.ToString(), body["userId"].ToString());
    }

    [Fact]
    public async Task Logout_Revokes_The_Token()
    {
        var token = await LoginAndGetTokenAsync();

        using var logoutRequest = new HttpRequestMessage(HttpMethod.Post, "/api/login/logout");
        logoutRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var logout = await client.SendAsync(logoutRequest);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);

        using var meRequest = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        meRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var me = await client.SendAsync(meRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
    }
}
