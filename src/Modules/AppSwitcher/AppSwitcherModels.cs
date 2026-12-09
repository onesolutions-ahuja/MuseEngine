using System.Text.RegularExpressions;
using Platform.Modules.Security;

namespace Platform.Modules.AppSwitcher;

/// <summary>
/// One published app as the switcher shows it. <see cref="Url"/> is
/// the address the browser opens: /apps/&lt;slug&gt;, served by the App
/// Runner (later phase). <see cref="IsLandingApp"/> marks the app
/// this user lands on after login. Name, PublisherTenantId,
/// SourcePackageId, SourcePackageVersion and IsLive are the Module 5
/// Store columns carried in the unified registry.
/// </summary>
public sealed record PublishedApp(
    Guid Id,
    string Slug,
    string Name,
    string Label,
    string Description,
    string Source,
    Guid? PublisherTenantId,
    Guid? SourcePackageId,
    int? SourcePackageVersion,
    bool IsLive,
    string LandingPage,
    int TokenLifetimeSeconds,
    string Url,
    bool IsLandingApp);

/// <summary>The app a launch resolves to: its address and first page.</summary>
public sealed record LaunchTarget(
    Guid AppId,
    string Slug,
    string Label,
    string Url,
    string LandingPage);

/// <summary>
/// The "may open" rule for a published app, kept pure so the tests
/// can check it with no database.
///
/// An app is openable when any of these is true:
/// - the user holds the <c>manage_apps</c> system permission
///   (an admin can always open an app in their tenant), or
/// - no permission set grants or denies anything for this app at
///   all — the app has no app-permission rows, so nothing restricts
///   it and it is open to everyone in the tenant (default-open), or
/// - the user's effective app permissions for this app contain
///   <c>"open"</c> (the permission name App Studio and the
///   converter use for "may open this app").
///
/// The default-open case is deliberate: an app a tenant made for
/// themselves has no restrictions until User Management adds one.
/// As soon as any permission set says anything about the app, the
/// app is restricted and only users with "open" get in.
/// </summary>
public static class AppVisibility
{
    /// <summary>The app-permission name that means "may open this app".</summary>
    public const string OpenPermission = "open";

    public static bool CanOpen(
        Guid appId,
        EffectivePermissions effective,
        bool hasAnyPermissionRows)
    {
        if (effective.HasSystemPermission("manage_apps"))
        {
            return true;
        }

        if (!hasAnyPermissionRows)
        {
            return true;
        }

        return effective.HasAppPermission(appId, OpenPermission);
    }

    /// <summary>The browser address of an app: /apps/&lt;slug&gt;.</summary>
    public static string BuildUrl(string slug) => "/apps/" + slug;

    /// <summary>
    /// Slugs are the app's address, so they are lowercase letters,
    /// digits and hyphens only, starting with a letter or digit,
    /// at most 64 characters.
    /// </summary>
    public static bool IsValidSlug(string? slug) =>
        !string.IsNullOrWhiteSpace(slug)
        && slug.Length <= 64
        && Regex.IsMatch(slug, "^[a-z0-9][a-z0-9-]*$");
}
