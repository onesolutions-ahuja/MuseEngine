using System.Globalization;
using System.Text.Json;
using Npgsql;
using Platform.Infrastructure;
using Platform.Modules.Metadata;
using Platform.Modules.Security;

namespace Platform.Modules.CompanySetting;

/// <summary>
/// Module 6 — Company Setting.
/// <para/>
/// Company Setting is just a table, like an object, and it can never
/// be deleted. It is the @tenant system object: one objects row per
/// tenant (api_name "tenant", is_system, is_deletable false) and one
/// record in the shared records table. Basics: tenant name, tenant id,
/// tax number. The tenant adds as many custom fields as they want
/// through the Object Manager (Module 2), and App Studio calls them
/// as @tenant.newfield, @tenant.logo, @tenant.name.
/// <para/>
/// Where the data lives:
/// - The company name also lives in the global tenants table. That
///   table is the source of truth for the name; the tenant record
///   mirrors it. Editing the name in Company Setting writes both.
/// - The tenant id field holds the tenant's UUID as text. It is set
///   by the platform when the record is created and can never be
///   changed by a user.
/// - Custom field values live in records.data as JSONB keyed by the
///   field's storage key (f_17), exactly like any other object.
/// <para/>
/// Permissions (Module 4, in the data layer):
/// - Read: any logged-in user of the tenant. It is the tenant's own
///   company information, and row-level security already confines
///   every query to the caller's own tenant.
/// - Edit: the manage_company_setting system permission. Until anyone
///   in the tenant holds it, only the tenant superadmin may edit
///   (first-admin bootstrap, the same shape as manage_users and
///   manage_objects). Any other signed-in user is refused.
/// - Adding, renaming or deleting fields on the tenant object is an
///   Object Manager job, not a Company Setting job: it goes through
///   the normal MetadataEndpoints, gated on manage_objects, and the
///   unsafe-delete lock applies there too.
/// </summary>
public interface ICompanySettingService
{
    /// <summary>Gets the tenant's Company Setting, creating the tenant object and its record first if they do not exist yet.</summary>
    Task<TenantSetting> GetTenantAsync(TenantContext tenant, CancellationToken cancellationToken = default);

    /// <summary>Updates the tenant's Company Setting. Values are keyed by field API name. The tenant_id field cannot be changed.</summary>
    Task<TenantSetting> UpdateTenantAsync(TenantContext tenant, IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken = default);

    /// <summary>Lists the fields on the @tenant object, so App Studio can offer @tenant.* bindings.</summary>
    Task<IReadOnlyList<TenantFieldInfo>> ListFieldsAsync(TenantContext tenant, CancellationToken cancellationToken = default);

    /// <summary>The @tenant object definition, for the Data Resolver and App Studio. Also ensures the object exists.</summary>
    Task<ObjectDefinition> GetTenantObjectAsync(TenantContext tenant, CancellationToken cancellationToken = default);

    /// <summary>Always refuses: the tenant object can never be deleted.</summary>
    Task DeleteTenantObjectAsync(TenantContext tenant, CancellationToken cancellationToken = default);
}

public sealed class CompanySettingService : ICompanySettingService
{
    /// <summary>The @tenant root. Reserved: no custom object may use this API name.</summary>
    public const string TenantObjectApiName = "tenant";

    /// <summary>The company name. Also the object's Name field, and mirrored in the global tenants table.</summary>
    public const string NameFieldApiName = "name";

    /// <summary>The tenant's id, as text. Set by the platform, never by a user.</summary>
    public const string TenantIdFieldApiName = "tenant_id";

    /// <summary>The company tax number. Plain text, optional.</summary>
    public const string TaxNumberFieldApiName = "tax_number";

    /// <summary>System permission that allows editing Company Setting.</summary>
    public const string ManageCompanySettingPermission = "manage_company_setting";

    private readonly ITenantConnectionFactory connectionFactory;
    private readonly IMetadataStore store;
    private readonly IPermissionService permissions;
    private readonly IAuditLogWriter auditLog;

    public CompanySettingService(
        ITenantConnectionFactory connectionFactory,
        IMetadataStore store,
        IPermissionService permissions,
        IAuditLogWriter auditLog)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(auditLog);
        this.connectionFactory = connectionFactory;
        this.store = store;
        this.permissions = permissions;
        this.auditLog = auditLog;
    }

    public async Task<TenantSetting> GetTenantAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var ensured = await EnsureAsync(connection, tenant, cancellationToken);
        var setting = ToTenantSetting(tenant, ensured.Fields, ensured.RecordId, ensured.Name, ensured.DataJson);
        await connection.CommitAsync(cancellationToken);
        return setting;
    }

    public async Task<TenantSetting> UpdateTenantAsync(TenantContext tenant, IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken = default)
    {
        await RequireEditPermissionAsync(tenant, cancellationToken);
        var ensured = await EnsureForUpdateAsync(tenant, values, cancellationToken);
        return ensured;
    }

    public async Task<IReadOnlyList<TenantFieldInfo>> ListFieldsAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var ensured = await EnsureAsync(connection, tenant, cancellationToken);
        var fields = ensured.Fields.Select(ToFieldInfo).ToList();
        await connection.CommitAsync(cancellationToken);
        return fields;
    }

    public async Task<ObjectDefinition> GetTenantObjectAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var ensured = await EnsureAsync(connection, tenant, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return ensured.Object;
    }

    public Task DeleteTenantObjectAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        throw new ObjectInUseException(
            "The tenant object (Company Setting) is a system object and cannot be deleted.");
    }

    // ------------------------------------------------------------ ensure

    private sealed record EnsuredTenant(
        ObjectDefinition Object,
        IReadOnlyList<FieldDefinition> Fields,
        Guid RecordId,
        string Name,
        string DataJson);

    /// <summary>
    /// Creates the tenant object, its base fields and its single
    /// record when they do not exist yet, and keeps the name and
    /// tenant id in step with the global tenants table. Everything
    /// happens inside the caller's transaction; the caller commits.
    /// </summary>
    private async Task<EnsuredTenant> EnsureAsync(TenantConnection connection, TenantContext tenant, CancellationToken cancellationToken)
    {
        var tenantName = await ReadTenantNameAsync(connection, tenant.TenantId, cancellationToken);

        var definition = await store.GetObjectByApiNameAsync(connection, TenantObjectApiName, cancellationToken);
        if (definition is null)
        {
            // The tenant object is the one exception to the reserved-name
            // rule: users can never create an object called "tenant"
            // (ApiNames refuses it, and the objects CHECK refuses it for
            // custom objects), but the platform creates the system object
            // itself, through the store, which takes the API name as-is.
            // is_system must be set on the INSERT itself: the CHECK only
            // allows a reserved name when is_system is already true.
            var objectId = await store.CreateObjectAsync(connection, TenantObjectApiName, "Tenant", cancellationToken, isSystem: true);

            var nameKey = await store.NextStorageKeyAsync(connection, cancellationToken);
            var nameFieldId = await store.CreateFieldAsync(connection, objectId, NameFieldApiName, "Name", "text", nameKey,
                required: true, isUnique: false, indexed: true, lookupObjectId: null, picklistValues: [], isSecret: false, cancellationToken);
            await store.SetObjectNameFieldAsync(connection, objectId, nameFieldId, cancellationToken);

            var tenantIdKey = await store.NextStorageKeyAsync(connection, cancellationToken);
            await store.CreateFieldAsync(connection, objectId, TenantIdFieldApiName, "Tenant Id", "text", tenantIdKey,
                required: true, isUnique: true, indexed: true, lookupObjectId: null, picklistValues: [], isSecret: false, cancellationToken);

            var taxKey = await store.NextStorageKeyAsync(connection, cancellationToken);
            await store.CreateFieldAsync(connection, objectId, TaxNumberFieldApiName, "Tax Number", "text", taxKey,
                required: false, isUnique: false, indexed: false, lookupObjectId: null, picklistValues: [], isSecret: false, cancellationToken);

            definition = await store.GetObjectByApiNameAsync(connection, TenantObjectApiName, cancellationToken)
                ?? throw new InvalidOperationException("The tenant object could not be created.");
            await AuditAsync(connection, tenant, "tenant.ensure", "object", definition.Id.ToString(), new { objectApiName = TenantObjectApiName }, cancellationToken);
        }

        var fields = await store.ListFieldsAsync(connection, definition.Id, cancellationToken);

        // Defensive: if an older ensure created the object without one
        // of the base fields, add the missing one now.
        fields = await EnsureBaseFieldsAsync(connection, definition, fields, cancellationToken);

        var rows = await store.ListRecordRowsAsync(connection, definition.Id, [], sort: null, limit: 1, offset: 0, cancellationToken);
        var row = rows.FirstOrDefault();
        if (row.Id == Guid.Empty)
        {
            // First use: one record for this tenant, and only one.
            var initial = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var field in fields)
            {
                initial[field.ApiName] = field.ApiName switch
                {
                    NameFieldApiName => JsonSerializer.SerializeToElement(tenantName),
                    TenantIdFieldApiName => JsonSerializer.SerializeToElement(tenant.TenantId.ToString()),
                    _ => JsonSerializer.SerializeToElement(""),
                };
            }
            var (data, name, indexRows) = BuildStoredForm(fields, initial);
            var recordId = await store.CreateRecordAsync(connection, definition.Id, name, ownerId: null, createdBy: tenant.UserId, dataJson: JsonSerializer.Serialize(data), cancellationToken);
            foreach (var indexRow in indexRows)
            {
                await store.InsertRecordIndexRowAsync(connection, definition.Id, indexRow.FieldId, recordId, indexRow.IsUnique, indexRow.ValText, indexRow.ValNum, indexRow.ValDate, indexRow.ValRef, cancellationToken);
            }
            await AuditAsync(connection, tenant, "tenant.record.create", "record", recordId.ToString(), new { objectApiName = TenantObjectApiName }, cancellationToken);
            return new EnsuredTenant(definition, fields, recordId, name, JsonSerializer.Serialize(data));
        }

        // The record exists: keep the mirrored name and tenant id in
        // step with the global tenants table (tenants is the source of
        // truth for the company name).
        var stored = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row.DataJson) ?? [];
        var needsSync = false;
        var synced = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (stored.TryGetValue(field.StorageKey, out var element))
            {
                synced[field.ApiName] = element;
            }
        }
        if (!synced.TryGetValue(NameFieldApiName, out var storedName)
            || storedName.ValueKind != JsonValueKind.String
            || storedName.GetString() != tenantName)
        {
            synced[NameFieldApiName] = JsonSerializer.SerializeToElement(tenantName);
            needsSync = true;
        }
        if (!synced.TryGetValue(TenantIdFieldApiName, out var storedTenantId)
            || storedTenantId.ValueKind != JsonValueKind.String
            || storedTenantId.GetString() != tenant.TenantId.ToString())
        {
            synced[TenantIdFieldApiName] = JsonSerializer.SerializeToElement(tenant.TenantId.ToString());
            needsSync = true;
        }

        if (!needsSync)
        {
            return new EnsuredTenant(definition, fields, row.Id, row.Name, row.DataJson);
        }

        var (syncedData, syncedName, syncedIndexRows) = BuildStoredForm(fields, synced);
        await store.UpdateRecordDataAsync(connection, definition.Id, row.Id, syncedName, JsonSerializer.Serialize(syncedData), tenant.UserId, cancellationToken);
        await store.DeleteRecordIndexRowsAsync(connection, row.Id, cancellationToken);
        foreach (var indexRow in syncedIndexRows)
        {
            await store.InsertRecordIndexRowAsync(connection, definition.Id, indexRow.FieldId, row.Id, indexRow.IsUnique, indexRow.ValText, indexRow.ValNum, indexRow.ValDate, indexRow.ValRef, cancellationToken);
        }
        return new EnsuredTenant(definition, fields, row.Id, syncedName, JsonSerializer.Serialize(syncedData));
    }

    /// <summary>Adds any base field that is missing (for example the tax_number field on a tenant object created before it existed).</summary>
    private async Task<IReadOnlyList<FieldDefinition>> EnsureBaseFieldsAsync(
        TenantConnection connection, ObjectDefinition definition, IReadOnlyList<FieldDefinition> fields, CancellationToken cancellationToken)
    {
        var byApiName = fields.ToDictionary(f => f.ApiName, StringComparer.Ordinal);
        var changed = false;
        var result = fields.ToList();

        async Task AddBaseField(string apiName, string label, string type, bool required, bool isUnique, bool indexed)
        {
            var storageKey = await store.NextStorageKeyAsync(connection, cancellationToken);
            await store.CreateFieldAsync(connection, definition.Id, apiName, label, type, storageKey,
                required, isUnique, indexed, lookupObjectId: null, picklistValues: [], isSecret: false, cancellationToken);
            changed = true;
        }

        if (!byApiName.ContainsKey(TenantIdFieldApiName))
        {
            await AddBaseField(TenantIdFieldApiName, "Tenant Id", "text", required: true, isUnique: true, indexed: true);
        }
        if (!byApiName.ContainsKey(TaxNumberFieldApiName))
        {
            await AddBaseField(TaxNumberFieldApiName, "Tax Number", "text", required: false, isUnique: false, indexed: false);
        }

        return changed
            ? await store.ListFieldsAsync(connection, definition.Id, cancellationToken)
            : result;
    }

    /// <summary>Update path: ensures the object and record, checks the edit permission, validates and saves the merged values.</summary>
    private async Task<TenantSetting> EnsureForUpdateAsync(TenantContext tenant, IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken)
    {
        // The tenant id is the tenant's identity: it may be sent back
        // unchanged (a client round-tripping the record), but it may
        // never be set to a different value.
        if (values.TryGetValue(TenantIdFieldApiName, out var tenantIdValue)
            && tenantIdValue.ValueKind == JsonValueKind.String
            && tenantIdValue.GetString() != tenant.TenantId.ToString())
        {
            throw new InvalidOperationException("The tenant_id field is set by the platform and cannot be changed.");
        }

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var ensured = await EnsureAsync(connection, tenant, cancellationToken);
        var fields = ensured.Fields;
        var byApiName = fields.ToDictionary(f => f.ApiName, StringComparer.Ordinal);

        foreach (var apiName in values.Keys)
        {
            if (!byApiName.ContainsKey(apiName))
            {
                throw new InvalidOperationException($"Field 'tenant.{apiName}' was not found in this tenant.");
            }
        }

        // Merge: values the caller did not send stay as they are, so a
        // partial update cannot wipe a required field by accident.
        var stored = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(ensured.DataJson) ?? [];
        var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (stored.TryGetValue(field.StorageKey, out var element))
            {
                merged[field.ApiName] = element;
            }
        }
        foreach (var (apiName, value) in values)
        {
            if (apiName == TenantIdFieldApiName)
            {
                continue;
            }
            merged[apiName] = value;
        }

        foreach (var field in fields.Where(f => f.Required))
        {
            if (!merged.TryGetValue(field.ApiName, out var value)
                || value.ValueKind == JsonValueKind.Null
                || (value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString())))
            {
                throw new InvalidOperationException($"Field 'tenant.{field.ApiName}' is required.");
            }
        }

        var (data, name, indexRows) = BuildStoredForm(fields, merged);
        await ValidateLookupsAsync(connection, fields, merged, cancellationToken);

        await store.UpdateRecordDataAsync(connection, ensured.Object.Id, ensured.RecordId, name, JsonSerializer.Serialize(data), tenant.UserId, cancellationToken);
        await store.DeleteRecordIndexRowsAsync(connection, ensured.RecordId, cancellationToken);
        foreach (var indexRow in indexRows)
        {
            await store.InsertRecordIndexRowAsync(connection, ensured.Object.Id, indexRow.FieldId, ensured.RecordId, indexRow.IsUnique, indexRow.ValText, indexRow.ValNum, indexRow.ValDate, indexRow.ValRef, cancellationToken);
        }

        // The company name lives in the global tenants table too:
        // editing it here renames the tenant.
        if (merged.TryGetValue(NameFieldApiName, out var nameValue)
            && nameValue.ValueKind == JsonValueKind.String
            && nameValue.GetString() is { } newName)
        {
            await using var rename = new NpgsqlCommand(
                "UPDATE tenants SET name = $2, updated_at = now() WHERE id = $1",
                connection.Connection, connection.Transaction);
            rename.Parameters.AddWithValue(tenant.TenantId);
            rename.Parameters.AddWithValue(newName);
            await rename.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditAsync(connection, tenant, "tenant.update", "record", ensured.RecordId.ToString(), new { objectApiName = TenantObjectApiName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return ToTenantSetting(tenant, fields, ensured.RecordId, name, JsonSerializer.Serialize(data));
    }

    /// <summary>Editing needs manage_company_setting — unless nobody in the tenant holds it yet and the caller is the tenant superadmin (first-admin bootstrap). Any other signed-in user is refused even while nobody holds it.</summary>
    private async Task RequireEditPermissionAsync(TenantContext tenant, CancellationToken cancellationToken)
    {
        var effective = await permissions.GetEffectivePermissionsAsync(tenant, cancellationToken);
        if (effective.HasSystemPermission(ManageCompanySettingPermission))
        {
            return;
        }

        if (!await permissions.HasAnyManageCompanySettingHolderAsync(tenant, cancellationToken)
            && await permissions.IsTenantSuperadminAsync(tenant, cancellationToken))
        {
            return;
        }

        throw new PermissionDeniedException("You do not have permission to edit Company Setting.");
    }

    private async Task<string> ReadTenantNameAsync(TenantConnection connection, Guid tenantId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT name FROM tenants WHERE id = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(tenantId);
        var name = await command.ExecuteScalarAsync(cancellationToken) as string;
        return name ?? throw new InvalidOperationException("The tenant was not found.");
    }

    /// <summary>
    /// Turns values keyed by field API name into the stored form: a
    /// JSONB dictionary keyed by storage key, the record's display
    /// name, and the record_index rows for indexed fields. Mirrors the
    /// Module 2 rules, so a value that is valid here is valid there.
    /// </summary>
    private static (Dictionary<string, JsonElement> Data, string Name, List<(Guid FieldId, bool IsUnique, string? ValText, decimal? ValNum, DateTimeOffset? ValDate, Guid? ValRef)> IndexRows) BuildStoredForm(
        IReadOnlyList<FieldDefinition> fields, IReadOnlyDictionary<string, JsonElement> values)
    {
        var data = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var indexRows = new List<(Guid, bool, string?, decimal?, DateTimeOffset?, Guid?)>();
        var name = "";

        foreach (var field in fields)
        {
            if (!values.TryGetValue(field.ApiName, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            var parsed = ParseValue(field, value);
            data[field.StorageKey] = parsed.Json;
            if (field.ApiName == NameFieldApiName && parsed.Json.ValueKind == JsonValueKind.String)
            {
                name = parsed.Json.GetString() ?? "";
            }

            if (field.Indexed || field.IsUnique || field.Type == "lookup")
            {
                if (parsed.ValText is not null || parsed.ValNum.HasValue || parsed.ValDate.HasValue || parsed.ValRef.HasValue)
                {
                    indexRows.Add((field.Id, field.IsUnique, parsed.ValText, parsed.ValNum, parsed.ValDate, parsed.ValRef));
                }
            }
        }

        return (data, name, indexRows);
    }

    private record ParsedValue(JsonElement Json, string? ValText, decimal? ValNum, DateTimeOffset? ValDate, Guid? ValRef);

    private static ParsedValue ParseValue(FieldDefinition field, JsonElement value)
    {
        switch (field.Type)
        {
            case "text":
            case "textarea":
            case "email":
            case "phone":
            case "url":
            case "secret":
            {
                if (value.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidOperationException($"Field 'tenant.{field.ApiName}' needs text, not {value.ValueKind}.");
                }
                var text = value.GetString()!;
                return new ParsedValue(value, text, null, null, null);
            }
            case "number":
            case "currency":
            case "percent":
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var number))
                {
                    throw new InvalidOperationException($"Field 'tenant.{field.ApiName}' needs a number.");
                }
                return new ParsedValue(value, null, number, null, null);
            }
            case "boolean":
            {
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new InvalidOperationException($"Field 'tenant.{field.ApiName}' needs true or false.");
                }
                // Booleans are stored in JSONB but not indexed.
                return new ParsedValue(value, null, null, null, null);
            }
            case "date":
            {
                if (value.ValueKind != JsonValueKind.String
                    || !DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    throw new InvalidOperationException($"Field 'tenant.{field.ApiName}' needs a date like 2026-12-09.");
                }
                var at = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                return new ParsedValue(value, null, null, at, null);
            }
            case "datetime":
            {
                if (value.ValueKind != JsonValueKind.String
                    || !DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var when))
                {
                    throw new InvalidOperationException($"Field 'tenant.{field.ApiName}' needs a date and time.");
                }
                return new ParsedValue(value, null, null, when, null);
            }
            case "picklist":
            {
                if (value.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidOperationException($"Field 'tenant.{field.ApiName}' needs text.");
                }
                var text = value.GetString()!;
                if (!field.PicklistValues.Contains(text, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Field 'tenant.{field.ApiName}' can only be one of: {string.Join(", ", field.PicklistValues)}.");
                }
                return new ParsedValue(value, text, null, null, null);
            }
            case "lookup":
            {
                if (value.ValueKind != JsonValueKind.String || !Guid.TryParse(value.GetString(), out var targetId))
                {
                    throw new InvalidOperationException($"Field 'tenant.{field.ApiName}' needs the id of a record in the object it looks up.");
                }
                return new ParsedValue(value, null, null, null, targetId);
            }
            default:
                throw new InvalidOperationException($"Field type '{field.Type}' is not known.");
        }
    }

    /// <summary>A lookup must point at a real record in the target object — a dangling reference can never be created.</summary>
    private async Task ValidateLookupsAsync(TenantConnection connection, IReadOnlyList<FieldDefinition> fields, IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken)
    {
        foreach (var field in fields.Where(f => f.Type == "lookup" && f.LookupObjectId.HasValue))
        {
            if (!values.TryGetValue(field.ApiName, out var value)
                || value.ValueKind != JsonValueKind.String
                || !Guid.TryParse(value.GetString(), out var targetId))
            {
                continue;
            }

            var exists = await store.RecordExistsAsync(connection, field.LookupObjectId!.Value, targetId, cancellationToken);
            if (!exists)
            {
                throw new InvalidOperationException(
                    $"Field 'tenant.{field.ApiName}' points at a record that does not exist.");
            }
        }
    }

    /// <summary>
    /// Turns a stored row back into API form: values keyed by field API
    /// name, secret values never included. The Name field value is the
    /// record's display name; tax_number is pulled out for convenience.
    /// </summary>
    private static TenantSetting ToTenantSetting(
        TenantContext tenant,
        IReadOnlyList<FieldDefinition> fields,
        Guid recordId,
        string name,
        string dataJson)
    {
        var stored = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(dataJson) ?? [];
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (field.IsSecret)
            {
                continue;
            }
            if (stored.TryGetValue(field.StorageKey, out var element))
            {
                values[field.ApiName] = JsonToPlain(element);
            }
        }

        var taxNumber = values.TryGetValue(TaxNumberFieldApiName, out var tax) && tax is string taxText ? taxText : null;
        return new TenantSetting(recordId, tenant.TenantId, name, taxNumber, values, fields.Select(ToFieldInfo).ToList());
    }

    private static TenantFieldInfo ToFieldInfo(FieldDefinition field) =>
        new(field.Id, field.ApiName, field.Label, field.Type, field.Required, field.IsSecret);

    private static object? JsonToPlain(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetDecimal(out var d) ? d : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => element.GetRawText(),
    };

    private async Task AuditAsync(TenantConnection connection, TenantContext tenant, string action, string entityType, string entityId, object details, CancellationToken cancellationToken)
    {
        await auditLog.WriteAsync(connection, tenant.UserId, action, entityType, entityId, details, cancellationToken);
    }
}
