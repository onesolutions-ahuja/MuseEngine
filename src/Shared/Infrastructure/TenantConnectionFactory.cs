using Npgsql;

namespace Platform.Infrastructure;

/// <summary>
/// A database connection already scoped to one tenant.
/// The connection has an open transaction with
/// <c>SET LOCAL app.tenant_id = '&lt;id&gt;'</c> applied, so PostgreSQL
/// row-level security filters every tenant table — even if the query
/// itself forgets a tenant filter. SET LOCAL ends with the transaction,
/// so connection pooling stays safe.
/// </summary>
public sealed class TenantConnection : IAsyncDisposable
{
    private readonly NpgsqlConnection connection;
    private readonly NpgsqlTransaction transaction;
    private bool committed;

    internal TenantConnection(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        this.connection = connection;
        this.transaction = transaction;
    }

    public NpgsqlConnection Connection => connection;

    public NpgsqlTransaction Transaction => transaction;

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        await transaction.CommitAsync(cancellationToken);
        committed = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (!committed)
        {
            await transaction.RollbackAsync();
        }

        await transaction.DisposeAsync();
        await connection.DisposeAsync();
    }
}

/// <summary>
/// Opens database connections. Application code must only ever use
/// <see cref="CreateTenantConnectionAsync"/>: the admin connection is
/// for migrations and setup only, never for tenant data.
/// </summary>
public interface ITenantConnectionFactory
{
    Task<TenantConnection> CreateTenantConnectionAsync(
        TenantContext tenant,
        CancellationToken cancellationToken = default);

    Task<NpgsqlConnection> CreateAdminConnectionAsync(
        CancellationToken cancellationToken = default);
}

public sealed class TenantConnectionFactory : ITenantConnectionFactory
{
    private readonly string connectionString;

    public TenantConnectionFactory(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        this.connectionString = connectionString;
    }

    public async Task<TenantConnection> CreateTenantConnectionAsync(
        TenantContext tenant,
        CancellationToken cancellationToken = default)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Set the tenant for this transaction only. The RLS policy on
        // every tenant table reads this setting. A missing setting means
        // the policy matches nothing, so the connection sees no tenant rows.
        await using var command = new NpgsqlCommand(
            "SELECT set_config('app.tenant_id', $1, true)", connection, transaction);
        command.Parameters.AddWithValue(tenant.TenantId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);

        return new TenantConnection(connection, transaction);
    }

    public Task<NpgsqlConnection> CreateAdminConnectionAsync(
        CancellationToken cancellationToken = default)
    {
        // No tenant is set on this connection. It must only be used by
        // MigrationRunner and one-off setup. Application code that reads
        // or writes tenant data through it would bypass tenant scoping
        // in code (RLS still applies to the table owner when forced, but
        // the app must never rely on that).
        var connection = new NpgsqlConnection(connectionString);
        return OpenAsync(connection, cancellationToken);

        static async Task<NpgsqlConnection> OpenAsync(
            NpgsqlConnection connection,
            CancellationToken cancellationToken)
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
    }
}
