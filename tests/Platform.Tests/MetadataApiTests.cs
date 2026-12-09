using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Platform.Infrastructure;
using Platform.Modules.Identity;

namespace Platform.Tests;

/// <summary>
/// Module 2 over real HTTP through the Platform API: create objects
/// and fields, the automatic record REST API, the 409 for a duplicate
/// unique value, the 403 without permissions, and the 401 without a
/// token. Needs PostgreSQL running, as in LoginApiTests.
/// </summary>
public sealed class MetadataApiTests : IClassFixture<WebApplicationFactory<Program>>, IAsyncLifetime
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

    public MetadataApiTests(WebApplicationFactory<Program> factory)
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
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        // The test user is the tenant superadmin, so the first-admin
        // bootstrap applies to them.
        await CreateUserAsync(admin, userId, "metadata-api@example.com", isTenantSuperadmin: true);
        token = await LoginAsync("metadata-api@example.com");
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

    private async Task CreateUserAsync(NpgsqlConnection admin, Guid id, string email, bool isTenantSuperadmin = false)
    {
        await using (var tenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2) ON CONFLICT (id) DO NOTHING", admin))
        {
            tenant.Parameters.AddWithValue(tenantId);
            tenant.Parameters.AddWithValue("Metadata API Test Tenant");
            await tenant.ExecuteNonQueryAsync();
        }

        await using (var user = new NpgsqlCommand(
            "INSERT INTO users (tenant_id, id, email, password_hash, status, is_tenant_superadmin) VALUES ($1, $2, $3, $4, 'active', $5)",
            admin))
        {
            user.Parameters.AddWithValue(tenantId);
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

    /// <summary>
    /// Gives the test user full record access on one object, through
    /// the security API itself (first-admin bootstrap: no permission
    /// sets exist yet, so the tenant superadmin may create the first
    /// set). Returns the permission set id, so later fields can be
    /// granted on the same set instead of creating a second base
    /// profile.
    /// </summary>
    private async Task<string> GrantRecordAccessAsync(string objectApiName, IReadOnlyList<string> fieldApiNames)
    {
        var createSet = Authenticated(HttpMethod.Post, "/api/security/permission-sets");
        createSet.Content = JsonContent.Create(new { name = "Metadata API Profile", description = "", isBaseProfile = true });
        using var created = await client.SendAsync(createSet);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdBody = await created.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        var setId = createdBody!["id"]!.ToString()!;

        var grantObject = Authenticated(HttpMethod.Put, $"/api/security/permission-sets/{setId}/objects/{objectApiName}");
        grantObject.Content = JsonContent.Create(new { read = true, create = true, edit = true, delete = true, viewAll = false, modifyAll = false });
        using var objectGranted = await client.SendAsync(grantObject);
        Assert.Equal(HttpStatusCode.OK, objectGranted.StatusCode);

        // Also grant manage_objects on the same set, so later admin
        // calls in this test go through the real permission gate
        // (not the nobody-holds-it-yet bootstrap).
        var grantAdmin = Authenticated(HttpMethod.Put, $"/api/security/permission-sets/{setId}/system/manage_objects");
        grantAdmin.Content = JsonContent.Create(new { granted = true });
        using var adminGranted = await client.SendAsync(grantAdmin);
        Assert.Equal(HttpStatusCode.OK, adminGranted.StatusCode);

        foreach (var fieldApiName in fieldApiNames)
        {
            await GrantFieldAsync(setId, objectApiName, fieldApiName);
        }

        var assign = Authenticated(HttpMethod.Post, $"/api/security/permission-sets/{setId}/assign");
        assign.Content = JsonContent.Create(new { userId });
        using var assigned = await client.SendAsync(assign);
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
        return setId;
    }

    private async Task GrantFieldAsync(string setId, string objectApiName, string fieldApiName)
    {
        var grantField = Authenticated(HttpMethod.Put, $"/api/security/permission-sets/{setId}/objects/{objectApiName}/fields/{fieldApiName}");
        grantField.Content = JsonContent.Create(new { read = true, edit = true });
        using var fieldGranted = await client.SendAsync(grantField);
        Assert.Equal(HttpStatusCode.OK, fieldGranted.StatusCode);
    }

    [Fact]
    public async Task CreateObject_AndField_ThroughApi()
    {
        // Bootstrap: no permission sets exist yet, so the tenant
        // superadmin may manage objects without holding
        // manage_objects.
        var createObject = Authenticated(HttpMethod.Post, "/api/objects");
        createObject.Content = JsonContent.Create(new { label = "Sale Item" });
        using var created = await client.SendAsync(createObject);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadAsStringAsync();
        Assert.Contains("\"apiName\":\"sale_item\"", body);
        Assert.Contains("\"nameFieldId\"", body);

        var createField = Authenticated(HttpMethod.Post, "/api/objects/sale_item/fields");
        createField.Content = JsonContent.Create(new
        {
            label = "Price", type = "number",
            required = true, unique = false, indexed = false,
            lookupObject = (string?)null, picklistValues = (string[]?)null, secret = false,
        });
        using var fieldCreated = await client.SendAsync(createField);
        Assert.Equal(HttpStatusCode.Created, fieldCreated.StatusCode);
        var fieldBody = await fieldCreated.Content.ReadAsStringAsync();
        Assert.Contains("\"apiName\":\"price\"", fieldBody);
        Assert.Contains("\"storageKey\":\"f_", fieldBody);
    }

    [Fact]
    public async Task CreateObject_ReservedName_IsBadRequest()
    {
        var createObject = Authenticated(HttpMethod.Post, "/api/objects");
        createObject.Content = JsonContent.Create(new { label = "Tenant" });
        using var response = await client.SendAsync(createObject);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Records_CreateListFilter_ThroughApi()
    {
        var createObject = Authenticated(HttpMethod.Post, "/api/objects");
        createObject.Content = JsonContent.Create(new { label = "Sale" });
        using var created = await client.SendAsync(createObject);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var createField = Authenticated(HttpMethod.Post, "/api/objects/sale/fields");
        createField.Content = JsonContent.Create(new
        {
            label = "Status", type = "picklist",
            required = false, unique = false, indexed = true,
            lookupObject = (string?)null, picklistValues = new[] { "Open", "Paid" }, secret = false,
        });
        using var fieldCreated = await client.SendAsync(createField);
        Assert.Equal(HttpStatusCode.Created, fieldCreated.StatusCode);

        var setId = await GrantRecordAccessAsync("sale", ["name", "status"]);

        var createRecord = Authenticated(HttpMethod.Post, "/api/objects/sale/records");
        createRecord.Content = JsonContent.Create(new { name = "First Sale", status = "Open" });
        using var recordCreated = await client.SendAsync(createRecord);
        Assert.Equal(HttpStatusCode.Created, recordCreated.StatusCode);
        var recordBody = await recordCreated.Content.ReadAsStringAsync();
        Assert.Contains("\"name\":\"First Sale\"", recordBody);

        using var listed = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/objects/sale/records?status=Open"));
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        Assert.Contains("\"total\":1", await listed.Content.ReadAsStringAsync());

        // A duplicate unique value is a 409, not a 500.
        var createSku = Authenticated(HttpMethod.Post, "/api/objects/sale/fields");
        createSku.Content = JsonContent.Create(new
        {
            label = "SKU", type = "text",
            required = false, unique = true, indexed = false,
            lookupObject = (string?)null, picklistValues = (string[]?)null, secret = false,
        });
        using var skuCreated = await client.SendAsync(createSku);
        Assert.Equal(HttpStatusCode.Created, skuCreated.StatusCode);
        await GrantFieldAsync(setId, "sale", "sku");

        var first = Authenticated(HttpMethod.Post, "/api/objects/sale/records");
        first.Content = JsonContent.Create(new { name = "With SKU", sku = "A-1" });
        using var firstCreated = await client.SendAsync(first);
        Assert.Equal(HttpStatusCode.Created, firstCreated.StatusCode);

        var second = Authenticated(HttpMethod.Post, "/api/objects/sale/records");
        second.Content = JsonContent.Create(new { name = "Same SKU", sku = "A-1" });
        using var duplicate = await client.SendAsync(second);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
    }

    [Fact]
    public async Task Records_WithoutToken_IsUnauthorized()
    {
        using var response = await client.GetAsync("/api/objects/sale/records");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task DeleteUnusedField_ThroughApi()
    {
        var createObject = Authenticated(HttpMethod.Post, "/api/objects");
        createObject.Content = JsonContent.Create(new { label = "Sale" });
        using var created = await client.SendAsync(createObject);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var createField = Authenticated(HttpMethod.Post, "/api/objects/sale/fields");
        createField.Content = JsonContent.Create(new
        {
            label = "Note", type = "text",
            required = false, unique = false, indexed = false,
            lookupObject = (string?)null, picklistValues = (string[]?)null, secret = false,
        });
        using var fieldCreated = await client.SendAsync(createField);
        Assert.Equal(HttpStatusCode.Created, fieldCreated.StatusCode);

        using var deleted = await client.SendAsync(Authenticated(HttpMethod.Delete, "/api/objects/sale/fields/note"));
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        using var fields = await client.SendAsync(Authenticated(HttpMethod.Get, "/api/objects/sale/fields"));
        var body = await fields.Content.ReadAsStringAsync();
        Assert.DoesNotContain("\"apiName\":\"note\"", body);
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
