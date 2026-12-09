namespace Platform.Modules.Superadmin;

/// <summary>One tenant, as the platform superadmin sees it.</summary>
public sealed record TenantInfo(
    Guid Id,
    string Name,
    string? Slug,
    string? PlatformEmail,
    string Status,
    string Plan,
    bool IsPlatform,
    DateTimeOffset CreatedAt);

/// <summary>One tenant with its superadmin's login email.</summary>
public sealed record TenantDetail(
    Guid Id,
    string Name,
    string? Slug,
    string? PlatformEmail,
    string Status,
    string Plan,
    bool IsPlatform,
    DateTimeOffset CreatedAt,
    string? SuperadminEmail);

/// <summary>What tenant creation returns: the tenant, its platform email, and its auto-created superadmin.</summary>
public sealed record CreatedTenant(
    Guid Id,
    string Name,
    string Slug,
    string PlatformEmail,
    string Status,
    string SuperadminEmail,
    string TemporaryPassword,
    bool MustChangePassword);

/// <summary>What the one-time platform bootstrap returns.</summary>
public sealed record BootstrapResult(
    Guid TenantId,
    Guid UserId,
    string Email,
    string TemporaryPassword,
    bool MustChangePassword);

/// <summary>What a tenant superadmin password reset returns. The temporary password is only included when a fresh one was generated (no new password was supplied).</summary>
public sealed record PasswordResetResult(
    string Email,
    string? TemporaryPassword,
    bool MustChangePassword);
