using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Platform.Infrastructure.Redis;
using Platform.Infrastructure.Security;

namespace Platform.Infrastructure;

/// <summary>
/// Startup checks that run before the API serves tenant data.
///
/// 1. Database role: the app must never run as a PostgreSQL
///    superuser — a superuser bypasses row-level security, so tenant
///    isolation would be off. If the app login is a superuser, the
///    host refuses to start with a clear fatal error. The check needs
///    a database connection: if the database cannot be reached yet
///    (still starting, or the login is not created yet), startup
///    continues with a loud warning and the check retries in the
///    background until it succeeds — the API cannot serve tenant data
///    without the database anyway, so a superuser login is always
///    caught before any tenant row is served. If the retry ever finds
///    a superuser, the host stops at once.
/// 2. Key vault: the local development vault needs its master key.
///    A missing key fails startup at once, so a missing key is loud
///    instead of silently insecure.
/// 3. Redis: when no Redis connection string is configured, caching
///    is off. That is logged at startup so nobody mistakes "no Redis"
///    for "cached forever": effective permissions are then cached in
///    memory for up to 1 hour per process (version-keyed), and token
///    revocations are forgotten on restart. Development only — never
///    use it with real tenant data.
/// </summary>
public sealed class StartupChecksHostedService : IHostedService
{
    private static readonly TimeSpan RoleRecheckDelay = TimeSpan.FromSeconds(5);

    // The key-vault probe only proves the master key is configured;
    // it derives a key for a tenant id that never exists, throws it
    // away, and never logs it.
    private static readonly Guid KeyVaultProbeTenantId = Guid.Empty;

    private readonly ITenantConnectionFactory connectionFactory;
    private readonly RedisOptions redisOptions;
    private readonly IKeyVault keyVault;
    private readonly IHostApplicationLifetime lifetime;
    private readonly ILogger<StartupChecksHostedService> logger;
    private CancellationTokenSource? recheckCts;
    private Task? recheckTask;

    public StartupChecksHostedService(
        ITenantConnectionFactory connectionFactory,
        RedisOptions redisOptions,
        IKeyVault keyVault,
        IHostApplicationLifetime lifetime,
        ILogger<StartupChecksHostedService> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(redisOptions);
        ArgumentNullException.ThrowIfNull(keyVault);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(logger);
        this.connectionFactory = connectionFactory;
        this.redisOptions = redisOptions;
        this.keyVault = keyVault;
        this.lifetime = lifetime;
        this.logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        LogRedisStatus();

        // Fail fast when the key vault has no master key: the host
        // must not start in a state where secrets cannot be
        // encrypted. LocalDevKeyVault throws a clear message.
        await keyVault.GetDataKeyAsync(KeyVaultProbeTenantId, cancellationToken);

        var outcome = await TryCheckDatabaseRoleAsync(cancellationToken);
        switch (outcome)
        {
            case RoleCheckResult.NotSuperuser:
                return;
            case RoleCheckResult.Superuser:
                throw new InvalidOperationException(
                    "Refusing to start: the API is running as a PostgreSQL superuser. " +
                    "A superuser bypasses row-level security, so tenant isolation would be off. " +
                    "Create a limited app login (see README, database logins) and run the API as that login.");
            default:
                // The database could not be reached, or the login does
                // not exist yet: warn loudly and keep checking in the
                // background. The first successful check decides.
                logger.LogWarning(
                    "Could not verify the database role at startup, so the superuser check has not run yet. " +
                    "The API is starting, but it cannot serve tenant data until the database is reachable, " +
                    "and the check will run then. Fix the database connection and restart if this keeps appearing.");
                recheckCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                recheckTask = RecheckDatabaseRoleAsync(recheckCts.Token);
                return;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (recheckCts is not null)
        {
            await recheckCts.CancelAsync();
        }
        if (recheckTask is not null)
        {
            try
            {
                await recheckTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Stopping: the recheck task is cancelled with the host.
            }
        }
    }

    private void LogRedisStatus()
    {
        if (redisOptions.Enabled)
        {
            logger.LogInformation("Redis caching is on.");
            return;
        }

        logger.LogWarning(
            "Redis is not configured (Redis:ConnectionString is empty), so caching is off. " +
            "Effective permissions are cached in memory for up to 1 hour per process (version-keyed), " +
            "and token revocations are forgotten on restart. Development only — do not use this with real tenant data.");
    }

    private async Task RecheckDatabaseRoleAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(RoleRecheckDelay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var outcome = await TryCheckDatabaseRoleAsync(cancellationToken);
            switch (outcome)
            {
                case RoleCheckResult.NotSuperuser:
                    logger.LogInformation("Database role check passed on retry.");
                    return;
                case RoleCheckResult.Superuser:
                    logger.LogCritical(
                        "Refusing to serve tenant data: the API is running as a PostgreSQL superuser. " +
                        "A superuser bypasses row-level security, so tenant isolation is off. " +
                        "Stopping the host. Create a limited app login (see README, database logins) and restart as that login.");
                    lifetime.StopApplication();
                    return;
                default:
                    logger.LogWarning("Still cannot verify the database role; will keep checking.");
                    break;
            }
        }
    }

    private enum RoleCheckResult
    {
        NotSuperuser,
        Superuser,
        Unavailable,
    }

    private async Task<RoleCheckResult> TryCheckDatabaseRoleAsync(CancellationToken cancellationToken)
    {
        NpgsqlConnection connection;
        try
        {
            connection = await connectionFactory.CreateAdminConnectionAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not open a database connection to check the database role.");
            return RoleCheckResult.Unavailable;
        }

        await using var _ = connection;
        try
        {
            await using var command = new NpgsqlCommand(
                "SELECT rolsuper FROM pg_roles WHERE rolname = current_user", connection);
            var value = await command.ExecuteScalarAsync(cancellationToken);
            if (value is not bool isSuperuser)
            {
                logger.LogWarning(
                    "Could not verify the database role: the current login has no row in pg_roles. " +
                    "Treating the check as unavailable and will retry.");
                return RoleCheckResult.Unavailable;
            }

            if (isSuperuser)
            {
                logger.LogCritical(
                    "The API is running as PostgreSQL superuser '{User}'. " +
                    "A superuser bypasses row-level security, so tenant isolation is off.",
                    connection.UserName);
                return RoleCheckResult.Superuser;
            }

            logger.LogInformation(
                "Database role '{User}' is not a superuser; row-level security is active.", connection.UserName);
            return RoleCheckResult.NotSuperuser;
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not check the database role.");
            return RoleCheckResult.Unavailable;
        }
    }
}
