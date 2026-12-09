using System.Globalization;
using System.Text.Json;
using Npgsql;
using Platform.Infrastructure;
using Platform.Modules.Security;

namespace Platform.Modules.Metadata;

/// <summary>
/// Module 2 — Object Manager (Phase 4 in the plan). Same as Salesforce:
/// objects, fields, field types, field sets, every object and field has
/// its own API name, auto-created from the label and then locked.
/// Custom object data lives in one shared records table, values in JSONB
/// keyed by a fixed field id (f_17, never by API name), with a typed
/// index table for searchable, unique and lookup fields.
/// <para/>
/// Safety rules, from the project decisions:
/// - A field cannot be deleted and its API name cannot change while
///   any app uses it — not even an old saved version. The error lists
///   the apps and versions that use it, so the user must remove the
///   reference first.
/// - tenant and credential can never be object API names.
/// - Permissions are checked in the data layer (here), never in UI
///   code. No sharing rules: all records are visible for now, filters
///   are used instead.
/// - Secret field values are stored but never returned through the API.
/// </summary>
public interface IMetadataService
{
    Task<ObjectDefinition> CreateObjectAsync(TenantContext tenant, string label, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ObjectDefinition>> ListObjectsAsync(TenantContext tenant, CancellationToken cancellationToken = default);
    Task<ObjectDefinition> GetObjectAsync(TenantContext tenant, string objectApiName, CancellationToken cancellationToken = default);
    Task DeleteObjectAsync(TenantContext tenant, string objectApiName, CancellationToken cancellationToken = default);

    Task<FieldDefinition> CreateFieldAsync(TenantContext tenant, string objectApiName, string label, string type, bool required, bool isUnique, bool indexed, string? lookupObjectApiName, IReadOnlyList<string>? picklistValues, bool isSecret, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FieldDefinition>> ListFieldsAsync(TenantContext tenant, string objectApiName, CancellationToken cancellationToken = default);
    Task<FieldDefinition> UpdateFieldLabelAsync(TenantContext tenant, string objectApiName, string fieldApiName, string label, CancellationToken cancellationToken = default);
    Task<FieldDefinition> RenameFieldApiNameAsync(TenantContext tenant, string objectApiName, string fieldApiName, string newApiName, CancellationToken cancellationToken = default);
    Task DeleteFieldAsync(TenantContext tenant, string objectApiName, string fieldApiName, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MetadataDependency>> GetFieldUsageAsync(TenantContext tenant, string objectApiName, string fieldApiName, CancellationToken cancellationToken = default);

    Task<FieldSet> CreateFieldSetAsync(TenantContext tenant, string objectApiName, string label, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FieldSet>> ListFieldSetsAsync(TenantContext tenant, string objectApiName, CancellationToken cancellationToken = default);
    Task AddFieldToFieldSetAsync(TenantContext tenant, string objectApiName, Guid fieldSetId, Guid fieldId, int position, CancellationToken cancellationToken = default);
    Task RemoveFieldFromFieldSetAsync(TenantContext tenant, string objectApiName, Guid fieldSetId, Guid fieldId, CancellationToken cancellationToken = default);

    Task RecordDependencyAsync(TenantContext tenant, string consumerType, Guid consumerId, int consumerVersion, string consumerLabel, string targetObjectApiName, string? targetFieldApiName, CancellationToken cancellationToken = default);

    Task<RecordData> CreateRecordAsync(TenantContext tenant, string objectApiName, IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken = default);
    Task<RecordData> GetRecordAsync(TenantContext tenant, string objectApiName, Guid recordId, CancellationToken cancellationToken = default);
    Task<RecordPage> ListRecordsAsync(TenantContext tenant, string objectApiName, IReadOnlyDictionary<string, string> filters, string? sortField, bool sortDescending, int page, int pageSize, CancellationToken cancellationToken = default);
    Task<RecordData> UpdateRecordAsync(TenantContext tenant, string objectApiName, Guid recordId, IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken = default);
    Task DeleteRecordAsync(TenantContext tenant, string objectApiName, Guid recordId, CancellationToken cancellationToken = default);
}

public sealed class MetadataService : IMetadataService
{
    private readonly ITenantConnectionFactory connectionFactory;
    private readonly IMetadataStore store;
    private readonly IPermissionService permissions;
    private readonly IAuditLogWriter auditLog;

    public MetadataService(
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

    // ------------------------------------------------------------ objects

    public async Task<ObjectDefinition> CreateObjectAsync(TenantContext tenant, string label, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var apiName = ApiNames.FromLabel(label);
        ApiNames.ValidateObjectApiName(apiName);

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        if (await store.GetObjectByApiNameAsync(connection, apiName, cancellationToken) is not null)
        {
            throw new InvalidOperationException($"An object called '{apiName}' already exists in this tenant.");
        }

        var objectId = await store.CreateObjectAsync(connection, apiName, label.Trim(), cancellationToken);

        // Every object gets a Name field, like Salesforce: it is the
        // display name shown in lists, and the object's name_field_id.
        var storageKey = await store.NextStorageKeyAsync(connection, cancellationToken);
        var nameFieldId = await store.CreateFieldAsync(connection, objectId, "name", "Name", "text", storageKey,
            required: true, isUnique: false, indexed: true, lookupObjectId: null, picklistValues: [], isSecret: false, cancellationToken);
        await store.SetObjectNameFieldAsync(connection, objectId, nameFieldId, cancellationToken);

        await AuditAsync(connection, tenant, "object.create", "object", objectId.ToString(), new { apiName, label }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        // The connection's transaction is committed now, so the new
        // object is returned from the values already known, not by
        // querying through the committed transaction.
        return new ObjectDefinition(objectId, apiName, label.Trim(), IsSystem: false, IsDeletable: true, nameFieldId);
    }

    public async Task<IReadOnlyList<ObjectDefinition>> ListObjectsAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var objects = await store.ListObjectsAsync(connection, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return objects;
    }

    public async Task<ObjectDefinition> GetObjectAsync(TenantContext tenant, string objectApiName, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var definition = await store.GetObjectByApiNameAsync(connection, objectApiName, cancellationToken)
            ?? throw new InvalidOperationException($"Object '{objectApiName}' was not found in this tenant.");
        await connection.CommitAsync(cancellationToken);
        return definition;
    }

    public async Task DeleteObjectAsync(TenantContext tenant, string objectApiName, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var definition = await store.GetObjectByApiNameAsync(connection, objectApiName, cancellationToken)
            ?? throw new InvalidOperationException($"Object '{objectApiName}' was not found in this tenant.");

        if (definition.IsSystem || !definition.IsDeletable)
        {
            throw new ObjectInUseException($"Object '{objectApiName}' is a system object and cannot be deleted.");
        }

        var usedBy = await store.GetDependenciesAsync(connection, objectApiName, fieldApiName: null, cancellationToken);
        if (usedBy.Count > 0)
        {
            throw new ObjectInUseException(
                $"Object '{objectApiName}' is used by {DescribeUsage(usedBy)}. Remove those references before deleting it.");
        }

        var fields = await store.ListFieldsAsync(connection, definition.Id, cancellationToken);
        foreach (var field in fields)
        {
            var fieldUsedBy = await store.GetDependenciesAsync(connection, objectApiName, field.ApiName, cancellationToken);
            if (fieldUsedBy.Count > 0)
            {
                throw new ObjectInUseException(
                    $"Object '{objectApiName}' cannot be deleted: field '{field.ApiName}' is used by {DescribeUsage(fieldUsedBy)}. Remove those references first.");
            }
        }

        // Records, index rows, field sets and fields go first — their
        // foreign keys point at the object, so the object itself is last.
        await using var deleteRecords = new NpgsqlCommand(
            "DELETE FROM records WHERE object_id = $1",
            connection.Connection, connection.Transaction);
        deleteRecords.Parameters.AddWithValue(definition.Id);
        await deleteRecords.ExecuteNonQueryAsync(cancellationToken);

        foreach (var fieldSet in await store.ListFieldSetsAsync(connection, definition.Id, cancellationToken))
        {
            foreach (var member in fieldSet.Fields)
            {
                await store.RemoveFieldSetMemberAsync(connection, fieldSet.Id, member.Id, cancellationToken);
            }
        }

        await using var deleteSets = new NpgsqlCommand(
            "DELETE FROM field_sets WHERE object_id = $1",
            connection.Connection, connection.Transaction);
        deleteSets.Parameters.AddWithValue(definition.Id);
        await deleteSets.ExecuteNonQueryAsync(cancellationToken);

        foreach (var field in fields)
        {
            await store.DeleteFieldAsync(connection, field.Id, cancellationToken);
        }

        await store.DeleteObjectAsync(connection, definition.Id, cancellationToken);
        await AuditAsync(connection, tenant, "object.delete", "object", definition.Id.ToString(), new { objectApiName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    // ------------------------------------------------------------- fields

    public async Task<FieldDefinition> CreateFieldAsync(TenantContext tenant, string objectApiName, string label, string type, bool required, bool isUnique, bool indexed, string? lookupObjectApiName, IReadOnlyList<string>? picklistValues, bool isSecret, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        type = type.Trim().ToLowerInvariant();
        if (!ApiNames.KnownFieldTypes.Contains(type))
        {
            throw new InvalidOperationException(
                $"Field type '{type}' is not known. Known types: {string.Join(", ", ApiNames.KnownFieldTypes)}.");
        }

        var apiName = ApiNames.FromLabel(label);
        if (!ApiNames.IsValid(apiName))
        {
            throw new InvalidOperationException($"API name '{apiName}' is invalid.");
        }

        Guid? lookupObjectId = null;
        if (type == "lookup")
        {
            if (string.IsNullOrWhiteSpace(lookupObjectApiName))
            {
                throw new InvalidOperationException("A lookup field needs the object it looks up.");
            }
            lookupObjectId = await RequireObjectIdAsync(tenant, lookupObjectApiName, cancellationToken);
        }

        var picklist = picklistValues ?? [];
        if (type == "picklist" && picklist.Count == 0)
        {
            throw new InvalidOperationException("A picklist field needs at least one allowed value.");
        }

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var definition = await RequireObjectAsync(connection, objectApiName, cancellationToken);
        if (await store.GetFieldByApiNameAsync(connection, definition.Id, apiName, cancellationToken) is not null)
        {
            throw new InvalidOperationException($"Object '{objectApiName}' already has a field called '{apiName}'.");
        }

        var storageKey = await store.NextStorageKeyAsync(connection, cancellationToken);
        var fieldId = await store.CreateFieldAsync(connection, definition.Id, apiName, label.Trim(), type, storageKey,
            required, isUnique, indexed || isUnique || type == "lookup", lookupObjectId, picklist, isSecret, cancellationToken);
        await AuditAsync(connection, tenant, "field.create", "field", fieldId.ToString(), new { objectApiName, apiName, type }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return new FieldDefinition(fieldId, definition.Id, apiName, label.Trim(), type, storageKey,
            required, isUnique, indexed || isUnique || type == "lookup", lookupObjectId, picklist, isSecret);
    }

    public async Task<IReadOnlyList<FieldDefinition>> ListFieldsAsync(TenantContext tenant, string objectApiName, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var definition = await RequireObjectAsync(connection, objectApiName, cancellationToken);
        var fields = await store.ListFieldsAsync(connection, definition.Id, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return fields;
    }

    public async Task<FieldDefinition> UpdateFieldLabelAsync(TenantContext tenant, string objectApiName, string fieldApiName, string label, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var field = await RequireFieldAsync(connection, objectApiName, fieldApiName, cancellationToken);
        await store.UpdateFieldLabelAsync(connection, field.Id, label.Trim(), cancellationToken);
        await AuditAsync(connection, tenant, "field.label.update", "field", field.Id.ToString(), new { objectApiName, fieldApiName, label }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return field with { Label = label.Trim() };
    }

    public async Task<FieldDefinition> RenameFieldApiNameAsync(TenantContext tenant, string objectApiName, string fieldApiName, string newApiName, CancellationToken cancellationToken = default)
    {
        ApiNames.ValidateObjectApiName(newApiName);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var definition = await RequireObjectAsync(connection, objectApiName, cancellationToken);
        var field = await RequireFieldAsync(connection, objectApiName, fieldApiName, cancellationToken);

        if (string.Equals(fieldApiName, newApiName, StringComparison.Ordinal))
        {
            await connection.CommitAsync(cancellationToken);
            return field;
        }

        // The lock: an API name cannot change while anything uses the
        // field — not even an old saved version of an app.
        var usedBy = await store.GetDependenciesAsync(connection, objectApiName, fieldApiName, cancellationToken);
        if (usedBy.Count > 0)
        {
            throw new FieldInUseException(
                $"Field '{objectApiName}.{fieldApiName}' cannot be renamed: it is used by {DescribeUsage(usedBy)}. Remove those references before renaming it.",
                usedBy);
        }

        if (await store.GetFieldByApiNameAsync(connection, definition.Id, newApiName, cancellationToken) is not null)
        {
            throw new InvalidOperationException($"Object '{objectApiName}' already has a field called '{newApiName}'.");
        }

        await store.UpdateFieldApiNameAsync(connection, field.Id, newApiName, cancellationToken);
        await AuditAsync(connection, tenant, "field.rename", "field", field.Id.ToString(), new { objectApiName, oldApiName = fieldApiName, newApiName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return field with { ApiName = newApiName };
    }

    public async Task DeleteFieldAsync(TenantContext tenant, string objectApiName, string fieldApiName, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var definition = await RequireObjectAsync(connection, objectApiName, cancellationToken);
        var field = await RequireFieldAsync(connection, objectApiName, fieldApiName, cancellationToken);

        if (definition.NameFieldId == field.Id)
        {
            throw new InvalidOperationException($"Field '{fieldApiName}' is the Name field of '{objectApiName}' and cannot be deleted.");
        }

        var usedBy = await store.GetDependenciesAsync(connection, objectApiName, fieldApiName, cancellationToken);
        if (usedBy.Count > 0)
        {
            throw new FieldInUseException(
                $"Field '{objectApiName}.{fieldApiName}' cannot be deleted: it is used by {DescribeUsage(usedBy)}. Remove those references before deleting it.",
                usedBy);
        }

        // Field-set memberships and index rows go first, then the
        // stored values are stripped from every record's JSONB, so no
        // orphaned f_ key is left behind.
        await using var deleteMembers = new NpgsqlCommand(
            "DELETE FROM field_set_members WHERE field_id = $1",
            connection.Connection, connection.Transaction);
        deleteMembers.Parameters.AddWithValue(field.Id);
        await deleteMembers.ExecuteNonQueryAsync(cancellationToken);

        await using var deleteIndex = new NpgsqlCommand(
            "DELETE FROM record_index WHERE field_id = $1",
            connection.Connection, connection.Transaction);
        deleteIndex.Parameters.AddWithValue(field.Id);
        await deleteIndex.ExecuteNonQueryAsync(cancellationToken);

        await using var stripValues = new NpgsqlCommand(
            "UPDATE records SET data = data - $2 WHERE object_id = $1",
            connection.Connection, connection.Transaction);
        stripValues.Parameters.AddWithValue(definition.Id);
        stripValues.Parameters.AddWithValue(field.StorageKey);
        await stripValues.ExecuteNonQueryAsync(cancellationToken);

        await store.DeleteFieldAsync(connection, field.Id, cancellationToken);
        await AuditAsync(connection, tenant, "field.delete", "field", field.Id.ToString(), new { objectApiName, fieldApiName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MetadataDependency>> GetFieldUsageAsync(TenantContext tenant, string objectApiName, string fieldApiName, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        await RequireFieldAsync(connection, objectApiName, fieldApiName, cancellationToken);
        var usedBy = await store.GetDependenciesAsync(connection, objectApiName, fieldApiName, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return usedBy;
    }

    // --------------------------------------------------------- field sets

    public async Task<FieldSet> CreateFieldSetAsync(TenantContext tenant, string objectApiName, string label, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var apiName = ApiNames.FromLabel(label);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var definition = await RequireObjectAsync(connection, objectApiName, cancellationToken);
        var setId = await store.CreateFieldSetAsync(connection, definition.Id, apiName, label.Trim(), cancellationToken);
        await AuditAsync(connection, tenant, "field_set.create", "field_set", setId.ToString(), new { objectApiName, apiName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return new FieldSet(setId, definition.Id, apiName, label.Trim(), []);
    }

    public async Task<IReadOnlyList<FieldSet>> ListFieldSetsAsync(TenantContext tenant, string objectApiName, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var definition = await RequireObjectAsync(connection, objectApiName, cancellationToken);
        var sets = await store.ListFieldSetsAsync(connection, definition.Id, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return sets;
    }

    public async Task AddFieldToFieldSetAsync(TenantContext tenant, string objectApiName, Guid fieldSetId, Guid fieldId, int position, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var definition = await RequireObjectAsync(connection, objectApiName, cancellationToken);
        var field = await store.GetFieldByIdAsync(connection, fieldId, cancellationToken)
            ?? throw new InvalidOperationException("Field was not found in this tenant.");
        if (field.ObjectId != definition.Id)
        {
            throw new InvalidOperationException("That field belongs to a different object.");
        }

        await store.AddFieldSetMemberAsync(connection, fieldSetId, fieldId, position, cancellationToken);
        await store.RecordDependencyAsync(connection, "field_set", fieldSetId, 0, objectApiName, objectApiName, field.ApiName, cancellationToken);
        await AuditAsync(connection, tenant, "field_set.member.add", "field_set", fieldSetId.ToString(), new { objectApiName, fieldApiName = field.ApiName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    public async Task RemoveFieldFromFieldSetAsync(TenantContext tenant, string objectApiName, Guid fieldSetId, Guid fieldId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        await RequireObjectAsync(connection, objectApiName, cancellationToken);
        await store.RemoveFieldSetMemberAsync(connection, fieldSetId, fieldId, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    // ------------------------------------------------------- dependencies

    public async Task RecordDependencyAsync(TenantContext tenant, string consumerType, Guid consumerId, int consumerVersion, string consumerLabel, string targetObjectApiName, string? targetFieldApiName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerType);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetObjectApiName);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var definition = await RequireObjectAsync(connection, targetObjectApiName, cancellationToken);
        if (targetFieldApiName is not null)
        {
            await RequireFieldAsync(connection, targetObjectApiName, targetFieldApiName, cancellationToken);
        }

        await store.RecordDependencyAsync(connection, consumerType, consumerId, consumerVersion, consumerLabel ?? "", targetObjectApiName, targetFieldApiName, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    // ------------------------------------------------------------ records

    public async Task<RecordData> CreateRecordAsync(TenantContext tenant, string objectApiName, IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken = default)
    {
        var definition = await GetObjectAsync(tenant, objectApiName, cancellationToken);
        var effective = await permissions.GetEffectivePermissionsAsync(tenant, cancellationToken);
        if (!effective.Object(objectApiName).CanCreate)
        {
            throw new PermissionDeniedException($"You do not have permission to create {objectApiName} records.");
        }

        var (data, name, indexRows) = await ValidateAndIndexValuesAsync(tenant, definition, values, exceptRecordId: null, cancellationToken);
        foreach (var fieldApiName in values.Keys)
        {
            await permissions.RequireFieldEditAsync(tenant, objectApiName, fieldApiName, cancellationToken);
        }

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var recordId = await store.CreateRecordAsync(connection, definition.Id, name, ownerId: null, createdBy: tenant.UserId, dataJson: JsonSerializer.Serialize(data), cancellationToken);
        foreach (var row in indexRows)
        {
            await store.InsertRecordIndexRowAsync(connection, definition.Id, row.FieldId, recordId, row.IsUnique, row.ValText, row.ValNum, row.ValDate, row.ValRef, cancellationToken);
        }
        await AuditAsync(connection, tenant, "record.create", "record", recordId.ToString(), new { objectApiName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return await GetRecordAsync(tenant, objectApiName, recordId, cancellationToken);
    }

    public async Task<RecordData> GetRecordAsync(TenantContext tenant, string objectApiName, Guid recordId, CancellationToken cancellationToken = default)
    {
        var definition = await GetObjectAsync(tenant, objectApiName, cancellationToken);
        await permissions.RequireObjectReadAsync(tenant, objectApiName, cancellationToken);
        var fields = await ListFieldsAsync(tenant, objectApiName, cancellationToken);
        var readable = await permissions.FilterReadableFieldsAsync(tenant, objectApiName, fields.Select(f => f.ApiName).ToList(), cancellationToken);

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var row = await store.GetRecordRowAsync(connection, definition.Id, recordId, cancellationToken)
            ?? throw new InvalidOperationException($"Record '{recordId}' was not found in '{objectApiName}'.");
        await connection.CommitAsync(cancellationToken);
        return ToRecordData(definition, fields, recordId, row.Name, row.OwnerId, row.DataJson, row.CreatedAt, row.UpdatedAt, readable);
    }

    public async Task<RecordPage> ListRecordsAsync(TenantContext tenant, string objectApiName, IReadOnlyDictionary<string, string> filters, string? sortField, bool sortDescending, int page, int pageSize, CancellationToken cancellationToken = default)
    {
        if (page < 1) page = 1;
        if (pageSize < 1 || pageSize > 100) pageSize = 20;
        var definition = await GetObjectAsync(tenant, objectApiName, cancellationToken);
        await permissions.RequireObjectReadAsync(tenant, objectApiName, cancellationToken);
        var fields = await ListFieldsAsync(tenant, objectApiName, cancellationToken);
        var readable = await permissions.FilterReadableFieldsAsync(tenant, objectApiName, fields.Select(f => f.ApiName).ToList(), cancellationToken);

        // Only indexed fields can be filtered or sorted: the query hits
        // record_index, never the JSONB, so a filter on a plain field is
        // refused instead of silently scanning every record.
        var typedFilters = new List<(Guid FieldId, string Column, object Value)>();
        foreach (var (fieldApiName, rawValue) in filters)
        {
            var field = fields.FirstOrDefault(f => f.ApiName == fieldApiName)
                ?? throw new InvalidOperationException($"Field '{fieldApiName}' was not found on '{objectApiName}'.");
            if (!field.Indexed && !field.IsUnique)
            {
                throw new InvalidOperationException($"Field '{fieldApiName}' is not indexed, so it cannot be used as a filter. Mark it indexed first.");
            }
            typedFilters.Add((field.Id, IndexColumn(field), ParseFilterValue(field, rawValue)));
        }

        (Guid FieldId, string Column, bool Descending)? sort = null;
        if (sortField is not null)
        {
            var field = fields.FirstOrDefault(f => f.ApiName == sortField)
                ?? throw new InvalidOperationException($"Field '{sortField}' was not found on '{objectApiName}'.");
            if (!field.Indexed && !field.IsUnique)
            {
                throw new InvalidOperationException($"Field '{sortField}' is not indexed, so it cannot be used for sorting.");
            }
            sort = (field.Id, IndexColumn(field), sortDescending);
        }

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var total = await store.CountRecordsAsync(connection, definition.Id, typedFilters, cancellationToken);
        var rows = await store.ListRecordRowsAsync(connection, definition.Id, typedFilters, sort, pageSize, (page - 1) * pageSize, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return new RecordPage(
            rows.Select(row => ToRecordData(definition, fields, row.Id, row.Name, row.OwnerId, row.DataJson, row.CreatedAt, row.UpdatedAt, readable)).ToList(),
            total, page, pageSize);
    }

    public async Task<RecordData> UpdateRecordAsync(TenantContext tenant, string objectApiName, Guid recordId, IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken = default)
    {
        var definition = await GetObjectAsync(tenant, objectApiName, cancellationToken);
        var effective = await permissions.GetEffectivePermissionsAsync(tenant, cancellationToken);
        if (!effective.Object(objectApiName).CanEdit)
        {
            throw new PermissionDeniedException($"You do not have permission to edit {objectApiName} records.");
        }

        // Merge: values the caller did not send stay as they are, so a
        // partial update cannot wipe a required field by accident.
        var existing = await GetRecordAsync(tenant, objectApiName, recordId, cancellationToken);
        var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (apiName, value) in existing.Values)
        {
            merged[apiName] = JsonSerializer.SerializeToElement(value);
        }
        foreach (var (apiName, value) in values)
        {
            merged[apiName] = value;
        }

        var (data, name, indexRows) = await ValidateAndIndexValuesAsync(tenant, definition, merged, exceptRecordId: recordId, cancellationToken);
        foreach (var fieldApiName in values.Keys)
        {
            await permissions.RequireFieldEditAsync(tenant, objectApiName, fieldApiName, cancellationToken);
        }

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var row = await store.GetRecordRowAsync(connection, definition.Id, recordId, cancellationToken)
            ?? throw new InvalidOperationException($"Record '{recordId}' was not found in '{objectApiName}'.");
        await store.UpdateRecordDataAsync(connection, definition.Id, recordId, name, JsonSerializer.Serialize(data), tenant.UserId, cancellationToken);
        await store.DeleteRecordIndexRowsAsync(connection, recordId, cancellationToken);
        foreach (var indexRow in indexRows)
        {
            await store.InsertRecordIndexRowAsync(connection, definition.Id, indexRow.FieldId, recordId, indexRow.IsUnique, indexRow.ValText, indexRow.ValNum, indexRow.ValDate, indexRow.ValRef, cancellationToken);
        }
        await AuditAsync(connection, tenant, "record.update", "record", recordId.ToString(), new { objectApiName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return await GetRecordAsync(tenant, objectApiName, recordId, cancellationToken);
    }

    public async Task DeleteRecordAsync(TenantContext tenant, string objectApiName, Guid recordId, CancellationToken cancellationToken = default)
    {
        var definition = await GetObjectAsync(tenant, objectApiName, cancellationToken);
        var effective = await permissions.GetEffectivePermissionsAsync(tenant, cancellationToken);
        if (!effective.Object(objectApiName).CanDelete)
        {
            throw new PermissionDeniedException($"You do not have permission to delete {objectApiName} records.");
        }

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var row = await store.GetRecordRowAsync(connection, definition.Id, recordId, cancellationToken)
            ?? throw new InvalidOperationException($"Record '{recordId}' was not found in '{objectApiName}'.");
        await store.SoftDeleteRecordAsync(connection, definition.Id, recordId, cancellationToken);
        // The record's index rows go too, so a unique value on the
        // deleted record can be used again.
        await store.DeleteRecordIndexRowsAsync(connection, recordId, cancellationToken);
        await AuditAsync(connection, tenant, "record.delete", "record", recordId.ToString(), new { objectApiName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    // ------------------------------------------------------------ helpers

    private async Task<ObjectDefinition> RequireObjectAsync(TenantConnection connection, string objectApiName, CancellationToken cancellationToken)
    {
        return await store.GetObjectByApiNameAsync(connection, objectApiName, cancellationToken)
            ?? throw new InvalidOperationException($"Object '{objectApiName}' was not found in this tenant.");
    }

    private async Task<FieldDefinition> RequireFieldAsync(TenantConnection connection, string objectApiName, string fieldApiName, CancellationToken cancellationToken)
    {
        var definition = await RequireObjectAsync(connection, objectApiName, cancellationToken);
        return await store.GetFieldByApiNameAsync(connection, definition.Id, fieldApiName, cancellationToken)
            ?? throw new InvalidOperationException($"Field '{objectApiName}.{fieldApiName}' was not found in this tenant.");
    }

    private async Task<Guid> RequireObjectIdAsync(TenantContext tenant, string objectApiName, CancellationToken cancellationToken)
    {
        var definition = await GetObjectAsync(tenant, objectApiName, cancellationToken);
        return definition.Id;
    }

    private static string DescribeUsage(IReadOnlyList<MetadataDependency> usedBy)
    {
        return string.Join(", ", usedBy.Select(d =>
            d.TargetFieldApiName is null
                ? $"{d.ConsumerLabel} ({d.ConsumerType} v{d.ConsumerVersion})"
                : $"{d.ConsumerLabel} ({d.ConsumerType} v{d.ConsumerVersion}, field {d.TargetFieldApiName})"));
    }

    /// <summary>Which record_index column a field's values go in.</summary>
    internal static string IndexColumn(FieldDefinition field) => field.Type switch
    {
        "number" or "currency" or "percent" => "num",
        "date" or "datetime" => "date",
        "lookup" => "ref",
        _ => "text",
    };

    private static object ParseFilterValue(FieldDefinition field, string rawValue)
    {
        return IndexColumn(field) switch
        {
            "num" => decimal.Parse(rawValue, NumberStyles.Any, CultureInfo.InvariantCulture),
            "date" => DateTimeOffset.Parse(rawValue, CultureInfo.InvariantCulture),
            "ref" => Guid.Parse(rawValue),
            _ => rawValue,
        };
    }

    /// <summary>
    /// Validates a set of values (keyed by field API name) against the
    /// object's fields and turns them into the stored form: a JSONB
    /// dictionary keyed by storage_key, the record's display name, and
    /// the record_index rows for indexed fields. Secret fields are
    /// validated like any other field but their values are never read
    /// back (see ToRecordData).
    /// </summary>
    private async Task<(Dictionary<string, JsonElement> Data, string Name, List<(Guid FieldId, bool IsUnique, string? ValText, decimal? ValNum, DateTimeOffset? ValDate, Guid? ValRef)> IndexRows)> ValidateAndIndexValuesAsync(
        TenantContext tenant, ObjectDefinition definition, IReadOnlyDictionary<string, JsonElement> values, Guid? exceptRecordId, CancellationToken cancellationToken)
    {
        var fields = await ListFieldsAsync(tenant, definition.ApiName, cancellationToken);
        var byApiName = fields.ToDictionary(f => f.ApiName, StringComparer.Ordinal);

        foreach (var apiName in values.Keys)
        {
            if (!byApiName.ContainsKey(apiName))
            {
                throw new InvalidOperationException($"Field '{definition.ApiName}.{apiName}' was not found in this tenant.");
            }
        }

        foreach (var field in fields.Where(f => f.Required))
        {
            if (!values.TryGetValue(field.ApiName, out var value)
                || value.ValueKind == JsonValueKind.Null
                || (value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString())))
            {
                throw new InvalidOperationException($"Field '{definition.ApiName}.{field.ApiName}' is required.");
            }
        }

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
            if (definition.NameFieldId == field.Id && parsed.Json.ValueKind == JsonValueKind.String)
            {
                name = parsed.Json.GetString() ?? "";
            }

            // A lookup must point at a real record in the target
            // object — a dangling reference can never be created.
            if (field.Type == "lookup" && field.LookupObjectId.HasValue && parsed.ValRef.HasValue)
            {
                await using var lookupConnection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
                var targetExists = await store.RecordExistsAsync(lookupConnection, field.LookupObjectId.Value, parsed.ValRef.Value, cancellationToken);
                await lookupConnection.CommitAsync(cancellationToken);
                if (!targetExists)
                {
                    throw new InvalidOperationException(
                        $"Field '{definition.ApiName}.{field.ApiName}' points at a record that does not exist.");
                }
            }

            if (field.Indexed || field.IsUnique || field.Type == "lookup")
            {
                if (field.IsUnique && parsed.IndexValue is not null)
                {
                    await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
                    var inUse = await store.UniqueValueInUseAsync(connection, definition.Id, field.Id, IndexColumn(field), parsed.IndexValue, exceptRecordId, cancellationToken);
                    await connection.CommitAsync(cancellationToken);
                    if (inUse)
                    {
                        throw new InvalidOperationException(
                            $"A {definition.ApiName} with {field.ApiName} '{FormatValue(parsed.Json)}' already exists.");
                    }
                }

                // Booleans are stored in JSONB but have no typed index
                // value, so they get no index row at all.
                if (parsed.ValText is not null || parsed.ValNum.HasValue || parsed.ValDate.HasValue || parsed.ValRef.HasValue)
                {
                    indexRows.Add((field.Id, field.IsUnique, parsed.ValText, parsed.ValNum, parsed.ValDate, parsed.ValRef));
                }
            }
        }

        return (data, name, indexRows);
    }

    private record ParsedValue(JsonElement Json, object? IndexValue, string? ValText, decimal? ValNum, DateTimeOffset? ValDate, Guid? ValRef);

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
                    throw new InvalidOperationException($"Field '{field.ApiName}' needs text, not {value.ValueKind}.");
                }
                var text = value.GetString()!;
                return new ParsedValue(value, text, text, null, null, null);
            }
            case "number":
            case "currency":
            case "percent":
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var number))
                {
                    throw new InvalidOperationException($"Field '{field.ApiName}' needs a number.");
                }
                return new ParsedValue(value, number, null, number, null, null);
            }
            case "boolean":
            {
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new InvalidOperationException($"Field '{field.ApiName}' needs true or false.");
                }
                // Booleans are stored in JSONB but not indexed.
                return new ParsedValue(value, null, null, null, null, null);
            }
            case "date":
            {
                if (value.ValueKind != JsonValueKind.String
                    || !DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    throw new InvalidOperationException($"Field '{field.ApiName}' needs a date like 2026-12-09.");
                }
                var at = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                return new ParsedValue(value, at, null, null, at, null);
            }
            case "datetime":
            {
                if (value.ValueKind != JsonValueKind.String
                    || !DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var when))
                {
                    throw new InvalidOperationException($"Field '{field.ApiName}' needs a date and time.");
                }
                return new ParsedValue(value, when, null, null, when, null);
            }
            case "picklist":
            {
                if (value.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidOperationException($"Field '{field.ApiName}' needs text.");
                }
                var text = value.GetString()!;
                if (!field.PicklistValues.Contains(text, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Field '{field.ApiName}' can only be one of: {string.Join(", ", field.PicklistValues)}.");
                }
                return new ParsedValue(value, text, text, null, null, null);
            }
            case "lookup":
            {
                if (value.ValueKind != JsonValueKind.String || !Guid.TryParse(value.GetString(), out var targetId))
                {
                    throw new InvalidOperationException($"Field '{field.ApiName}' needs the id of a record in the object it looks up.");
                }
                return new ParsedValue(value, targetId, null, null, null, targetId);
            }
            default:
                throw new InvalidOperationException($"Field type '{field.Type}' is not known.");
        }
    }

    private static string FormatValue(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText();

    /// <summary>
    /// Turns a stored row back into API form: values keyed by field API
    /// name, only the fields the user may read, secret values never
    /// included. The Name field value is the record's display name.
    /// </summary>
    private static RecordData ToRecordData(
        ObjectDefinition definition,
        IReadOnlyList<FieldDefinition> fields,
        Guid recordId,
        string name,
        Guid? ownerId,
        string dataJson,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        IReadOnlyList<string> readableFieldApiNames)
    {
        var stored = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(dataJson) ?? [];
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var readable = new HashSet<string>(readableFieldApiNames, StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (field.IsSecret || !readable.Contains(field.ApiName))
            {
                continue;
            }
            if (stored.TryGetValue(field.StorageKey, out var element))
            {
                values[field.ApiName] = JsonToPlain(element);
            }
        }
        return new RecordData(recordId, definition.ApiName, name, ownerId, values, createdAt, updatedAt);
    }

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
