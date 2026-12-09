using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Platform.Infrastructure;

namespace Platform.Modules.Metadata;

/// <summary>
/// The rows the metadata service reads and writes. Kept behind an
/// interface so the rules can be tested without a database, and so the
/// data layer — not UI code — is the one place that decides access.
/// Every method runs inside the caller's tenant-scoped connection, so
/// RLS filters the rows even if a query forgets its tenant filter.
/// Readers are always closed before the caller commits: Npgsql refuses
/// to commit while a reader is still open on the transaction.
/// </summary>
public interface IMetadataStore
{
    Task<ObjectDefinition?> GetObjectByApiNameAsync(TenantConnection connection, string apiName, CancellationToken cancellationToken = default);
    Task<ObjectDefinition?> GetObjectByIdAsync(TenantConnection connection, Guid objectId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ObjectDefinition>> ListObjectsAsync(TenantConnection connection, CancellationToken cancellationToken = default);
    Task<Guid> CreateObjectAsync(TenantConnection connection, string apiName, string label, CancellationToken cancellationToken = default, bool isSystem = false);
    Task SetObjectNameFieldAsync(TenantConnection connection, Guid objectId, Guid fieldId, CancellationToken cancellationToken = default);
    Task DeleteObjectAsync(TenantConnection connection, Guid objectId, CancellationToken cancellationToken = default);

    Task<FieldDefinition?> GetFieldByApiNameAsync(TenantConnection connection, Guid objectId, string apiName, CancellationToken cancellationToken = default);
    Task<FieldDefinition?> GetFieldByIdAsync(TenantConnection connection, Guid fieldId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FieldDefinition>> ListFieldsAsync(TenantConnection connection, Guid objectId, CancellationToken cancellationToken = default);
    Task<string> NextStorageKeyAsync(TenantConnection connection, CancellationToken cancellationToken = default);
    Task<Guid> CreateFieldAsync(TenantConnection connection, Guid objectId, string apiName, string label, string type, string storageKey, bool required, bool isUnique, bool indexed, Guid? lookupObjectId, IReadOnlyList<string> picklistValues, bool isSecret, CancellationToken cancellationToken = default);
    Task UpdateFieldLabelAsync(TenantConnection connection, Guid fieldId, string label, CancellationToken cancellationToken = default);
    Task UpdateFieldApiNameAsync(TenantConnection connection, Guid fieldId, string apiName, CancellationToken cancellationToken = default);
    Task DeleteFieldAsync(TenantConnection connection, Guid fieldId, CancellationToken cancellationToken = default);

    Task<Guid> CreateFieldSetAsync(TenantConnection connection, Guid objectId, string apiName, string label, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FieldSet>> ListFieldSetsAsync(TenantConnection connection, Guid objectId, CancellationToken cancellationToken = default);
    Task AddFieldSetMemberAsync(TenantConnection connection, Guid fieldSetId, Guid fieldId, int position, CancellationToken cancellationToken = default);
    Task RemoveFieldSetMemberAsync(TenantConnection connection, Guid fieldSetId, Guid fieldId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MetadataDependency>> GetDependenciesAsync(TenantConnection connection, string objectApiName, string? fieldApiName, CancellationToken cancellationToken = default);
    Task RecordDependencyAsync(TenantConnection connection, string consumerType, Guid consumerId, int consumerVersion, string consumerLabel, string targetObjectApiName, string? targetFieldApiName, CancellationToken cancellationToken = default);

    Task<Guid> CreateRecordAsync(TenantConnection connection, Guid objectId, string name, Guid? ownerId, Guid? createdBy, string dataJson, CancellationToken cancellationToken = default);
    Task<(string Name, Guid? OwnerId, string DataJson, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)?> GetRecordRowAsync(TenantConnection connection, Guid objectId, Guid recordId, CancellationToken cancellationToken = default);
    Task<int> CountRecordsAsync(TenantConnection connection, Guid objectId, IReadOnlyList<(Guid FieldId, string Column, object Value)> filters, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<(Guid Id, string Name, Guid? OwnerId, string DataJson, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)>> ListRecordRowsAsync(TenantConnection connection, Guid objectId, IReadOnlyList<(Guid FieldId, string Column, object Value)> filters, (Guid FieldId, string Column, bool Descending)? sort, int limit, int offset, CancellationToken cancellationToken = default);
    Task UpdateRecordDataAsync(TenantConnection connection, Guid objectId, Guid recordId, string name, string dataJson, Guid? updatedBy, CancellationToken cancellationToken = default);
    Task SoftDeleteRecordAsync(TenantConnection connection, Guid objectId, Guid recordId, CancellationToken cancellationToken = default);
    Task<bool> RecordExistsAsync(TenantConnection connection, Guid objectId, Guid recordId, CancellationToken cancellationToken = default);
    Task<bool> UniqueValueInUseAsync(TenantConnection connection, Guid objectId, Guid fieldId, string column, object value, Guid? exceptRecordId, CancellationToken cancellationToken = default);
    Task DeleteRecordIndexRowsAsync(TenantConnection connection, Guid recordId, CancellationToken cancellationToken = default);
    Task InsertRecordIndexRowAsync(TenantConnection connection, Guid objectId, Guid fieldId, Guid recordId, bool isUnique, string? valText, decimal? valNum, DateTimeOffset? valDate, Guid? valRef, CancellationToken cancellationToken = default);
}

public sealed class DbMetadataStore : IMetadataStore
{
    private static ObjectDefinition ReadObject(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetBoolean(3),
        reader.GetBoolean(4),
        reader.IsDBNull(5) ? null : reader.GetGuid(5));

    private static FieldDefinition ReadField(NpgsqlDataReader reader)
    {
        var picklist = JsonSerializer.Deserialize<List<string>>(reader.GetString(10)) ?? [];
        return new FieldDefinition(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetBoolean(6),
            reader.GetBoolean(7),
            reader.GetBoolean(8),
            reader.IsDBNull(9) ? null : reader.GetGuid(9),
            picklist,
            reader.GetBoolean(11));
    }

    public async Task<ObjectDefinition?> GetObjectByApiNameAsync(TenantConnection connection, string apiName, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, api_name, label, is_system, is_deletable, name_field_id FROM objects WHERE api_name = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(apiName);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadObject(reader) : null;
    }

    public async Task<ObjectDefinition?> GetObjectByIdAsync(TenantConnection connection, Guid objectId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, api_name, label, is_system, is_deletable, name_field_id FROM objects WHERE id = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadObject(reader) : null;
    }

    public async Task<IReadOnlyList<ObjectDefinition>> ListObjectsAsync(TenantConnection connection, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, api_name, label, is_system, is_deletable, name_field_id FROM objects ORDER BY label",
            connection.Connection, connection.Transaction);
        var result = new List<ObjectDefinition>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadObject(reader));
        }
        return result;
    }

    public async Task<Guid> CreateObjectAsync(TenantConnection connection, string apiName, string label, CancellationToken cancellationToken = default, bool isSystem = false)
    {
        await using var command = new NpgsqlCommand(
            "INSERT INTO objects (tenant_id, api_name, label, is_system) VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3) RETURNING id",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(apiName);
        command.Parameters.AddWithValue(label);
        command.Parameters.AddWithValue(isSystem);
        var id = await command.ExecuteScalarAsync(cancellationToken);
        return (Guid)id!;
    }

    public async Task SetObjectNameFieldAsync(TenantConnection connection, Guid objectId, Guid fieldId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE objects SET name_field_id = $2, updated_at = now() WHERE id = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectId);
        command.Parameters.AddWithValue(fieldId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteObjectAsync(TenantConnection connection, Guid objectId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "DELETE FROM objects WHERE id = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<FieldDefinition?> GetFieldByApiNameAsync(TenantConnection connection, Guid objectId, string apiName, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT id, object_id, api_name, label, type, storage_key, required, is_unique, indexed,
                   lookup_object_id, picklist_values::text, is_secret
            FROM fields WHERE object_id = $1 AND api_name = $2
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectId);
        command.Parameters.AddWithValue(apiName);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadField(reader) : null;
    }

    public async Task<FieldDefinition?> GetFieldByIdAsync(TenantConnection connection, Guid fieldId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT id, object_id, api_name, label, type, storage_key, required, is_unique, indexed,
                   lookup_object_id, picklist_values::text, is_secret
            FROM fields WHERE id = $1
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(fieldId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadField(reader) : null;
    }

    public async Task<IReadOnlyList<FieldDefinition>> ListFieldsAsync(TenantConnection connection, Guid objectId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT id, object_id, api_name, label, type, storage_key, required, is_unique, indexed,
                   lookup_object_id, picklist_values::text, is_secret
            FROM fields WHERE object_id = $1 ORDER BY created_at
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectId);
        var result = new List<FieldDefinition>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadField(reader));
        }
        return result;
    }

    public async Task<string> NextStorageKeyAsync(TenantConnection connection, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT nextval('metadata_field_seq')",
            connection.Connection, connection.Transaction);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return "f_" + Convert.ToInt64(value);
    }

    public async Task<Guid> CreateFieldAsync(TenantConnection connection, Guid objectId, string apiName, string label, string type, string storageKey, bool required, bool isUnique, bool indexed, Guid? lookupObjectId, IReadOnlyList<string> picklistValues, bool isSecret, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO fields (tenant_id, object_id, api_name, label, type, storage_key, required,
                                is_unique, indexed, lookup_object_id, picklist_values, is_secret)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid,
                    $1, $2, $3, $4, $5, $6, $7, $8, $9, $10::jsonb, $11)
            RETURNING id
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectId);
        command.Parameters.AddWithValue(apiName);
        command.Parameters.AddWithValue(label);
        command.Parameters.AddWithValue(type);
        command.Parameters.AddWithValue(storageKey);
        command.Parameters.AddWithValue(required);
        command.Parameters.AddWithValue(isUnique);
        command.Parameters.AddWithValue(indexed);
        command.Parameters.AddWithValue(lookupObjectId.HasValue ? lookupObjectId.Value : DBNull.Value);
        command.Parameters.AddWithValue(JsonSerializer.Serialize(picklistValues));
        command.Parameters.AddWithValue(isSecret);
        var id = await command.ExecuteScalarAsync(cancellationToken);
        return (Guid)id!;
    }

    public async Task UpdateFieldLabelAsync(TenantConnection connection, Guid fieldId, string label, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE fields SET label = $2, updated_at = now() WHERE id = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(fieldId);
        command.Parameters.AddWithValue(label);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateFieldApiNameAsync(TenantConnection connection, Guid fieldId, string apiName, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE fields SET api_name = $2, updated_at = now() WHERE id = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(fieldId);
        command.Parameters.AddWithValue(apiName);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteFieldAsync(TenantConnection connection, Guid fieldId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "DELETE FROM fields WHERE id = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(fieldId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<Guid> CreateFieldSetAsync(TenantConnection connection, Guid objectId, string apiName, string label, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO field_sets (tenant_id, object_id, api_name, label)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3)
            RETURNING id
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectId);
        command.Parameters.AddWithValue(apiName);
        command.Parameters.AddWithValue(label);
        var id = await command.ExecuteScalarAsync(cancellationToken);
        return (Guid)id!;
    }

    public async Task<IReadOnlyList<FieldSet>> ListFieldSetsAsync(TenantConnection connection, Guid objectId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, api_name, label FROM field_sets WHERE object_id = $1 ORDER BY label",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectId);
        var sets = new List<(Guid Id, string ApiName, string Label)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            sets.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
        }

        var result = new List<FieldSet>();
        foreach (var set in sets)
        {
            await using var members = new NpgsqlCommand(
                """
                SELECT f.id, f.object_id, f.api_name, f.label, f.type, f.storage_key, f.required,
                       f.is_unique, f.indexed, f.lookup_object_id, f.picklist_values::text, f.is_secret
                FROM field_set_members m JOIN fields f ON f.id = m.field_id
                WHERE m.field_set_id = $1 ORDER BY m.position
                """,
                connection.Connection, connection.Transaction);
            members.Parameters.AddWithValue(set.Id);
            var fields = new List<FieldDefinition>();
            await using var memberReader = await members.ExecuteReaderAsync(cancellationToken);
            while (await memberReader.ReadAsync(cancellationToken))
            {
                fields.Add(ReadField(memberReader));
            }
            result.Add(new FieldSet(set.Id, objectId, set.ApiName, set.Label, fields));
        }
        return result;
    }

    public async Task AddFieldSetMemberAsync(TenantConnection connection, Guid fieldSetId, Guid fieldId, int position, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO field_set_members (tenant_id, field_set_id, field_id, position)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3)
            ON CONFLICT (tenant_id, field_set_id, field_id) DO UPDATE SET position = EXCLUDED.position
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(fieldSetId);
        command.Parameters.AddWithValue(fieldId);
        command.Parameters.AddWithValue(position);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RemoveFieldSetMemberAsync(TenantConnection connection, Guid fieldSetId, Guid fieldId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "DELETE FROM field_set_members WHERE field_set_id = $1 AND field_id = $2",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(fieldSetId);
        command.Parameters.AddWithValue(fieldId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MetadataDependency>> GetDependenciesAsync(TenantConnection connection, string objectApiName, string? fieldApiName, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            fieldApiName is null
                ? """
                  SELECT id, consumer_type, consumer_id, consumer_version, consumer_label,
                         target_object_api_name, target_field_api_name
                  FROM metadata_dependencies
                  WHERE target_object_api_name = $1
                  ORDER BY consumer_type, consumer_label
                  """
                : """
                  SELECT id, consumer_type, consumer_id, consumer_version, consumer_label,
                         target_object_api_name, target_field_api_name
                  FROM metadata_dependencies
                  WHERE target_object_api_name = $1 AND target_field_api_name = $2
                  ORDER BY consumer_type, consumer_label
                  """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectApiName);
        if (fieldApiName is not null)
        {
            command.Parameters.AddWithValue(fieldApiName);
        }
        var result = new List<MetadataDependency>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new MetadataDependency(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetGuid(2),
                reader.GetInt32(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }
        return result;
    }

    public async Task RecordDependencyAsync(TenantConnection connection, string consumerType, Guid consumerId, int consumerVersion, string consumerLabel, string targetObjectApiName, string? targetFieldApiName, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO metadata_dependencies
                (tenant_id, consumer_type, consumer_id, consumer_version, consumer_label,
                 target_object_api_name, target_field_api_name)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3, $4, $5, $6)
            ON CONFLICT DO NOTHING
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(consumerType);
        command.Parameters.AddWithValue(consumerId);
        command.Parameters.AddWithValue(consumerVersion);
        command.Parameters.AddWithValue(consumerLabel);
        command.Parameters.AddWithValue(targetObjectApiName);
        command.Parameters.AddWithValue(targetFieldApiName is null ? DBNull.Value : targetFieldApiName);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<Guid> CreateRecordAsync(TenantConnection connection, Guid objectId, string name, Guid? ownerId, Guid? createdBy, string dataJson, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO records (tenant_id, object_id, name, owner_id, created_by, updated_by, data)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3, $4, $4, $5::jsonb)
            RETURNING id
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectId);
        command.Parameters.AddWithValue(name);
        command.Parameters.AddWithValue(ownerId.HasValue ? ownerId.Value : DBNull.Value);
        command.Parameters.AddWithValue(createdBy.HasValue ? createdBy.Value : DBNull.Value);
        command.Parameters.AddWithValue(dataJson);
        var id = await command.ExecuteScalarAsync(cancellationToken);
        return (Guid)id!;
    }

    public async Task<(string Name, Guid? OwnerId, string DataJson, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)?> GetRecordRowAsync(TenantConnection connection, Guid objectId, Guid recordId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT name, owner_id, data::text, created_at, updated_at
            FROM records WHERE object_id = $1 AND id = $2 AND NOT is_deleted
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectId);
        command.Parameters.AddWithValue(recordId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }
        return (
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.GetString(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetFieldValue<DateTimeOffset>(4));
    }

    public async Task<int> CountRecordsAsync(TenantConnection connection, Guid objectId, IReadOnlyList<(Guid FieldId, string Column, object Value)> filters, CancellationToken cancellationToken = default)
    {
        var sql = BuildFilteredSql("SELECT COUNT(*) FROM records r", objectId, filters, null);
        await using var command = new NpgsqlCommand(sql.Sql, connection.Connection, connection.Transaction);
        foreach (var parameter in sql.Parameters)
        {
            command.Parameters.Add(parameter);
        }
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(value);
    }

    public async Task<IReadOnlyList<(Guid Id, string Name, Guid? OwnerId, string DataJson, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)>> ListRecordRowsAsync(TenantConnection connection, Guid objectId, IReadOnlyList<(Guid FieldId, string Column, object Value)> filters, (Guid FieldId, string Column, bool Descending)? sort, int limit, int offset, CancellationToken cancellationToken = default)
    {
        var sql = BuildFilteredSql(
            "SELECT r.id, r.name, r.owner_id, r.data::text, r.created_at, r.updated_at FROM records r",
            objectId, filters, sort);
        sql.Sql += " ORDER BY " + (sort.HasValue
            ? $"srt.val_{sort.Value.Column} {(sort.Value.Descending ? "DESC NULLS LAST" : "ASC NULLS LAST")}, r.created_at DESC"
            : "r.created_at DESC");
        sql.Sql += " LIMIT @limit OFFSET @offset";
        await using var command = new NpgsqlCommand(sql.Sql, connection.Connection, connection.Transaction);
        foreach (var parameter in sql.Parameters)
        {
            command.Parameters.Add(parameter);
        }
        command.Parameters.AddWithValue("limit", limit);
        command.Parameters.AddWithValue("offset", offset);
        var result = new List<(Guid, string, Guid?, string, DateTimeOffset, DateTimeOffset)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add((
                reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.GetString(3),
                reader.GetFieldValue<DateTimeOffset>(4),
                reader.GetFieldValue<DateTimeOffset>(5)));
        }
        return result;
    }

    /// <summary>
    /// Builds the shared JOIN/WHERE part for record list and count.
    /// Joins come before the WHERE clause, as SQL requires. Every
    /// filter joins record_index on one field, so only indexed fields
    /// can be filtered or sorted — a filter on a plain field is
    /// refused by the service before it gets here. Parameter names are
    /// generated (f0, f1, ...); user input never becomes SQL text.
    /// </summary>
    private static (string Sql, List<NpgsqlParameter> Parameters) BuildFilteredSql(
        string select,
        Guid objectId,
        IReadOnlyList<(Guid FieldId, string Column, object Value)> filters,
        (Guid FieldId, string Column, bool Descending)? sort)
    {
        var sql = new System.Text.StringBuilder(select);
        var parameters = new List<NpgsqlParameter>
        {
            new("object_id", objectId),
        };

        for (var i = 0; i < filters.Count; i++)
        {
            var (fieldId, column, value) = filters[i];
            sql.Append($" INNER JOIN record_index ri{i} ON ri{i}.record_id = r.id AND ri{i}.field_id = @f{i}_id AND ri{i}.val_{column} = @f{i}_val");
            parameters.Add(new NpgsqlParameter($"f{i}_id", fieldId));
            parameters.Add(new NpgsqlParameter($"f{i}_val", value));
        }

        if (sort.HasValue)
        {
            sql.Append($" LEFT JOIN record_index srt ON srt.record_id = r.id AND srt.field_id = @sort_id");
            parameters.Add(new NpgsqlParameter("sort_id", sort.Value.FieldId));
        }

        sql.Append(" WHERE r.object_id = @object_id AND NOT r.is_deleted");
        return (sql.ToString(), parameters);
    }

    public async Task UpdateRecordDataAsync(TenantConnection connection, Guid objectId, Guid recordId, string name, string dataJson, Guid? updatedBy, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE records SET name = $3, data = $4::jsonb, updated_by = $5, updated_at = now()
            WHERE object_id = $1 AND id = $2 AND NOT is_deleted
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectId);
        command.Parameters.AddWithValue(recordId);
        command.Parameters.AddWithValue(name);
        command.Parameters.AddWithValue(dataJson);
        command.Parameters.AddWithValue(updatedBy.HasValue ? updatedBy.Value : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SoftDeleteRecordAsync(TenantConnection connection, Guid objectId, Guid recordId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE records SET is_deleted = true, updated_at = now() WHERE object_id = $1 AND id = $2 AND NOT is_deleted",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectId);
        command.Parameters.AddWithValue(recordId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> RecordExistsAsync(TenantConnection connection, Guid objectId, Guid recordId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM records WHERE object_id = $1 AND id = $2 AND NOT is_deleted)",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectId);
        command.Parameters.AddWithValue(recordId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is bool exists && exists;
    }

    public async Task<bool> UniqueValueInUseAsync(TenantConnection connection, Guid objectId, Guid fieldId, string column, object value, Guid? exceptRecordId, CancellationToken cancellationToken = default)
    {
        // Deleted records lose their index rows on soft delete, so a
        // deleted value never blocks reuse. The check is done in code
        // as well as by the partial unique index in the migration.
        var sql = $"""
            SELECT EXISTS (
                SELECT 1 FROM record_index ri
                JOIN records r ON r.id = ri.record_id AND r.tenant_id = ri.tenant_id
                WHERE ri.object_id = $1 AND ri.field_id = $2 AND ri.val_{column} = $3 AND NOT r.is_deleted
                {(exceptRecordId.HasValue ? "AND ri.record_id <> $4" : "")}
            )
            """;
        await using var command = new NpgsqlCommand(sql, connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectId);
        command.Parameters.AddWithValue(fieldId);
        command.Parameters.AddWithValue(value);
        if (exceptRecordId.HasValue)
        {
            command.Parameters.AddWithValue(exceptRecordId.Value);
        }
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is bool exists && exists;
    }

    public async Task DeleteRecordIndexRowsAsync(TenantConnection connection, Guid recordId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "DELETE FROM record_index WHERE record_id = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(recordId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task InsertRecordIndexRowAsync(TenantConnection connection, Guid objectId, Guid fieldId, Guid recordId, bool isUnique, string? valText, decimal? valNum, DateTimeOffset? valDate, Guid? valRef, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO record_index (tenant_id, object_id, field_id, record_id, is_unique, val_text, val_num, val_date, val_ref)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3, $4, $5, $6, $7, $8)
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(objectId);
        command.Parameters.AddWithValue(fieldId);
        command.Parameters.AddWithValue(recordId);
        command.Parameters.AddWithValue(isUnique);
        command.Parameters.AddWithValue(valText is null ? DBNull.Value : valText);
        command.Parameters.AddWithValue(valNum.HasValue ? valNum.Value : DBNull.Value);
        command.Parameters.AddWithValue(valDate.HasValue ? valDate.Value : DBNull.Value);
        command.Parameters.AddWithValue(valRef.HasValue ? valRef.Value : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
