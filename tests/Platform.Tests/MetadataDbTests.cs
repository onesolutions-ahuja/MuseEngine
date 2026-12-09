using System.Text.Json;
using Npgsql;
using Platform.Infrastructure;
using Platform.Infrastructure.Redis;
using Platform.Modules.Identity;
using Platform.Modules.Metadata;
using Platform.Modules.Security;

namespace Platform.Tests;

/// <summary>
/// Module 2 against real PostgreSQL: migration 004, RLS on the new
/// tables, objects/fields with auto API names and storage keys, records
/// stored as JSONB keyed by storage key, unique and lookup rules, and
/// the unsafe-delete lock (including old saved versions).
/// Needs PostgreSQL running (same setup as LoginTests). If it is not
/// running, the tests fail with a clear message telling you to start
/// it. The RLS checks run as the limited museengine_test_app role,
/// never as a superuser.
/// </summary>
public sealed class MetadataDbTests : IAsyncLifetime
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
            GRANT USAGE, SELECT ON SEQUENCE metadata_field_seq TO museengine_test_app;
            """,
            admin);
        await createRole.ExecuteNonQueryAsync();

        tenantId = Guid.NewGuid();
        userId = Guid.NewGuid();
        const string email = "metadata-user@example.com";
        await using (var tenant = new NpgsqlCommand(
            "INSERT INTO tenants (id, name) VALUES ($1, $2)", admin))
        {
            tenant.Parameters.AddWithValue(tenantId);
            tenant.Parameters.AddWithValue("Metadata Test Tenant");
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

    private MetadataService Metadata() => new(
        new TenantConnectionFactory(AppConnectionString),
        new DbMetadataStore(),
        new PermissionService(
            new TenantConnectionFactory(AppConnectionString),
            new DbPermissionStore(),
            new EffectivePermissionCache(new RedisCache(new RedisOptions(""))),
            new AuditLogWriter()),
        new AuditLogWriter());

    private PermissionService Permissions() => new(
        new TenantConnectionFactory(AppConnectionString),
        new DbPermissionStore(),
        new EffectivePermissionCache(new RedisCache(new RedisOptions(""))),
        new AuditLogWriter());

    /// <summary>Grants the test user full record access on one object, so record tests can run.</summary>
    private async Task GrantRecordAccessAsync(string objectApiName)
    {
        var permissionService = Permissions();
        var setId = await permissionService.CreatePermissionSetAsync(Context, "Metadata Test Profile", "", isBaseProfile: true);
        await permissionService.SetObjectPermissionsAsync(Context, setId, objectApiName,
            new ObjectPermissions(CanRead: true, CanCreate: true, CanEdit: true, CanDelete: true, ViewAll: false, ModifyAll: false));
        await permissionService.AssignPermissionSetAsync(Context, userId, setId);

        var metadata = Metadata();
        foreach (var field in await metadata.ListFieldsAsync(Context, objectApiName))
        {
            await permissionService.SetFieldPermissionsAsync(Context, setId, objectApiName, field.ApiName,
                new FieldPermissions(CanRead: true, CanEdit: true));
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

    [Fact]
    public async Task Migration004_CreatesMetadataTables_WithRlsForced()
    {
        await using var admin = await OpenAdminConnectionAsync();
        await using var check = new NpgsqlCommand(
            """
            SELECT relname FROM pg_class
            WHERE relname IN ('objects', 'fields', 'field_sets', 'field_set_members',
                              'records', 'record_index', 'metadata_dependencies')
              AND relrowsecurity AND relforcerowsecurity
            """,
            admin);
        var found = new List<string>();
        await using var reader = await check.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            found.Add(reader.GetString(0));
        }
        Assert.Equal(7, found.Count);
    }

    [Fact]
    public async Task CreateObject_GeneratesApiName_AndNameField()
    {
        var metadata = Metadata();
        var created = await metadata.CreateObjectAsync(Context, "Sale Item");

        Assert.Equal("sale_item", created.ApiName);
        Assert.NotNull(created.NameFieldId);

        var fields = await metadata.ListFieldsAsync(Context, "sale_item");
        var nameField = Assert.Single(fields);
        Assert.Equal("name", nameField.ApiName);
        Assert.Equal("Name", nameField.Label);
        Assert.True(nameField.Required);
        Assert.StartsWith("f_", nameField.StorageKey);
    }

    [Fact]
    public async Task CreateObject_ReservedName_IsRefused()
    {
        var metadata = Metadata();
        await Assert.ThrowsAsync<InvalidOperationException>(() => metadata.CreateObjectAsync(Context, "Tenant"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => metadata.CreateObjectAsync(Context, "Credential"));
        await metadata.CreateObjectAsync(Context, "Sale Item");
        await Assert.ThrowsAsync<InvalidOperationException>(() => metadata.CreateObjectAsync(Context, "Sale Item"));
    }

    [Fact]
    public async Task CreateField_ApiNameFromLabel_AndStorageKey()
    {
        var metadata = Metadata();
        await metadata.CreateObjectAsync(Context, "Sale");
        var field = await metadata.CreateFieldAsync(Context, "sale", "Category Name", "text",
            required: false, isUnique: false, indexed: true, lookupObjectApiName: null, picklistValues: null, isSecret: false);

        Assert.Equal("category_name", field.ApiName);
        Assert.StartsWith("f_", field.StorageKey);
        Assert.True(field.Indexed);

        await Assert.ThrowsAsync<InvalidOperationException>(() => metadata.CreateFieldAsync(Context, "sale", "Weight", "kilograms",
            required: false, isUnique: false, indexed: false, lookupObjectApiName: null, picklistValues: null, isSecret: false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => metadata.CreateFieldAsync(Context, "sale", "Status", "picklist",
            required: false, isUnique: false, indexed: false, lookupObjectApiName: null, picklistValues: [], isSecret: false));
    }

    [Fact]
    public async Task CreateRecord_ReadBack_ByApiName_SecretOmitted()
    {
        var metadata = Metadata();
        await metadata.CreateObjectAsync(Context, "Sale");
        await metadata.CreateFieldAsync(Context, "sale", "Price", "number",
            required: true, isUnique: false, indexed: false, lookupObjectApiName: null, picklistValues: null, isSecret: false);
        await metadata.CreateFieldAsync(Context, "sale", "Pin Code", "secret",
            required: false, isUnique: false, indexed: false, lookupObjectApiName: null, picklistValues: null, isSecret: true);
        await GrantRecordAccessAsync("sale");

        var created = await metadata.CreateRecordAsync(Context, "sale", Values(
            ("name", "First Sale"), ("price", 42.5m), ("pin_code", "1234")));

        Assert.Equal("First Sale", created.Name);
        Assert.Equal(42.5m, Convert.ToDecimal(created.Values["price"]));
        // Secret values are stored but never returned.
        Assert.DoesNotContain("pin_code", created.Values.Keys);

        var read = await metadata.GetRecordAsync(Context, "sale", created.Id);
        Assert.Equal(created.Id, read.Id);
        Assert.Equal(42.5m, Convert.ToDecimal(read.Values["price"]));
        Assert.DoesNotContain("pin_code", read.Values.Keys);
    }

    [Fact]
    public async Task UniqueField_BlocksDuplicate()
    {
        var metadata = Metadata();
        await metadata.CreateObjectAsync(Context, "Sale");
        await metadata.CreateFieldAsync(Context, "sale", "SKU", "text",
            required: true, isUnique: true, indexed: false, lookupObjectApiName: null, picklistValues: null, isSecret: false);
        await GrantRecordAccessAsync("sale");

        await metadata.CreateRecordAsync(Context, "sale", Values(("name", "One"), ("sku", "A-1")));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            metadata.CreateRecordAsync(Context, "sale", Values(("name", "Two"), ("sku", "A-1"))));
    }

    [Fact]
    public async Task LookupField_RequiresExistingTarget_ThenWorks()
    {
        var metadata = Metadata();
        await metadata.CreateObjectAsync(Context, "Item");
        await GrantRecordAccessAsync("item");
        var item = await metadata.CreateRecordAsync(Context, "item", Values(("name", "Bottle")));

        await metadata.CreateObjectAsync(Context, "Sale");
        await metadata.CreateFieldAsync(Context, "sale", "Item", "lookup",
            required: false, isUnique: false, indexed: false, lookupObjectApiName: "item", picklistValues: null, isSecret: false);
        await GrantRecordAccessAsync("sale");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            metadata.CreateRecordAsync(Context, "sale", Values(("name", "Bad"), ("item", Guid.NewGuid().ToString()))));

        var created = await metadata.CreateRecordAsync(Context, "sale", Values(("name", "Good"), ("item", item.Id.ToString())));
        Assert.Equal(item.Id.ToString(), created.Values["item"]!.ToString());
    }

    [Fact]
    public async Task DeleteField_BlockedWhenUsedByOldVersion_ListsConsumer()
    {
        var metadata = Metadata();
        await metadata.CreateObjectAsync(Context, "Sale");
        var field = await metadata.CreateFieldAsync(Context, "sale", "Price", "number",
            required: false, isUnique: false, indexed: false, lookupObjectApiName: null, picklistValues: null, isSecret: false);

        // An old saved version (v0, the protected installed version)
        // uses the field, so deleting it must be refused.
        await metadata.RecordDependencyAsync(Context, "app_version", Guid.NewGuid(), 0, "Orders App", "sale", "price");

        var error = await Assert.ThrowsAsync<FieldInUseException>(() =>
            metadata.DeleteFieldAsync(Context, "sale", "price"));
        Assert.Contains("Orders App", error.Message);
        Assert.Contains("v0", error.Message);
        Assert.Single(error.UsedBy);

        var usage = await metadata.GetFieldUsageAsync(Context, "sale", "price");
        Assert.Single(usage);
        Assert.Equal("Orders App", usage[0].ConsumerLabel);
    }

    [Fact]
    public async Task RenameFieldApiName_BlockedWhenUsed_AllowedWhenUnused()
    {
        var metadata = Metadata();
        await metadata.CreateObjectAsync(Context, "Sale");
        await metadata.CreateFieldAsync(Context, "sale", "Price", "number",
            required: false, isUnique: false, indexed: false, lookupObjectApiName: null, picklistValues: null, isSecret: false);
        await metadata.CreateFieldAsync(Context, "sale", "Note", "text",
            required: false, isUnique: false, indexed: false, lookupObjectApiName: null, picklistValues: null, isSecret: false);
        await metadata.RecordDependencyAsync(Context, "app_version", Guid.NewGuid(), 2, "Orders App", "sale", "price");

        await Assert.ThrowsAsync<FieldInUseException>(() =>
            metadata.RenameFieldApiNameAsync(Context, "sale", "price", "amount"));

        var renamed = await metadata.RenameFieldApiNameAsync(Context, "sale", "note", "remark");
        Assert.Equal("remark", renamed.ApiName);
    }

    [Fact]
    public async Task DeleteField_AllowedWhenUnused_RemovesIt()
    {
        var metadata = Metadata();
        await metadata.CreateObjectAsync(Context, "Sale");
        await metadata.CreateFieldAsync(Context, "sale", "Note", "text",
            required: false, isUnique: false, indexed: false, lookupObjectApiName: null, picklistValues: null, isSecret: false);
        await metadata.DeleteFieldAsync(Context, "sale", "note");

        var fields = await metadata.ListFieldsAsync(Context, "sale");
        Assert.DoesNotContain(fields, f => f.ApiName == "note");
    }

    [Fact]
    public async Task RecordRead_DeniedWithoutPermissions()
    {
        var metadata = Metadata();
        await metadata.CreateObjectAsync(Context, "Sale");
        await GrantRecordAccessAsync("sale");
        var record = await metadata.CreateRecordAsync(Context, "sale", Values(("name", "One")));

        // A second user in the same tenant with no permission sets
        // must not be able to read the record at all.
        var otherContext = new TenantContext(tenantId, Guid.NewGuid(), TenantContext.PlatformAudience);
        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            metadata.GetRecordAsync(otherContext, "sale", record.Id));
    }

    [Fact]
    public async Task ListRecords_FilterOnIndexedField()
    {
        var metadata = Metadata();
        await metadata.CreateObjectAsync(Context, "Sale");
        await metadata.CreateFieldAsync(Context, "sale", "Status", "picklist",
            required: false, isUnique: false, indexed: true, lookupObjectApiName: null,
            picklistValues: ["Open", "Paid"], isSecret: false);
        await metadata.CreateFieldAsync(Context, "sale", "Price", "number",
            required: false, isUnique: false, indexed: false, lookupObjectApiName: null, picklistValues: null, isSecret: false);
        await GrantRecordAccessAsync("sale");

        await metadata.CreateRecordAsync(Context, "sale", Values(("name", "One"), ("status", "Open")));
        await metadata.CreateRecordAsync(Context, "sale", Values(("name", "Two"), ("status", "Paid")));
        await metadata.CreateRecordAsync(Context, "sale", Values(("name", "Three"), ("status", "Open")));

        var page = await metadata.ListRecordsAsync(Context, "sale",
            new Dictionary<string, string> { ["status"] = "Open" },
            sortField: null, sortDescending: false, page: 1, pageSize: 20);
        Assert.Equal(2, page.TotalCount);
        Assert.Equal(2, page.Records.Count);

        // A filter on a field that is not indexed is refused, not
        // silently turned into a full scan. (The auto Name field is
        // indexed, so the plain Price field is used for this check.)
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            metadata.ListRecordsAsync(Context, "sale",
                new Dictionary<string, string> { ["price"] = "10" },
                sortField: null, sortDescending: false, page: 1, pageSize: 20));
    }

    [Fact]
    public async Task FieldSet_CreateAddAndList()
    {
        var metadata = Metadata();
        await metadata.CreateObjectAsync(Context, "Sale");
        var price = await metadata.CreateFieldAsync(Context, "sale", "Price", "number",
            required: false, isUnique: false, indexed: false, lookupObjectApiName: null, picklistValues: null, isSecret: false);
        var set = await metadata.CreateFieldSetAsync(Context, "sale", "Checkout Fields");
        await metadata.AddFieldToFieldSetAsync(Context, "sale", set.Id, price.Id, position: 0);

        var sets = await metadata.ListFieldSetsAsync(Context, "sale");
        var found = Assert.Single(sets);
        Assert.Equal("checkout_fields", found.ApiName);
        Assert.Single(found.Fields);
        Assert.Equal("price", found.Fields[0].ApiName);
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
