using System.Net;
using Npgsql;
using Platform.Infrastructure;
using Platform.Infrastructure.Redis;
using Platform.Infrastructure.Security;
using Platform.Modules.Identity;
using Platform.Modules.Metadata;
using Platform.Modules.NamedCredentials;
using Platform.Modules.Security;

namespace Platform.Tests;

/// <summary>
/// The callout gateway against a fake HTTP handler: no real network.
/// The endpoint is a public IP literal (93.184.216.34), so the SSRF
/// check passes without DNS; private addresses are refused before any
/// request is sent. Needs PostgreSQL running for the credential rows.
/// </summary>
public sealed class CalloutGatewayTests : IAsyncLifetime
{
    private const string AppRole = "museengine_test_app";
    private const string AppRolePassword = "museengine_test_app";
    private const string DevMasterKey = "test-dev-master-key-for-gateway-tests";
    private const string PublicIpEndpoint = "https://93.184.216.34";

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

    public async Task InitializeAsync()
    {
        Environment.SetEnvironmentVariable(LocalDevKeyVault.DevMasterKeyVariable, DevMasterKey);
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
            GRANT SELECT, INSERT, UPDATE, DELETE ON metadata_dependencies TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON named_credentials TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON credential_secrets TO museengine_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON credential_oauth_states TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        await using (var tenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2)", admin))
        {
            tenant.Parameters.AddWithValue(tenantId);
            tenant.Parameters.AddWithValue("Gateway Test Tenant");
            await tenant.ExecuteNonQueryAsync();
        }
        await using (var user = new NpgsqlCommand(
            "INSERT INTO users (tenant_id, id, email, password_hash, status) VALUES ($1, $2, $3, $4, 'active')",
            admin))
        {
            user.Parameters.AddWithValue(tenantId);
            user.Parameters.AddWithValue(userId);
            user.Parameters.AddWithValue("gateway-user@example.com");
            user.Parameters.AddWithValue(PasswordHasher.Hash("correct-password-1"));
            await user.ExecuteNonQueryAsync();
        }
        await using (var directory = new NpgsqlCommand(
            "INSERT INTO user_directory (email, tenant_id, user_id) VALUES ($1, $2, $3)", admin))
        {
            directory.Parameters.AddWithValue("gateway-user@example.com");
            directory.Parameters.AddWithValue(tenantId);
            directory.Parameters.AddWithValue(userId);
            await directory.ExecuteNonQueryAsync();
        }
    }

    public async Task DisposeAsync()
    {
        await using var admin = await OpenAdminConnectionAsync();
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
            delete.Parameters.AddWithValue(tenantId);
            await delete.ExecuteNonQueryAsync();
        }
        await using var deleteTenant = new NpgsqlCommand(
            "DELETE FROM tenants WHERE id = $1", admin);
        deleteTenant.Parameters.AddWithValue(tenantId);
        await deleteTenant.ExecuteNonQueryAsync();
    }

    private TenantContext Context => new(tenantId, userId, TenantContext.PlatformAudience);

    private static ICredentialEncryption Encryption() =>
        new AesGcmCredentialEncryption(new LocalDevKeyVault());

    private CredentialService Credentials(HttpClient http) => new(
        new TenantConnectionFactory(AppConnectionString),
        new DbCredentialStore(),
        Encryption(),
        new CalloutGateway(
            http,
            new TenantConnectionFactory(AppConnectionString),
            new DbCredentialStore(),
            Encryption()),
        new AuditLogWriter());

    private CalloutGateway Gateway(HttpClient http) => new(
        http,
        new TenantConnectionFactory(AppConnectionString),
        new DbCredentialStore(),
        Encryption());

    [Fact]
    public async Task ApiKey_Callout_InjectsHeader_AndReturnsBody()
    {
        var seen = new List<HttpRequestMessage>();
        var handler = new FakeHandler(request =>
        {
            seen.Add(request);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"rides\":[]}", System.Text.Encoding.UTF8, "application/json"),
            };
        });

        var credentials = Credentials(new HttpClient(handler));
        await credentials.CreateCredentialAsync(Context, "Uber", "api_key",
            PublicIpEndpoint, null, null, null, "X-Api-Key");
        await credentials.SetSecretAsync(Context, "uber", "api_key", "sk-live-12345");

        var result = await Gateway(new HttpClient(handler))
            .CallAsync(Context, "uber", "GET", "/v1/rides", body: null, contentType: null);

        Assert.Equal(200, result.StatusCode);
        Assert.Equal("{\"rides\":[]}", result.Body);
        var request = Assert.Single(seen);
        Assert.Equal("sk-live-12345", request.Headers.GetValues("X-Api-Key").Single());
        Assert.False(request.Headers.Contains("Authorization"));
    }

    [Fact]
    public async Task Callout_PrivateAddress_BlockedBeforeAnyRequest()
    {
        var calls = 0;
        var handler = new FakeHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var gateway = Gateway(new HttpClient(handler));
        var credentials = Credentials(new HttpClient(handler));

        await credentials.CreateCredentialAsync(Context, "Metadata", "api_key",
            "https://169.254.169.254", null, null, null, null);
        await credentials.SetSecretAsync(Context, "metadata", "api_key", "x");
        await Assert.ThrowsAsync<CalloutBlockedException>(() =>
            gateway.CallAsync(Context, "metadata", "GET", "/latest/meta-data", null, null));

        await credentials.CreateCredentialAsync(Context, "Local", "api_key",
            "https://localhost:5000", null, null, null, null);
        await credentials.SetSecretAsync(Context, "local", "api_key", "x");
        await Assert.ThrowsAsync<CalloutBlockedException>(() =>
            gateway.CallAsync(Context, "local", "GET", "/", null, null));

        // Plain HTTP cannot even be stored as a credential.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            credentials.CreateCredentialAsync(Context, "Plain", "api_key",
                "http://api.example.com", null, null, null, null));

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task OAuth2ClientCredentials_RefreshesToken_ThenCallsApi()
    {
        var seen = new List<HttpRequestMessage>();
        var handler = new FakeHandler(request =>
        {
            seen.Add(request);
            if (request.RequestUri!.AbsolutePath == "/oauth/token")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"access_token\":\"tok-abc\",\"refresh_token\":\"tok-refresh\",\"expires_in\":3600}",
                        System.Text.Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", System.Text.Encoding.UTF8, "application/json"),
            };
        });

        var http = new HttpClient(handler);
        var credentials = Credentials(http);
        await credentials.CreateCredentialAsync(Context, "Uber", "oauth2_client_credentials",
            PublicIpEndpoint, PublicIpEndpoint + "/oauth/token", null, "profile", null);
        await credentials.SetSecretAsync(Context, "uber", "client_id", "uber-client-id");
        await credentials.SetSecretAsync(Context, "uber", "client_secret", "uber-client-secret");

        var result = await Gateway(http).CallAsync(Context, "uber", "GET", "/v1/me", null, null);

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(2, seen.Count);
        var authorization = seen[1].Headers.Authorization;
        Assert.NotNull(authorization);
        Assert.Equal("Bearer", authorization.Scheme);
        Assert.Equal("tok-abc", authorization.Parameter);

        // The refreshed token was stored, encrypted, for next time.
        Assert.Equal("tok-abc",
            await credentials.GetSecretValueAsync(Context, "uber", "access_token"));
    }

    [Fact]
    public async Task Callout_ResponseTooLarge_Blocked()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(new string('x', 2 * 1024 * 1024)),
        });
        var http = new HttpClient(handler);
        var credentials = Credentials(http);
        await credentials.CreateCredentialAsync(Context, "Uber", "api_key",
            PublicIpEndpoint, null, null, null, null);
        await credentials.SetSecretAsync(Context, "uber", "api_key", "sk-live-12345");

        await Assert.ThrowsAsync<CalloutBlockedException>(() =>
            Gateway(http).CallAsync(Context, "uber", "GET", "/big", null, null));
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("172.16.0.5", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("93.184.216.34", true)]
    public void IsPublicAddress_ClassifiesCorrectly(string address, bool expected)
    {
        Assert.Equal(expected, CalloutGateway.IsPublicAddress(IPAddress.Parse(address)));
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> respond;

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            this.respond = respond;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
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
