using System.Text.Json;
using Npgsql;
using Platform.DataResolver;
using Platform.Infrastructure;
using Platform.Infrastructure.Redis;
using Platform.Modules.CompanySetting;
using Platform.Modules.Identity;
using Platform.Modules.Metadata;
using Platform.Modules.Security;

namespace Platform.Tests;

/// <summary>
/// The Data Resolver against real PostgreSQL: the metadata walk
/// (each hop must be a field; a lookup moves to its target object),
/// object and field permission checks, @tenant, @credential, and the
/// list query it builds actually running.
/// Needs PostgreSQL running (same setup as MetadataDbTests). If it is
/// not running, the tests fail with a clear message telling you to
/// start it. The checks run as the limited museengine_test_app role,
/// never as a superuser.
/// </summary>
public sealed class DataResolverDbTests : IAsyncLifetime
{
    private const string AppRole = "museengine_test_app";
    private const string AppRolePassword = "museengine_test_app";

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
            GRANT SELECT ON named_credentials TO museengine_test_app;
            GRANT USAGE, SELECT ON SEQUENCE metadata_field_seq TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        const string email = "resolver-user@example.com";
        await using (var tenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2)", admin))
        {
            tenant.Parameters.AddWithValue(tenantId);
            tenant.Parameters.AddWithValue("DataResolver Test Tenant");
            await tenant.ExecuteNonQueryAsync();
        }

        // The test user is the tenant superadmin, so the first-admin
        // bootstrap applies to the credential gate.
        await using (var user = new NpgsqlCommand(
            "INSERT INTO users (tenant_id, id, email, password_hash, status, is_tenant_superadmin) VALUES ($1, $2, $3, $4, 'active', true)",
            admin))
        {
            user.Parameters.AddWithValue(tenantId);
            user.Parameters.AddWithValue(userId);
            user.Parameters.AddWithValue(email);
            user.Parameters.AddWithValue(PasswordHasher.Hash("correct-password-1"));
            await user.ExecuteNonQueryAsync();
        }

        await using (var directory = new NpgsqlCommand(
            "INSERT INTO user_directory (email, tenant_id, user_id) VALUES ($1, $2, $3)", admin))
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
        await using var delete = new NpgsqlCommand(
            """
            DELETE FROM record_index WHERE tenant_id = $1;
            DELETE FROM records WHERE tenant_id = $1;
            DELETE FROM metadata_dependencies WHERE tenant_id = $1;
            DELETE FROM field_set_members WHERE tenant_id = $1;
            DELETE FROM field_sets WHERE tenant_id = $1;
            DELETE FROM fields WHERE tenant_id = $1;
            DELETE FROM objects WHERE tenant_id = $1;
            DELETE FROM named_credentials WHERE tenant_id = $1;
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

    private TenantContext Context => new(tenantId, userId, TenantContext.PlatformAudience);

    private IDataResolver Resolver() => new global::Platform.DataResolver.DataResolver(
        new TenantConnectionFactory(AppConnectionString),
        new DbMetadataStore(),
        Permissions());

    private MetadataService Metadata() => new(
        new TenantConnectionFactory(AppConnectionString),
        new DbMetadataStore(),
        Permissions(),
        new AuditLogWriter());

    private PermissionService Permissions() => new(
        new TenantConnectionFactory(AppConnectionString),
        new DbPermissionStore(),
        new EffectivePermissionCache(new RedisCache(new RedisOptions(""))),
        new AuditLogWriter());

    private CompanySettingService CompanySetting() => new(
        new TenantConnectionFactory(AppConnectionString),
        new DbMetadataStore(),
        Permissions(),
        new AuditLogWriter());

    /// <summary>Grants the test user full record access on the given objects, on one base profile, so record tests can run.</summary>
    private async Task GrantRecordAccessAsync(params string[] objectApiNames)
    {
        var permissionService = Permissions();
        var setId = await permissionService.CreatePermissionSetAsync(Context, "Resolver Test Profile", "", isBaseProfile: true);
        foreach (var objectApiName in objectApiNames)
        {
            await permissionService.SetObjectPermissionsAsync(Context, setId, objectApiName,
                new ObjectPermissions(CanRead: true, CanCreate: true, CanEdit: true, CanDelete: true, ViewAll: false, ModifyAll: false));
        }
        await permissionService.AssignPermissionSetAsync(Context, userId, setId);

        var metadata = Metadata();
        foreach (var objectApiName in objectApiNames)
        {
            foreach (var field in await metadata.ListFieldsAsync(Context, objectApiName))
            {
                await permissionService.SetFieldPermissionsAsync(Context, setId, objectApiName, field.ApiName,
                    new FieldPermissions(CanRead: true, CanEdit: true));
            }
        }
    }

    private static Dictionary<string, JsonElement> Values(params (string ApiName, object? Value)[] pairs)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (apiName, value) in pairs)
        {
            result[apiName] = JsonSerializer.SerializeToElement(value);
        }
        return result;
    }

    /// <summary>Sale -> Item (lookup) -> categoryname, with read access on both objects.</summary>
    private async Task<(Guid SaleId, Guid ItemId)> SeedSaleWithItemAsync()
    {
        var metadata = Metadata();
        await metadata.CreateObjectAsync(Context, "Item");
        await metadata.CreateFieldAsync(Context, "item", "Category Name", "text",
            required: false, isUnique: false, indexed: false, lookupObjectApiName: null, picklistValues: null, isSecret: false);
        await metadata.CreateObjectAsync(Context, "Sale");
        await metadata.CreateFieldAsync(Context, "sale", "Item", "lookup",
            required: false, isUnique: false, indexed: false, lookupObjectApiName: "item", picklistValues: null, isSecret: false);
        await metadata.CreateFieldAsync(Context, "sale", "Total", "number",
            required: false, isUnique: false, indexed: false, lookupObjectApiName: null, picklistValues: null, isSecret: false);
        await GrantRecordAccessAsync("item", "sale");

        var item = await metadata.CreateRecordAsync(Context, "item", Values(("name", "Coffee"), ("category_name", "Beverages")));
        var sale = await metadata.CreateRecordAsync(Context, "sale", Values(("name", "First Sale"), ("item", item.Id.ToString()), ("total", 12.5m)));
        return (sale.Id, item.Id);
    }

    [Fact]
    public async Task CheckPath_WalksLookupChain()
    {
        await SeedSaleWithItemAsync();
        var resolver = Resolver();

        var resolved = await resolver.CheckPathAsync(Context, "@sale.item.categoryname");

        Assert.Equal("sale", resolved.RootObject!.ApiName);
        Assert.Equal(2, resolved.Steps.Count);
        Assert.Equal("item", resolved.Steps[0].Field.ApiName);
        Assert.Equal("item", resolved.Steps[0].LookupTarget!.ApiName);
        Assert.Equal("categoryname", resolved.Steps[1].Field.ApiName);
        Assert.Equal("categoryname", resolved.LeafField!.ApiName);
        Assert.Equal("text", resolved.LeafField.Type);
        Assert.False(resolved.IsTenant);
    }

    [Fact]
    public async Task ResolveValue_ReturnsRelatedField_AndLookupId_AndNumber()
    {
        var (saleId, itemId) = await SeedSaleWithItemAsync();
        var resolver = Resolver();

        Assert.Equal("Beverages", await resolver.ResolveValueAsync(Context, "@sale.item.categoryname", saleId));
        Assert.Equal(itemId, await resolver.ResolveValueAsync(Context, "@sale.item", saleId));
        Assert.Equal(12.5m, Convert.ToDecimal(await resolver.ResolveValueAsync(Context, "@sale.total", saleId)));
    }

    [Fact]
    public async Task ResolveValue_DeletedRecord_ReturnsNull()
    {
        var (saleId, _) = await SeedSaleWithItemAsync();
        await Metadata().DeleteRecordAsync(Context, "sale", saleId);
        var resolver = Resolver();

        Assert.Null(await resolver.ResolveValueAsync(Context, "@sale.total", saleId));
    }

    [Fact]
    public async Task CheckPath_UnknownField_Throws()
    {
        await SeedSaleWithItemAsync();
        var resolver = Resolver();

        await Assert.ThrowsAsync<DataResolverException>(() =>
            resolver.CheckPathAsync(Context, "@sale.nope"));
    }

    [Fact]
    public async Task CheckPath_NonLookupHop_Throws()
    {
        await SeedSaleWithItemAsync();
        var resolver = Resolver();

        await Assert.ThrowsAsync<DataResolverException>(() =>
            resolver.CheckPathAsync(Context, "@sale.total.something"));
    }

    [Fact]
    public async Task CheckPath_WithoutPermission_Throws()
    {
        var metadata = Metadata();
        await metadata.CreateObjectAsync(Context, "Private");
        await metadata.CreateFieldAsync(Context, "private", "Note", "text",
            required: false, isUnique: false, indexed: false, lookupObjectApiName: null, picklistValues: null, isSecret: false);
        var resolver = Resolver();

        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            resolver.CheckPathAsync(Context, "@private.note"));
    }

    [Fact]
    public async Task CheckPath_SecretField_IsRefused()
    {
        var metadata = Metadata();
        await metadata.CreateObjectAsync(Context, "Sale");
        await metadata.CreateFieldAsync(Context, "sale", "Pin Code", "secret",
            required: false, isUnique: false, indexed: false, lookupObjectApiName: null, picklistValues: null, isSecret: true);
        await GrantRecordAccessAsync("sale");
        var resolver = Resolver();

        await Assert.ThrowsAsync<DataResolverException>(() =>
            resolver.CheckPathAsync(Context, "@sale.pin_code"));
    }

    [Fact]
    public async Task ResolveValue_Tenant_ReturnsCompanyName()
    {
        await CompanySetting().GetTenantAsync(Context);
        var resolver = Resolver();

        Assert.Equal("DataResolver Test Tenant", await resolver.ResolveValueAsync(Context, "@tenant.name"));
    }

    [Fact]
    public async Task ResolveMany_ThreePathsOnSameObject_ReturnsAllValues()
    {
        var (saleId, itemId) = await SeedSaleWithItemAsync();
        await using var admin = await OpenAdminConnectionAsync();
        await using var insert = new NpgsqlCommand(
            "INSERT INTO named_credentials (tenant_id, api_name, label, auth_type, endpoint_url) VALUES ($1, 'uber', 'Uber', 'api_key', 'https://api.uber.com')",
            admin);
        insert.Parameters.AddWithValue(tenantId);
        await insert.ExecuteNonQueryAsync();
        var resolver = Resolver();

        // One call for a whole page: two fields on the sale, one
        // through the lookup, plus the tenant name from the single
        // tenant row — and the credential descriptor from its one
        // small query. The values are the same as resolving each
        // path on its own.
        await CompanySetting().GetTenantAsync(Context);
        var values = await resolver.ResolveManyAsync(Context,
            ["@sale.total", "@sale.item.categoryname", "@sale.item", "@tenant.name", "@credential.uber"],
            saleId);

        Assert.Equal(12.5m, Convert.ToDecimal(values["@sale.total"]!));
        Assert.Equal("Beverages", values["@sale.item.categoryname"]);
        Assert.Equal(itemId, values["@sale.item"]);
        Assert.Equal("DataResolver Test Tenant", values["@tenant.name"]);
        Assert.IsType<ResolvedCredential>(values["@credential.uber"]);
    }

    [Fact]
    public async Task ResolveMany_MissingRecord_ResolvesToNull()
    {
        var (saleId, _) = await SeedSaleWithItemAsync();
        await Metadata().DeleteRecordAsync(Context, "sale", saleId);
        var resolver = Resolver();

        var values = await resolver.ResolveManyAsync(Context, ["@sale.total", "@sale.item.categoryname"], saleId);

        Assert.Null(values["@sale.total"]);
        Assert.Null(values["@sale.item.categoryname"]);
    }

    [Fact]
    public async Task ResolveCredentialField_ReadsDescriptorField_AndRefusesSecrets()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await using var insert = new NpgsqlCommand(
            "INSERT INTO named_credentials (tenant_id, api_name, label, auth_type, endpoint_url) VALUES ($1, 'uber', 'Uber', 'api_key', 'https://api.uber.com')",
            admin);
        insert.Parameters.AddWithValue(tenantId);
        await insert.ExecuteNonQueryAsync();
        var resolver = Resolver();

        // A credential acts as a read-only system object: its
        // descriptor fields read like @tenant.name.
        Assert.Equal("Uber", await resolver.ResolveValueAsync(Context, "@credential.uber.label"));
        Assert.Equal("api_key", await resolver.ResolveValueAsync(Context, "@credential.uber.auth_type"));
        Assert.Equal("https://api.uber.com", await resolver.ResolveValueAsync(Context, "@credential.uber.endpoint_url"));
        Assert.Equal("uber", await resolver.ResolveValueAsync(Context, "@credential.uber.api_name"));

        var checkedField = await resolver.CheckPathAsync(Context, "@credential.uber.label");
        Assert.True(checkedField.IsCredential);

        // Secrets and OAuth settings are never a readable field.
        await Assert.ThrowsAsync<DataResolverException>(() =>
            resolver.ResolveValueAsync(Context, "@credential.uber.client_secret"));
        await Assert.ThrowsAsync<DataResolverException>(() =>
            resolver.ResolveValueAsync(Context, "@credential.uber.api_key"));
        await Assert.ThrowsAsync<DataResolverException>(() =>
            resolver.CheckPathAsync(Context, "@credential.uber.client_secret"));
    }

    [Fact]
    public async Task ResolveCredential_ReturnsDescriptor_AndCheckPath_Works()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await using var insert = new NpgsqlCommand(
            "INSERT INTO named_credentials (tenant_id, api_name, label, auth_type, endpoint_url) VALUES ($1, 'uber', 'Uber', 'api_key', 'https://api.uber.com')",
            admin);
        insert.Parameters.AddWithValue(tenantId);
        await insert.ExecuteNonQueryAsync();
        var resolver = Resolver();

        var credential = await resolver.ResolveCredentialAsync(Context, "@credential.uber");
        Assert.Equal("uber", credential.ApiName);
        Assert.Equal("Uber", credential.Label);
        Assert.Equal("https://api.uber.com", credential.EndpointUrl);

        var checkedPath = await resolver.CheckPathAsync(Context, "@credential.uber");
        Assert.True(checkedPath.IsCredential);
        Assert.Equal("uber", checkedPath.Credential!.ApiName);

        await Assert.ThrowsAsync<DataResolverException>(() =>
            resolver.ResolveCredentialAsync(Context, "@credential.nope"));
    }

    [Fact]
    public async Task ResolveCredential_OrdinaryUserDeniedWhileNobodyHoldsIt()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await using var insert = new NpgsqlCommand(
            "INSERT INTO named_credentials (tenant_id, api_name, label, auth_type, endpoint_url) VALUES ($1, 'uber', 'Uber', 'api_key', 'https://api.uber.com')",
            admin);
        insert.Parameters.AddWithValue(tenantId);
        await insert.ExecuteNonQueryAsync();

        // An ordinary user in the same tenant, with nobody holding
        // manage_credentials: the credential gate is for the tenant
        // superadmin only, so they are refused.
        var ordinaryUserId = Guid.NewGuid();
        await using (var user = new NpgsqlCommand(
            "INSERT INTO users (tenant_id, id, email, password_hash, status) VALUES ($1, $2, $3, $4, 'active')",
            admin))
        {
            user.Parameters.AddWithValue(tenantId);
            user.Parameters.AddWithValue(ordinaryUserId);
            user.Parameters.AddWithValue("resolver-ordinary@example.com");
            user.Parameters.AddWithValue(PasswordHasher.Hash("correct-password-1"));
            await user.ExecuteNonQueryAsync();
        }
        var ordinaryContext = new TenantContext(tenantId, ordinaryUserId, TenantContext.PlatformAudience);

        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            Resolver().ResolveCredentialAsync(ordinaryContext, "@credential.uber"));
    }

    [Fact]
    public async Task BuildListQuery_Runs_AndReturnsRows()
    {
        var (saleId, _) = await SeedSaleWithItemAsync();
        var resolver = Resolver();

        var query = await resolver.BuildListQueryAsync(Context, "@sale.item.categoryname", limit: 20, offset: 0);

        await using var connection = await new TenantConnectionFactory(AppConnectionString).CreateTenantConnectionAsync(Context);
        await using var command = new NpgsqlCommand(query.Sql, connection.Connection, connection.Transaction);
        foreach (var parameter in query.Parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        }
        var values = new List<(Guid Id, string Name, string? Value)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            values.Add((reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        }

        var row = Assert.Single(values);
        Assert.Equal(saleId, row.Id);
        Assert.Equal("First Sale", row.Name);
        Assert.Equal("Beverages", row.Value);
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
                "PostgreSQL is not reachable, so the database resolver tests cannot run. " +
                "Start PostgreSQL and set MUSEENGINE_TEST_CONNECTION_STRING to run them. " +
                $"Underlying error: {ex.Message}", ex);
        }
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
