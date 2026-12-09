using System.Collections.Concurrent;
using System.Text.Json;
using Platform.Infrastructure.Redis;

namespace Platform.Modules.Security;

/// <summary>
/// The effective-permission cache. The cache key includes the tenant's
/// permission version (see permission_versions), so a permission edit
/// takes effect at once: the next read uses a different key and misses.
/// Redis when configured, in-memory (per process, local development
/// only) when it is not — the same split as the token revocation list.
/// </summary>
public interface IEffectivePermissionCache
{
    Task<EffectivePermissions?> GetAsync(Guid tenantId, Guid userId, long version, CancellationToken cancellationToken = default);
    Task SetAsync(EffectivePermissions permissions, CancellationToken cancellationToken = default);
    Task InvalidateAsync(Guid tenantId, Guid userId, CancellationToken cancellationToken = default);
}

public sealed class EffectivePermissionCache : IEffectivePermissionCache
{
    private readonly IRedisCache redis;
    private readonly ConcurrentDictionary<string, (EffectivePermissions Permissions, DateTimeOffset StoredAt)> memory = new();

    public EffectivePermissionCache(IRedisCache redis)
    {
        ArgumentNullException.ThrowIfNull(redis);
        this.redis = redis;
    }

    internal static string CacheKey(Guid tenantId, Guid userId, long version) =>
        $"museengine:permissions:{tenantId:N}:{userId:N}:v{version}";

    public async Task<EffectivePermissions?> GetAsync(Guid tenantId, Guid userId, long version, CancellationToken cancellationToken = default)
    {
        var key = CacheKey(tenantId, userId, version);
        var json = await redis.GetStringAsync(key, cancellationToken);
        if (json is not null)
        {
            return Deserialize(json);
        }

        if (memory.TryGetValue(key, out var entry) && entry.StoredAt > DateTimeOffset.UtcNow.AddHours(-1))
        {
            return entry.Permissions;
        }

        return null;
    }

    public async Task SetAsync(EffectivePermissions permissions, CancellationToken cancellationToken = default)
    {
        var key = CacheKey(permissions.TenantId, permissions.UserId, permissions.Version);
        await redis.SetStringAsync(key, Serialize(permissions), TimeSpan.FromHours(1), cancellationToken);
        memory[key] = (permissions, DateTimeOffset.UtcNow);
    }

    public Task InvalidateAsync(Guid tenantId, Guid userId, CancellationToken cancellationToken = default)
    {
        // The versioned key makes invalidation a no-op for correctness:
        // after a bump, the next read looks up a new key and misses.
        // Dropping the in-memory entry for the old version is still
        // done here so a stale entry is never served by mistake.
        foreach (var key in memory.Keys.Where(k => k.StartsWith($"museengine:permissions:{tenantId:N}:{userId:N}:", StringComparison.Ordinal)).ToList())
        {
            memory.TryRemove(key, out _);
        }

        return Task.CompletedTask;
    }

    private static string Serialize(EffectivePermissions permissions) => JsonSerializer.Serialize(new StoredPermissions(
        permissions.TenantId,
        permissions.UserId,
        permissions.Version,
        permissions.Objects.ToDictionary(
            kv => kv.Key,
            kv => new[] { kv.Value.CanRead, kv.Value.CanCreate, kv.Value.CanEdit, kv.Value.CanDelete, kv.Value.ViewAll, kv.Value.ModifyAll }),
        permissions.Fields.ToDictionary(
            kv => kv.Key.ObjectApiName + "\n" + kv.Key.FieldApiName,
            kv => new[] { kv.Value.CanRead, kv.Value.CanEdit }),
        permissions.SystemPermissions.ToArray(),
        permissions.AppPermissions.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray())));

    private static EffectivePermissions? Deserialize(string json)
    {
        var stored = JsonSerializer.Deserialize<StoredPermissions>(json);
        if (stored is null)
        {
            return null;
        }

        return new EffectivePermissions(
            stored.TenantId,
            stored.UserId,
            stored.Version,
            stored.Objects.ToDictionary(
                kv => kv.Key,
                kv => new ObjectPermissions(kv.Value[0], kv.Value[1], kv.Value[2], kv.Value[3], kv.Value[4], kv.Value[5])),
            stored.Fields.ToDictionary(
                kv => (kv.Key.Split('\n')[0], kv.Key.Split('\n')[1]),
                kv => new FieldPermissions(kv.Value[0], kv.Value[1])),
            stored.SystemPermissions.ToHashSet(StringComparer.Ordinal),
            stored.AppPermissions.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<string>)kv.Value.ToHashSet(StringComparer.Ordinal)));
    }

    private sealed record StoredPermissions(
        Guid TenantId,
        Guid UserId,
        long Version,
        Dictionary<string, bool[]> Objects,
        Dictionary<string, bool[]> Fields,
        string[] SystemPermissions,
        Dictionary<Guid, string[]> AppPermissions);
}
