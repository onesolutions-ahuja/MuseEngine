using System.Text.Json;
using Npgsql;

namespace Platform.Infrastructure;

/// <summary>
/// One row of the audit_log table: who changed what metadata, and when.
/// All metadata changes and publishes go here (see the plan).
/// </summary>
public sealed record AuditLogEntry(
    Guid TenantId,
    Guid? UserId,
    string Action,
    string EntityType,
    string EntityId,
    string DetailsJson,
    DateTimeOffset CreatedAt);

public interface IAuditLogWriter
{
    Task WriteAsync(
        TenantConnection tenantConnection,
        Guid? userId,
        string action,
        string entityType,
        string entityId,
        object? details,
        CancellationToken cancellationToken = default);
}

public sealed class AuditLogWriter : IAuditLogWriter
{
    public async Task WriteAsync(
        TenantConnection tenantConnection,
        Guid? userId,
        string action,
        string entityType,
        string entityId,
        object? details,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        ArgumentException.ThrowIfNullOrWhiteSpace(entityType);
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);

        var detailsJson = details is null
            ? "{}"
            : JsonSerializer.Serialize(details);

        // No WHERE tenant_id filter is needed here: the RLS policy on
        // audit_log only allows inserting rows for the tenant set on
        // this connection, and the tenant_id value below must match it.
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO audit_log (tenant_id, user_id, action, entity_type, entity_id, details)
            VALUES (
                NULLIF(current_setting('app.tenant_id', true), '')::uuid,
                $1, $2, $3, $4, $5::jsonb)
            """,
            tenantConnection.Connection,
            tenantConnection.Transaction);
        command.Parameters.AddWithValue(userId.HasValue ? userId.Value : DBNull.Value);
        command.Parameters.AddWithValue(action);
        command.Parameters.AddWithValue(entityType);
        command.Parameters.AddWithValue(entityId);
        command.Parameters.AddWithValue(detailsJson);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
