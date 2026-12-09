namespace Platform.Infrastructure;

/// <summary>
/// Who is making the current request, and in which tenant.
/// Every request carries a token with these three values (see the plan,
/// "Security rules that apply everywhere"). The data layer trusts the
/// token only after the API has checked it; it never trusts a value
/// sent by the browser.
/// </summary>
public sealed record TenantContext(
    Guid TenantId,
    Guid UserId,
    string Audience)
{
    /// <summary>The platform itself (setup, Studio, App Store).</summary>
    public const string PlatformAudience = "platform";

    /// <summary>True when this request is for one published app.</summary>
    public bool IsAppRequest => Audience != PlatformAudience;
}
