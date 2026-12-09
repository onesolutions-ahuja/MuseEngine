namespace Platform.Modules.Security;

/// <summary>
/// What one permission set allows on one object.
/// <see cref="ObjectPermissions.Empty"/> means "no access at all".
/// </summary>
public sealed record ObjectPermissions(
    bool CanRead,
    bool CanCreate,
    bool CanEdit,
    bool CanDelete,
    bool ViewAll,
    bool ModifyAll)
{
    public static ObjectPermissions Empty { get; } = new(false, false, false, false, false, false);

    /// <summary>view_all implies read; modify_all implies edit and delete.</summary>
    public ObjectPermissions WithImplied()
    {
        var read = CanRead || ViewAll;
        var edit = CanEdit || ModifyAll;
        var delete = CanDelete || ModifyAll;
        return new ObjectPermissions(read, CanCreate, edit, delete, ViewAll, ModifyAll);
    }

    /// <summary>Union of two sets: the most permissive value wins, as in Salesforce.</summary>
    public ObjectPermissions Union(ObjectPermissions other) => new ObjectPermissions(
        CanRead || other.CanRead,
        CanCreate || other.CanCreate,
        CanEdit || other.CanEdit,
        CanDelete || other.CanDelete,
        ViewAll || other.ViewAll,
        ModifyAll || other.ModifyAll).WithImplied();
}

/// <summary>What one permission set allows on one field.</summary>
public sealed record FieldPermissions(bool CanRead, bool CanEdit)
{
    public static FieldPermissions Empty { get; } = new(false, false);

    public FieldPermissions Union(FieldPermissions other) =>
        new(CanRead || other.CanRead, CanEdit || other.CanEdit);
}

/// <summary>
/// A user's effective permissions: the union of their base profile and
/// every extra permission set assigned to them. Object and field
/// permissions are keyed by API name. All records are visible for now
/// (no sharing rules); a field is usable only when the object AND the
/// field both allow it — see <see cref="PermissionService"/>.
/// </summary>
public sealed record EffectivePermissions(
    Guid TenantId,
    Guid UserId,
    long Version,
    IReadOnlyDictionary<string, ObjectPermissions> Objects,
    IReadOnlyDictionary<(string ObjectApiName, string FieldApiName), FieldPermissions> Fields,
    IReadOnlySet<string> SystemPermissions,
    IReadOnlyDictionary<Guid, IReadOnlySet<string>> AppPermissions)
{
    public ObjectPermissions Object(string objectApiName) =>
        IsSuperadmin
            ? new ObjectPermissions(CanRead: true, CanCreate: true, CanEdit: true, CanDelete: true, ViewAll: true, ModifyAll: true)
            : Objects.TryGetValue(objectApiName, out var permissions)
                ? permissions
                : ObjectPermissions.Empty;

    public FieldPermissions Field(string objectApiName, string fieldApiName) =>
        IsSuperadmin
            ? new FieldPermissions(CanRead: true, CanEdit: true)
            : Fields.TryGetValue((objectApiName, fieldApiName), out var permissions)
                ? permissions
                : FieldPermissions.Empty;

    /// <summary>
    /// True when the user holds the "superadmin" system permission:
    /// full access to every object and field, including any created
    /// later — but only inside this tenant. Row-level security still
    /// confines every query to the holder's own tenant.
    /// </summary>
    public bool IsSuperadmin => SystemPermissions.Contains("superadmin");

    /// <summary>Field read needs object read AND field read (a superadmin has both).</summary>
    public bool CanReadField(string objectApiName, string fieldApiName) =>
        IsSuperadmin || (Object(objectApiName).CanRead && Field(objectApiName, fieldApiName).CanRead);

    /// <summary>Field edit needs object edit AND field edit (a superadmin has both).</summary>
    public bool CanEditField(string objectApiName, string fieldApiName) =>
        IsSuperadmin || (Object(objectApiName).CanEdit && Field(objectApiName, fieldApiName).CanEdit);

    /// <summary>
    /// A superadmin holds every tenant-scoped system permission
    /// (manage_users, manage_objects, manage_apps, and so on), so a
    /// new permission added later is covered too. The one exception
    /// is "manage_tenants": that is the platform hat, and it must be
    /// granted explicitly — a tenant superadmin never holds it.
    /// </summary>
    public bool HasSystemPermission(string systemPermission) =>
        systemPermission == "manage_tenants"
            ? SystemPermissions.Contains(systemPermission)
            : SystemPermissions.Contains(systemPermission) || IsSuperadmin;

    public bool HasAppPermission(Guid appId, string permissionName) =>
        AppPermissions.TryGetValue(appId, out var names) && names.Contains(permissionName);
}

/// <summary>A role in the role tree. Roles grant no permission by themselves.</summary>
public sealed record Role(Guid Id, Guid? ParentRoleId, string Name, string Description);

/// <summary>
/// A permission set. <see cref="IsBaseProfile"/> marks the one
/// profile-like base set per user; the rest are extra sets.
/// </summary>
public sealed record PermissionSet(Guid Id, string Name, string Description, bool IsBaseProfile);
