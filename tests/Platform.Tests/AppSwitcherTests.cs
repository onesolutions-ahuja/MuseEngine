using Platform.Modules.AppSwitcher;
using Platform.Modules.Security;

namespace Platform.Tests;

/// <summary>
/// Module 7 "may open" rule and slug/URL rules, with no database:
/// manage_apps always opens, an app with no permission rows at all
/// is open to everyone in the tenant, and once any permission set
/// says anything about the app, only "open" gets in.
/// </summary>
public sealed class AppSwitcherTests
{
    private static EffectivePermissions Effective(
        IReadOnlySet<string> system,
        IReadOnlyDictionary<Guid, IReadOnlySet<string>> apps)
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        return new EffectivePermissions(
            tenantId,
            userId,
            1,
            new Dictionary<string, ObjectPermissions>(),
            new Dictionary<(string, string), FieldPermissions>(),
            system,
            apps);
    }

    [Fact]
    public void ManageApps_OpensRestrictedApp()
    {
        var appId = Guid.NewGuid();
        var effective = Effective(
            new HashSet<string> { "manage_apps" },
            new Dictionary<Guid, IReadOnlySet<string>>());
        Assert.True(AppVisibility.CanOpen(appId, effective, hasAnyPermissionRows: true));
    }

    [Fact]
    public void NoPermissionRows_AppIsOpenToEveryone()
    {
        var appId = Guid.NewGuid();
        var effective = Effective(
            new HashSet<string>(),
            new Dictionary<Guid, IReadOnlySet<string>>());
        Assert.True(AppVisibility.CanOpen(appId, effective, hasAnyPermissionRows: false));
    }

    [Fact]
    public void RestrictedApp_OpensOnlyWithOpenPermission()
    {
        var appId = Guid.NewGuid();
        var withOpen = Effective(
            new HashSet<string>(),
            new Dictionary<Guid, IReadOnlySet<string>>
            {
                [appId] = new HashSet<string> { "open" },
            });
        Assert.True(AppVisibility.CanOpen(appId, withOpen, hasAnyPermissionRows: true));

        var withOtherPermission = Effective(
            new HashSet<string>(),
            new Dictionary<Guid, IReadOnlySet<string>>
            {
                [appId] = new HashSet<string> { "approve_refund" },
            });
        Assert.False(AppVisibility.CanOpen(appId, withOtherPermission, hasAnyPermissionRows: true));

        var withNoPermissionForThisApp = Effective(
            new HashSet<string>(),
            new Dictionary<Guid, IReadOnlySet<string>>());
        Assert.False(AppVisibility.CanOpen(appId, withNoPermissionForThisApp, hasAnyPermissionRows: true));
    }

    [Fact]
    public void BuildUrl_UsesSlugUnderApps()
    {
        Assert.Equal("/apps/orders", AppVisibility.BuildUrl("orders"));
    }

    [Theory]
    [InlineData("orders", true)]
    [InlineData("my-app-2", true)]
    [InlineData("a", true)]
    [InlineData("Orders", false)]
    [InlineData("my app", false)]
    [InlineData("my_app", false)]
    [InlineData("-orders", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SlugRules_AreEnforced(string? slug, bool valid)
    {
        Assert.Equal(valid, AppVisibility.IsValidSlug(slug));
    }
}
