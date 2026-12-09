namespace Platform.Modules.Superadmin;

/// <summary>
/// Superadmin constants (discussed 2026-12-09).
///
/// Superadmin is a permission set, NOT a separate login type. The
/// platform superadmin is the first user, support@unesolutions.co.uk,
/// in the platform tenant. A tenant superadmin is auto-created for
/// every new tenant. Both start on the temporary password temp1234
/// and must change it on first login (see LoginService).
/// </summary>
public static class SuperadminConstants
{
    /// <summary>The platform's own tenant (its name and its short name).</summary>
    public const string PlatformTenantName = "UNESolutions";
    public const string PlatformTenantSlug = "unesolutions";

    /// <summary>The platform's email domain. Tenant emails come from it.</summary>
    public const string PlatformDomain = "unesolutions.co.uk";

    /// <summary>The first platform superadmin user, in the platform tenant.</summary>
    public const string SupportEmail = "support@unesolutions.co.uk";

    /// <summary>
    /// The temporary password every superadmin starts on. It must be
    /// changed on first login, and the platform superadmin can reset
    /// a tenant superadmin back to it. It is a documented default,
    /// never a real password: change it at once.
    /// </summary>
    public const string DefaultTemporaryPassword = "temp1234";

    /// <summary>The platform superadmin's permission set (base profile).</summary>
    public const string PlatformSuperadminSetName = "Platform Superadmin";

    /// <summary>The tenant superadmin's permission set (base profile).</summary>
    public const string TenantSuperadminSetName = "Tenant Superadmin";

    /// <summary>
    /// The "superadmin" system permission: full access to every object
    /// and field, including any created later, inside the holder's own
    /// tenant only. It implies every tenant-scoped system permission
    /// except "manage_tenants" (see EffectivePermissions).
    /// </summary>
    public const string SuperadminPermission = "superadmin";

    /// <summary>
    /// The platform hat: list, create and delete tenants, and reset a
    /// tenant superadmin's password. Never implied by "superadmin".
    /// </summary>
    public const string ManageTenantsPermission = "manage_tenants";

    /// <summary>System permissions on the tenant superadmin's set (no manage_tenants).</summary>
    public static readonly IReadOnlyList<string> TenantSuperadminPermissions =
    [
        SuperadminPermission,
        "manage_users", "manage_objects", "manage_apps", "publish_apps",
        "manage_store", "manage_credentials", "manage_company_setting",
    ];

    /// <summary>System permissions on the platform superadmin's set.</summary>
    public static readonly IReadOnlyList<string> PlatformSuperadminPermissions =
    [
        .. TenantSuperadminPermissions,
        ManageTenantsPermission,
    ];
}

/// <summary>
/// The tenant short name: the first word of the tenant name,
/// lower-cased, letters and digits only. "Meta Technologies" becomes
/// "meta". Short on purpose — the full name is too long to type.
/// A name with no letters or digits in its first word becomes
/// "tenant". The service adds a number when the short name is taken
/// ("meta2" for a second tenant starting with Meta).
/// </summary>
public static class TenantSlug
{
    public static string FromFirstWord(string tenantName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantName);
        var firstWord = tenantName.Trim().Split(
            [' ', '\t', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var slug = new string(firstWord
            .ToLowerInvariant()
            .Where(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
            .ToArray());
        return slug.Length == 0 ? "tenant" : slug;
    }

    /// <summary>Returns a short name no existing tenant uses, adding 2, 3, ... when needed.</summary>
    public static string Unique(string baseSlug, IReadOnlySet<string> existingSlugs)
    {
        if (!existingSlugs.Contains(baseSlug))
        {
            return baseSlug;
        }

        for (var number = 2; ; number++)
        {
            var candidate = baseSlug + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!existingSlugs.Contains(candidate))
            {
                return candidate;
            }
        }
    }
}
