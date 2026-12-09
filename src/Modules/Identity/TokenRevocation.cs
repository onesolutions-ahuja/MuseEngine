using System.Collections.Concurrent;
using Platform.Infrastructure.Redis;

namespace Platform.Modules.Identity;

/// <summary>
/// The token revocation list (Module 1, from the plan). Logout and user
/// deactivation revoke a token before its 4 hours run out, so a stolen
/// token stops working at once. The plan stores this list in Redis; when
/// Redis is not configured (local development), an in-memory list is used
/// instead — it is per-process, so a restart forgets revocations. That is
/// documented in the README and is only acceptable for local development.
/// </summary>
public interface ITokenRevocationStore
{
    Task<bool> IsRevokedAsync(string tokenId, CancellationToken cancellationToken = default);
    Task RevokeAsync(string tokenId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);
}

public sealed class InMemoryTokenRevocationStore : ITokenRevocationStore
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> revoked = new();

    public Task<bool> IsRevokedAsync(string tokenId, CancellationToken cancellationToken = default)
    {
        if (!revoked.TryGetValue(tokenId, out var expiresAt))
        {
            return Task.FromResult(false);
        }

        if (expiresAt <= DateTimeOffset.UtcNow)
        {
            // The token has expired anyway; drop the entry.
            revoked.TryRemove(tokenId, out _);
            return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }

    public Task RevokeAsync(string tokenId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenId);
        revoked[tokenId] = expiresAt;
        return Task.CompletedTask;
    }
}

public sealed class RedisTokenRevocationStore : ITokenRevocationStore
{
    private readonly IRedisCache cache;

    public RedisTokenRevocationStore(IRedisCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        this.cache = cache;
    }

    public async Task<bool> IsRevokedAsync(string tokenId, CancellationToken cancellationToken = default)
    {
        var value = await cache.GetStringAsync(RevocationKey(tokenId), cancellationToken);
        return value is not null;
    }

    public async Task RevokeAsync(string tokenId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenId);
        var lifetime = expiresAt - DateTimeOffset.UtcNow;
        if (lifetime <= TimeSpan.Zero)
        {
            return;
        }

        await cache.SetStringAsync(RevocationKey(tokenId), "1", lifetime, cancellationToken);
    }

    internal static string RevocationKey(string tokenId) => "museengine:revoked:" + tokenId;
}
