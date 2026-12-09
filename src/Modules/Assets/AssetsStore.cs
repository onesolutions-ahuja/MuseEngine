using Npgsql;
using Platform.Infrastructure;

namespace Platform.Modules.Assets;

/// <summary>
/// Raw SQL for the assets library (migration 011). Tenant tables
/// take the tenant id as an explicit parameter on every read and
/// write: RLS on the tenant-scoped connection is the second line of
/// defence, but local dev runs the API as the postgres superuser,
/// which bypasses RLS — an unfiltered query would then see another
/// tenant's files. The bytes themselves are never in this store; the
/// service writes them to disk and only the storage key lives here.
/// </summary>
public interface IAssetsStore
{
    /// <summary>
    /// Inserts the row for an asset whose id the caller already chose:
    /// the service picks the id first, because the file on disk is
    /// named after it (<c>&lt;asset-id&gt;.&lt;ext&gt;</c>).
    /// </summary>
    Task CreateAsync(TenantConnection connection, Guid tenantId, Guid assetId, string name, string mimeType, long sizeBytes, string storageKey, Guid? createdBy, CancellationToken cancellationToken = default);
    Task<Asset?> GetAsync(TenantConnection connection, Guid tenantId, Guid assetId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Asset>> ListAsync(TenantConnection connection, Guid tenantId, CancellationToken cancellationToken = default);
    Task DeleteAsync(TenantConnection connection, Guid tenantId, Guid assetId, CancellationToken cancellationToken = default);
}

public sealed class DbAssetsStore : IAssetsStore
{
    private const string AssetColumns =
        "id, tenant_id, name, mime_type, size_bytes, storage_key, created_by, created_at";

    private static Asset ReadAsset(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetInt64(4),
        reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetGuid(6),
        reader.GetFieldValue<DateTimeOffset>(7));

    public async Task CreateAsync(TenantConnection connection, Guid tenantId, Guid assetId, string name, string mimeType, long sizeBytes, string storageKey, Guid? createdBy, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO assets (tenant_id, id, name, mime_type, size_bytes, storage_key, created_by)
            VALUES (@tenantId, @id, @name, @mimeType, @sizeBytes, @storageKey, @createdBy)
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@id", assetId);
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.AddWithValue("@mimeType", mimeType);
        command.Parameters.AddWithValue("@sizeBytes", sizeBytes);
        command.Parameters.AddWithValue("@storageKey", storageKey);
        command.Parameters.AddWithValue("@createdBy", createdBy ?? (object)DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<Asset?> GetAsync(TenantConnection connection, Guid tenantId, Guid assetId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {AssetColumns} FROM assets WHERE tenant_id = @tenantId AND id = @id",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@id", assetId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAsset(reader) : null;
    }

    public async Task<IReadOnlyList<Asset>> ListAsync(TenantConnection connection, Guid tenantId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {AssetColumns} FROM assets WHERE tenant_id = @tenantId ORDER BY created_at DESC",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        var result = new List<Asset>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadAsset(reader));
        }
        return result;
    }

    public async Task DeleteAsync(TenantConnection connection, Guid tenantId, Guid assetId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "DELETE FROM assets WHERE tenant_id = @tenantId AND id = @id",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@id", assetId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
