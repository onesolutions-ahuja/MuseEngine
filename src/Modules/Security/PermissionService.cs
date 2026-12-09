using Platform.Infrastructure;

namespace Platform.Modules.Security;

/// <summary>
/// Thrown by the data layer when a user tries to use an object or field
/// they have no permission for. Callers turn this into a 403; the
/// message never says which permission is missing beyond the object
/// name, so it cannot be used to probe other tenants' metadata.
/// </summary>
public sealed class PermissionDeniedException : Exception
{
    public PermissionDeniedException(string message) : base(message)
    {
    }
}

/// <summary>
/// Module 4 — users, roles and permissions (Salesforce model minus
/// sharing rules). All records are visible for now; filters are used
/// instead of sharing rules, and sharing rules can be added later.
///
/// Rules, from the plan and the project decisions:
/// - Permissions come only from permission sets. One set per user is
///   the base profile; extra sets add more. The effective permission
///   is the union (most permissive wins) across all assigned sets.
/// - Each object and each field has its own permission. A field is
///   readable only when the object AND the field allow read; editable
///   only when the object AND the field allow edit.
/// - Roles form a tree but grant no permission by themselves.
/// - Checks happen in the data layer (here), never in UI code, so a
///   generated app cannot skip them.
/// - Every permission change bumps the tenant's permission version, so
///   the cached effective permissions (keyed by that version) are
///   stale at once. There is no sharing-rule table at all.
/// </summary>
public interface IPermissionService
{
    /// <summary>System permission names the platform knows. Unknown names are refused.</summary>
    IReadOnlySet<string> KnownSystemPermissions { get; }

    /// <summary>
    /// One call that loads a user's platform AND app permissions together,
    /// with no duplicates. This is the call App Studio and App Runner use.
    /// </summary>
    Task<EffectivePermissions> GetEffectivePermissionsAsync(TenantContext tenant, CancellationToken cancellationToken = default);

    /// <summary>Data-layer check: throws <see cref="PermissionDeniedException"/> when the user may not read the object.</summary>
    Task RequireObjectReadAsync(TenantContext tenant, string objectApiName, CancellationToken cancellationToken = default);

    /// <summary>Data-layer check: throws when the user may not edit the object.</summary>
    Task RequireObjectEditAsync(TenantContext tenant, string objectApiName, CancellationToken cancellationToken = default);

    /// <summary>Data-layer check: throws when the user may not read the field (object read AND field read).</summary>
    Task RequireFieldReadAsync(TenantContext tenant, string objectApiName, string fieldApiName, CancellationToken cancellationToken = default);

    /// <summary>Data-layer check: throws when the user may not edit the field (object edit AND field edit).</summary>
    Task RequireFieldEditAsync(TenantContext tenant, string objectApiName, string fieldApiName, CancellationToken cancellationToken = default);

    /// <summary>Returns only the field names the user may read, in the order given.</summary>
    Task<IReadOnlyList<string>> FilterReadableFieldsAsync(TenantContext tenant, string objectApiName, IReadOnlyList<string> fieldApiNames, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Role>> GetRolesAsync(TenantContext tenant, CancellationToken cancellationToken = default);
    Task<bool> HasAnyPermissionSetsAsync(TenantContext tenant, CancellationToken cancellationToken = default);
    Task<bool> HasAnyManageUsersHolderAsync(TenantContext tenant, CancellationToken cancellationToken = default);
    Task<bool> HasAnyManageObjectsHolderAsync(TenantContext tenant, CancellationToken cancellationToken = default);

    /// <summary>
    /// True when the caller is their tenant's superadmin (the user
    /// the platform auto-creates with each tenant). Admin gates use
    /// this for the first-admin bootstrap: while nobody holds a
    /// permission yet, only the tenant superadmin may use it — any
    /// other signed-in user is refused, so a second user cannot make
    /// themself admin. Once someone holds the permission, only
    /// holders may use it.
    /// </summary>
    Task<bool> IsTenantSuperadminAsync(TenantContext tenant, CancellationToken cancellationToken = default);

    /// <summary>
    /// True when any assigned user holds the named system permission
    /// in this tenant. This only reports whether anyone holds it; it
    /// never grants access by itself. Admin gates combine it with
    /// <see cref="IsTenantSuperadminAsync"/>: while nobody holds the
    /// permission yet, only the tenant superadmin may do the action.
    /// </summary>
    Task<bool> HasAnySystemPermissionHolderAsync(TenantContext tenant, string systemPermission, CancellationToken cancellationToken = default);
    Task<bool> HasAnyManageCompanySettingHolderAsync(TenantContext tenant, CancellationToken cancellationToken = default);
    Task<bool> HasAnyManageCredentialsHolderAsync(TenantContext tenant, CancellationToken cancellationToken = default);
    Task<Guid> CreateRoleAsync(TenantContext tenant, Guid? parentRoleId, string name, string description, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Role>> GetRoleAncestorsAsync(TenantContext tenant, Guid roleId, CancellationToken cancellationToken = default);
    Task<Guid> CreatePermissionSetAsync(TenantContext tenant, string name, string description, bool isBaseProfile, CancellationToken cancellationToken = default);
    Task AssignPermissionSetAsync(TenantContext tenant, Guid userId, Guid permissionSetId, CancellationToken cancellationToken = default);
    Task SetObjectPermissionsAsync(TenantContext tenant, Guid permissionSetId, string objectApiName, ObjectPermissions permissions, CancellationToken cancellationToken = default);
    Task SetFieldPermissionsAsync(TenantContext tenant, Guid permissionSetId, string objectApiName, string fieldApiName, FieldPermissions permissions, CancellationToken cancellationToken = default);
    Task SetSystemPermissionAsync(TenantContext tenant, Guid permissionSetId, string systemPermission, bool granted, CancellationToken cancellationToken = default);
    Task SetAppPermissionAsync(TenantContext tenant, Guid permissionSetId, Guid appId, string permissionName, bool granted, CancellationToken cancellationToken = default);
    Task SetUserRoleAsync(TenantContext tenant, Guid userId, Guid? roleId, CancellationToken cancellationToken = default);
    Task<Guid?> GetLandingAppIdAsync(TenantContext tenant, CancellationToken cancellationToken = default);
    Task SetLandingAppIdAsync(TenantContext tenant, Guid? appId, CancellationToken cancellationToken = default);
}

public sealed class PermissionService : IPermissionService
{
    public IReadOnlySet<string> KnownSystemPermissions { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "manage_users", "manage_roles", "manage_apps", "publish_apps",
        "manage_store", "manage_objects", "manage_credentials",
        "manage_company_setting",
        // Superadmin (see EffectivePermissions): "superadmin" is full
        // access inside the holder's own tenant, including any object
        // or field created later. "manage_tenants" is the platform
        // hat (tenant create/delete/list, tenant superadmin password
        // reset) and is never implied by "superadmin".
        "superadmin", "manage_tenants",
    };

    private readonly ITenantConnectionFactory connectionFactory;
    private readonly IPermissionStore store;
    private readonly IEffectivePermissionCache cache;
    private readonly IAuditLogWriter auditLog;

    public PermissionService(
        ITenantConnectionFactory connectionFactory,
        IPermissionStore store,
        IEffectivePermissionCache cache,
        IAuditLogWriter auditLog)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(auditLog);
        this.connectionFactory = connectionFactory;
        this.store = store;
        this.cache = cache;
        this.auditLog = auditLog;
    }

    public async Task<EffectivePermissions> GetEffectivePermissionsAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        // The version is read from the database on every call: it is a
        // single cheap query, and it is what makes an edit take effect
        // at once even when the cached entry is still warm.
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var version = await store.GetPermissionVersionAsync(connection, cancellationToken);

        var cached = await cache.GetAsync(tenant.TenantId, tenant.UserId, version, cancellationToken);
        if (cached is not null)
        {
            await connection.CommitAsync(cancellationToken);
            return cached;
        }

        var effective = await LoadEffectivePermissionsAsync(connection, tenant, version, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        await cache.SetAsync(effective, cancellationToken);
        return effective;
    }

    private async Task<EffectivePermissions> LoadEffectivePermissionsAsync(
        TenantConnection connection, TenantContext tenant, long version, CancellationToken cancellationToken)
    {
        var setIds = await store.GetAssignedPermissionSetIdsAsync(connection, tenant.UserId, cancellationToken);
        var objects = await store.GetObjectPermissionsAsync(connection, setIds, cancellationToken);
        var fields = await store.GetFieldPermissionsAsync(connection, setIds, cancellationToken);
        var system = await store.GetSystemPermissionsAsync(connection, setIds, cancellationToken);
        var apps = await store.GetAppPermissionsAsync(connection, setIds, cancellationToken);
        return new EffectivePermissions(tenant.TenantId, tenant.UserId, version, objects, fields, system, apps);
    }

    public async Task RequireObjectReadAsync(TenantContext tenant, string objectApiName, CancellationToken cancellationToken = default)
    {
        var effective = await GetEffectivePermissionsAsync(tenant, cancellationToken);
        if (!effective.Object(objectApiName).CanRead)
        {
            throw new PermissionDeniedException($"You do not have permission to read {objectApiName}.");
        }
    }

    public async Task RequireObjectEditAsync(TenantContext tenant, string objectApiName, CancellationToken cancellationToken = default)
    {
        var effective = await GetEffectivePermissionsAsync(tenant, cancellationToken);
        if (!effective.Object(objectApiName).CanEdit)
        {
            throw new PermissionDeniedException($"You do not have permission to edit {objectApiName}.");
        }
    }

    public async Task RequireFieldReadAsync(TenantContext tenant, string objectApiName, string fieldApiName, CancellationToken cancellationToken = default)
    {
        var effective = await GetEffectivePermissionsAsync(tenant, cancellationToken);
        if (!effective.CanReadField(objectApiName, fieldApiName))
        {
            throw new PermissionDeniedException($"You do not have permission to read {objectApiName}.{fieldApiName}.");
        }
    }

    public async Task RequireFieldEditAsync(TenantContext tenant, string objectApiName, string fieldApiName, CancellationToken cancellationToken = default)
    {
        var effective = await GetEffectivePermissionsAsync(tenant, cancellationToken);
        if (!effective.CanEditField(objectApiName, fieldApiName))
        {
            throw new PermissionDeniedException($"You do not have permission to edit {objectApiName}.{fieldApiName}.");
        }
    }

    public async Task<IReadOnlyList<string>> FilterReadableFieldsAsync(TenantContext tenant, string objectApiName, IReadOnlyList<string> fieldApiNames, CancellationToken cancellationToken = default)
    {
        var effective = await GetEffectivePermissionsAsync(tenant, cancellationToken);
        // A superadmin can read every field, including fields created
        // after the permission set was made.
        return effective.IsSuperadmin
            ? fieldApiNames.ToList()
            : fieldApiNames.Where(f => effective.CanReadField(objectApiName, f)).ToList();
    }

    public async Task<bool> HasAnyPermissionSetsAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var exists = await store.HasAnyPermissionSetsAsync(connection, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return exists;
    }

    public async Task<bool> HasAnyManageUsersHolderAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var exists = await store.HasAnyManageUsersHolderAsync(connection, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return exists;
    }

    /// <summary>
    /// True when any assigned user holds the manage_objects system
    /// permission in this tenant. This only reports whether anyone
    /// holds it; the Object Manager gate combines it with
    /// <see cref="IsTenantSuperadminAsync"/>, so while nobody holds
    /// it yet only the tenant superadmin may manage objects.
    /// </summary>
    public async Task<bool> HasAnyManageObjectsHolderAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        return await HasAnySystemPermissionHolderAsync(tenant, "manage_objects", cancellationToken);
    }

    public async Task<bool> IsTenantSuperadminAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var isSuperadmin = await store.IsTenantSuperadminAsync(connection, tenant.UserId, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return isSuperadmin;
    }

    public async Task<bool> HasAnySystemPermissionHolderAsync(TenantContext tenant, string systemPermission, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(systemPermission);
        if (!KnownSystemPermissions.Contains(systemPermission))
        {
            throw new InvalidOperationException($"Unknown system permission: {systemPermission}.");
        }
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var exists = await store.HasAnySystemPermissionHolderAsync(connection, systemPermission, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return exists;
    }

    /// <summary>True when any assigned user holds manage_company_setting in this tenant. The Company Setting gate combines it with IsTenantSuperadminAsync, so while nobody holds it yet only the tenant superadmin may edit.</summary>
    public async Task<bool> HasAnyManageCompanySettingHolderAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        return await HasAnySystemPermissionHolderAsync(tenant, "manage_company_setting", cancellationToken);
    }

    /// <summary>True when any assigned user holds manage_credentials in this tenant. The credential gates combine it with IsTenantSuperadminAsync, so while nobody holds it yet only the tenant superadmin may manage credentials.</summary>
    public async Task<bool> HasAnyManageCredentialsHolderAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        return await HasAnySystemPermissionHolderAsync(tenant, "manage_credentials", cancellationToken);
    }

    public async Task<IReadOnlyList<Role>> GetRolesAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var roles = await store.GetRolesAsync(connection, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return roles;
    }

    public async Task<Guid> CreateRoleAsync(TenantContext tenant, Guid? parentRoleId, string name, string description, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);

        if (parentRoleId.HasValue)
        {
            // The parent must exist in this tenant, and the chain from
            // it must not loop back on itself (a new role cannot be its
            // own ancestor, and the parent chain must end at a root).
            var roles = await store.GetRolesAsync(connection, cancellationToken);
            if (roles.All(r => r.Id != parentRoleId.Value))
            {
                throw new InvalidOperationException("Parent role not found in this tenant.");
            }
            WalkAncestors(roles, parentRoleId.Value);
        }

        var roleId = await store.CreateRoleAsync(connection, parentRoleId, name.Trim(), description ?? "", cancellationToken);
        await AuditAsync(connection, tenant, "role.create", "role", roleId.ToString(), new { name }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return roleId;
    }

    public async Task<IReadOnlyList<Role>> GetRoleAncestorsAsync(TenantContext tenant, Guid roleId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var roles = await store.GetRolesAsync(connection, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        var byId = roles.ToDictionary(r => r.Id);
        if (!byId.TryGetValue(roleId, out var role))
        {
            throw new InvalidOperationException("Role not found in this tenant.");
        }

        return WalkAncestors(roles, role.ParentRoleId);
    }

    /// <summary>Walks up the tree from a parent id, returning the ancestors nearest first. Throws on a cycle.</summary>
    public static IReadOnlyList<Role> WalkAncestors(IReadOnlyList<Role> roles, Guid? parentRoleId)
    {
        var byId = roles.ToDictionary(r => r.Id);
        var ancestors = new List<Role>();
        var seen = new HashSet<Guid>();
        var current = parentRoleId;
        while (current.HasValue)
        {
            if (!seen.Add(current.Value))
            {
                throw new InvalidOperationException("Role tree has a cycle.");
            }
            if (!byId.TryGetValue(current.Value, out var role))
            {
                throw new InvalidOperationException("Role tree is broken: a parent role is missing.");
            }
            ancestors.Add(role);
            current = role.ParentRoleId;
        }
        return ancestors;
    }

    public async Task<Guid> CreatePermissionSetAsync(TenantContext tenant, string name, string description, bool isBaseProfile, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var setId = Guid.Empty;
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        setId = await store.CreatePermissionSetAsync(connection, name.Trim(), description ?? "", isBaseProfile, cancellationToken);
        await AuditAsync(connection, tenant, "permission_set.create", "permission_set", setId.ToString(), new { name, isBaseProfile }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return setId;
    }

    public async Task AssignPermissionSetAsync(TenantContext tenant, Guid userId, Guid permissionSetId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);

        // One base profile per user: assigning a second base profile is
        // refused, so the "profile" of a user is never ambiguous.
        var sets = await store.GetPermissionSetsAsync(connection, [permissionSetId], cancellationToken);
        var set = sets.FirstOrDefault() ?? throw new InvalidOperationException("Permission set not found in this tenant.");
        if (set.IsBaseProfile)
        {
            var assignedIds = await store.GetAssignedPermissionSetIdsAsync(connection, userId, cancellationToken);
            var assigned = await store.GetPermissionSetsAsync(connection, assignedIds, cancellationToken);
            if (assigned.Any(s => s.IsBaseProfile && s.Id != permissionSetId))
            {
                throw new InvalidOperationException("This user already has a base profile. Remove it before assigning another.");
            }
        }

        await store.AssignPermissionSetAsync(connection, userId, permissionSetId, cancellationToken);
        await BumpVersionAsync(connection, tenant, userId, cancellationToken);
        await AuditAsync(connection, tenant, "permission_set.assign", "user", userId.ToString(), new { permissionSetId }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    public async Task SetObjectPermissionsAsync(TenantContext tenant, Guid permissionSetId, string objectApiName, ObjectPermissions permissions, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectApiName);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        await store.SetObjectPermissionsAsync(connection, permissionSetId, objectApiName.Trim(), permissions, cancellationToken);
        await BumpAllVersionsAsync(connection, tenant, cancellationToken);
        await AuditAsync(connection, tenant, "object_permission.set", "permission_set", permissionSetId.ToString(), new { objectApiName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    public async Task SetFieldPermissionsAsync(TenantContext tenant, Guid permissionSetId, string objectApiName, string fieldApiName, FieldPermissions permissions, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectApiName);
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldApiName);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        await store.SetFieldPermissionsAsync(connection, permissionSetId, objectApiName.Trim(), fieldApiName.Trim(), permissions, cancellationToken);
        await BumpAllVersionsAsync(connection, tenant, cancellationToken);
        await AuditAsync(connection, tenant, "field_permission.set", "permission_set", permissionSetId.ToString(), new { objectApiName, fieldApiName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    public async Task SetSystemPermissionAsync(TenantContext tenant, Guid permissionSetId, string systemPermission, bool granted, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(systemPermission);
        if (!KnownSystemPermissions.Contains(systemPermission))
        {
            throw new InvalidOperationException($"Unknown system permission: {systemPermission}.");
        }
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        await store.SetSystemPermissionAsync(connection, permissionSetId, systemPermission, granted, cancellationToken);
        await BumpAllVersionsAsync(connection, tenant, cancellationToken);
        await AuditAsync(connection, tenant, "system_permission.set", "permission_set", permissionSetId.ToString(), new { systemPermission, granted }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    public async Task SetAppPermissionAsync(TenantContext tenant, Guid permissionSetId, Guid appId, string permissionName, bool granted, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(permissionName);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        await store.SetAppPermissionAsync(connection, permissionSetId, appId, permissionName.Trim(), granted, cancellationToken);
        await BumpAllVersionsAsync(connection, tenant, cancellationToken);
        await AuditAsync(connection, tenant, "app_permission.set", "permission_set", permissionSetId.ToString(), new { appId, permissionName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    public async Task SetUserRoleAsync(TenantContext tenant, Guid userId, Guid? roleId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        if (roleId.HasValue)
        {
            var roles = await store.GetRolesAsync(connection, cancellationToken);
            if (roles.All(r => r.Id != roleId.Value))
            {
                throw new InvalidOperationException("Role not found in this tenant.");
            }
        }
        await store.SetUserRoleAsync(connection, userId, roleId, cancellationToken);
        await AuditAsync(connection, tenant, "user.role.set", "user", userId.ToString(), new { roleId }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    public async Task<Guid?> GetLandingAppIdAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var appId = await store.GetLandingAppIdAsync(connection, tenant.UserId, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return appId;
    }

    public async Task SetLandingAppIdAsync(TenantContext tenant, Guid? appId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        await store.SetLandingAppIdAsync(connection, tenant.UserId, appId, cancellationToken);
        await AuditAsync(connection, tenant, "user.landing_app.set", "user", tenant.UserId.ToString(), new { appId }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    private async Task BumpVersionAsync(TenantConnection connection, TenantContext tenant, Guid userId, CancellationToken cancellationToken)
    {
        await store.BumpPermissionVersionAsync(connection, cancellationToken);
        await cache.InvalidateAsync(tenant.TenantId, userId, cancellationToken);
    }

    private async Task BumpAllVersionsAsync(TenantConnection connection, TenantContext tenant, CancellationToken cancellationToken)
    {
        // A permission-set change can affect every user who has that
        // set. The version bump makes every cached entry stale at
        // once, because the cache key includes the version.
        await store.BumpPermissionVersionAsync(connection, cancellationToken);
    }

    private async Task AuditAsync(TenantConnection connection, TenantContext tenant, string action, string entityType, string entityId, object details, CancellationToken cancellationToken)
    {
        await auditLog.WriteAsync(connection, tenant.UserId, action, entityType, entityId, details, cancellationToken);
    }
}
