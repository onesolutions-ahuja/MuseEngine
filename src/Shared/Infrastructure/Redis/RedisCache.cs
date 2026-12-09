using StackExchange.Redis;

namespace Platform.Infrastructure.Redis;

/// <summary>
/// Redis settings. Phase 1: configuration placeholder only. The API
/// starts with caching disabled when no connection string is set, so a
/// local run does not need Redis. Later phases use Redis for the
/// effective-permission cache, sessions and the token revocation list,
/// with the cache key including a permission version number so edits
/// take effect at once (see the plan).
/// </summary>
public sealed record RedisOptions(string? ConnectionString)
{
    public bool Enabled => !string.IsNullOrWhiteSpace(ConnectionString);
}

public interface IRedisCache
{
    Task<string?> GetStringAsync(string key, CancellationToken cancellationToken = default);
    Task SetStringAsync(string key, string value, TimeSpan? expiry = null, CancellationToken cancellationToken = default);
}

public sealed class RedisCache : IRedisCache, IDisposable
{
    private readonly Lazy<ConnectionMultiplexer>? connection;

    public RedisCache(RedisOptions options)
    {
        if (options.Enabled)
        {
            connection = new Lazy<ConnectionMultiplexer>(
                () => ConnectionMultiplexer.Connect(options.ConnectionString!));
        }
    }

    public bool Enabled => connection is not null;

    public async Task<string?> GetStringAsync(string key, CancellationToken cancellationToken = default)
    {
        if (connection is null)
        {
            return null;
        }

        var database = connection.Value.GetDatabase();
        return await database.StringGetAsync(key);
    }

    public async Task SetStringAsync(
        string key,
        string value,
        TimeSpan? expiry = null,
        CancellationToken cancellationToken = default)
    {
        if (connection is null)
        {
            return;
        }

        var database = connection.Value.GetDatabase();
        await database.StringSetAsync(key, value, expiry);
    }

    public void Dispose()
    {
        if (connection is { IsValueCreated: true })
        {
            connection.Value.Dispose();
        }
    }
}
