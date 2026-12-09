using Platform.Infrastructure.Redis;
using Platform.Modules.Security;

namespace Platform.Tests;

/// <summary>
/// Module 4 rules that need no database: the union of a base profile
/// and extra permission sets, the object+field rule, the role tree
/// walk, and the versioned permission cache.
/// </summary>
public sealed class PermissionModelTests
{
    [Fact]
    public void ObjectPermissions_Union_TakesMostPermissiveValue()
    {
        var baseProfile = new ObjectPermissions(CanRead: true, CanCreate: false, CanEdit: false, CanDelete: false, ViewAll: false, ModifyAll: false);
        var extra = new ObjectPermissions(CanRead: false, CanCreate: true, CanEdit: true, CanDelete: false, ViewAll: false, ModifyAll: false);
        var merged = baseProfile.Union(extra);
        Assert.True(merged.CanRead);
        Assert.True(merged.CanCreate);
        Assert.True(merged.CanEdit);
        Assert.False(merged.CanDelete);
    }

    [Fact]
    public void ObjectPermissions_ViewAll_ImpliesRead_And_ModifyAll_ImpliesEditAndDelete()
    {
        var permissions = new ObjectPermissions(false, false, false, false, ViewAll: true, ModifyAll: true).WithImplied();
        Assert.True(permissions.CanRead);
        Assert.True(permissions.CanEdit);
        Assert.True(permissions.CanDelete);
    }

    [Fact]
    public void FieldRead_Needs_ObjectRead_And_FieldRead()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var withObjectReadOnly = new EffectivePermissions(
            tenantId, userId, 1,
            new Dictionary<string, ObjectPermissions> { ["sale"] = new ObjectPermissions(true, false, false, false, false, false) },
            new Dictionary<(string, string), FieldPermissions> { [("sale", "price")] = new FieldPermissions(true, false) },
            new HashSet<string>(),
            new Dictionary<Guid, IReadOnlySet<string>>());
        Assert.True(withObjectReadOnly.CanReadField("sale", "price"));

        // Field allows read, but the object does not: denied.
        var withoutObjectRead = withObjectReadOnly with
        {
            Objects = new Dictionary<string, ObjectPermissions> { ["sale"] = ObjectPermissions.Empty },
        };
        Assert.False(withoutObjectRead.CanReadField("sale", "price"));

        // Object allows read, but the field does not: denied.
        var withoutFieldRead = withObjectReadOnly with
        {
            Fields = new Dictionary<(string, string), FieldPermissions> { [("sale", "price")] = new FieldPermissions(false, false) },
        };
        Assert.False(withoutFieldRead.CanReadField("sale", "price"));

        // Unknown object or field: denied (no permission means no access).
        Assert.False(withObjectReadOnly.CanReadField("unknown", "price"));
        Assert.False(withObjectReadOnly.CanReadField("sale", "unknown"));
    }

    [Fact]
    public void FieldEdit_Needs_ObjectEdit_And_FieldEdit()
    {
        var effective = new EffectivePermissions(
            Guid.NewGuid(), Guid.NewGuid(), 1,
            new Dictionary<string, ObjectPermissions> { ["sale"] = new ObjectPermissions(true, false, true, false, false, false) },
            new Dictionary<(string, string), FieldPermissions> { [("sale", "price")] = new FieldPermissions(true, true) },
            new HashSet<string>(),
            new Dictionary<Guid, IReadOnlySet<string>>());
        Assert.True(effective.CanEditField("sale", "price"));
        Assert.False(effective.CanEditField("sale", "name"));
    }

    [Fact]
    public void RoleTree_WalkAncestors_ReturnsNearestFirst_And_RefusesCycle()
    {
        var root = new Role(Guid.NewGuid(), null, "Admin", "");
        var middle = new Role(Guid.NewGuid(), root.Id, "Manager", "");
        var leaf = new Role(Guid.NewGuid(), middle.Id, "Staff", "");
        var roles = new[] { leaf, middle, root };

        var ancestors = PermissionService.WalkAncestors(roles, leaf.ParentRoleId);
        Assert.Equal(2, ancestors.Count);
        Assert.Equal(middle.Id, ancestors[0].Id);
        Assert.Equal(root.Id, ancestors[1].Id);
        Assert.Empty(PermissionService.WalkAncestors(roles, root.ParentRoleId));

        // A cycle: root's parent points back at the leaf.
        var cyclic = new[]
        {
            new Role(root.Id, leaf.Id, "Admin", ""),
            middle, leaf,
        };
        Assert.Throws<InvalidOperationException>(() => PermissionService.WalkAncestors(cyclic, leaf.ParentRoleId));
    }

    [Fact]
    public async Task PermissionCache_KeyIncludesVersion_SoAnEditMisses()
    {
        var cache = new EffectivePermissionCache(new NoRedisCache());
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var version1 = new EffectivePermissions(
            tenantId, userId, 1,
            new Dictionary<string, ObjectPermissions> { ["sale"] = new ObjectPermissions(true, false, false, false, false, false) },
            new Dictionary<(string, string), FieldPermissions>(),
            new HashSet<string>(),
            new Dictionary<Guid, IReadOnlySet<string>>());

        await cache.SetAsync(version1);
        Assert.NotNull(await cache.GetAsync(tenantId, userId, 1));

        // After a permission edit the version bumps: the old entry is
        // never served for the new version, so the edit takes effect
        // at once. This is the cache-invalidation rule.
        Assert.Null(await cache.GetAsync(tenantId, userId, 2));

        var version2 = version1 with
        {
            Version = 2,
            Objects = new Dictionary<string, ObjectPermissions> { ["sale"] = ObjectPermissions.Empty },
        };
        await cache.SetAsync(version2);
        var reloaded = await cache.GetAsync(tenantId, userId, 2);
        Assert.NotNull(reloaded);
        Assert.False(reloaded!.Object("sale").CanRead);

        // Invalidating drops the in-memory entry for that user.
        await cache.InvalidateAsync(tenantId, userId);
        Assert.Null(await cache.GetAsync(tenantId, userId, 2));
    }

    /// <summary>Redis is not configured in these tests: the cache must fall back to memory.</summary>
    private sealed class NoRedisCache : IRedisCache
    {
        public Task<string?> GetStringAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task SetStringAsync(string key, string value, TimeSpan? expiry = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
