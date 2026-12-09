using Platform.Modules.Security;
using Platform.Modules.Superadmin;

namespace Platform.Tests;

/// <summary>
/// Superadmin rules that need no database: the tenant short name,
/// and the "superadmin" system permission (full access inside the
/// holder's own tenant, including objects and fields created later,
/// but never the platform hat "manage_tenants").
/// </summary>
public sealed class SuperadminTests
{
    [Theory]
    [InlineData("Meta Technologies", "meta")]
    [InlineData("Meta Private Limited", "meta")]
    [InlineData("  Acme Ltd ", "acme")]
    [InlineData("123 Corp", "123")]
    [InlineData("Meta!", "meta")]
    [InlineData("!!!", "tenant")]
    [InlineData("Méta Café", "mta")]
    public void Slug_IsFirstWord_LowerCaseLettersAndDigits(string name, string expected)
    {
        Assert.Equal(expected, TenantSlug.FromFirstWord(name));
    }

    [Fact]
    public void Slug_Unique_AddsNumber_WhenTaken()
    {
        var existing = new HashSet<string>(StringComparer.Ordinal) { "meta" };
        Assert.Equal("meta2", TenantSlug.Unique("meta", existing));
        Assert.Equal("acme", TenantSlug.Unique("acme", existing));
        existing.Add("meta2");
        Assert.Equal("meta3", TenantSlug.Unique("meta", existing));
    }

    private static EffectivePermissions EffectiveWith(params string[] systemPermissions) => new(
        Guid.NewGuid(), Guid.NewGuid(), 1,
        new Dictionary<string, ObjectPermissions>(),
        new Dictionary<(string, string), FieldPermissions>(),
        new HashSet<string>(systemPermissions, StringComparer.Ordinal),
        new Dictionary<Guid, IReadOnlySet<string>>());

    [Fact]
    public void Superadmin_HasEveryObjectAndFieldPermission_IncludingNewOnes()
    {
        var effective = EffectiveWith("superadmin");
        Assert.True(effective.IsSuperadmin);
        Assert.True(effective.Object("brand_new_object").CanRead);
        Assert.True(effective.Object("brand_new_object").CanDelete);
        Assert.True(effective.CanReadField("brand_new_object", "brand_new_field"));
        Assert.True(effective.CanEditField("brand_new_object", "brand_new_field"));
    }

    [Fact]
    public void Superadmin_ImpliesTenantSystemPermissions_ButNotManageTenants()
    {
        var effective = EffectiveWith("superadmin");
        Assert.True(effective.HasSystemPermission("manage_users"));
        Assert.True(effective.HasSystemPermission("manage_objects"));
        Assert.True(effective.HasSystemPermission("manage_company_setting"));
        Assert.False(effective.HasSystemPermission("manage_tenants"));
    }

    [Fact]
    public void ManageTenants_Explicit_Only()
    {
        var effective = EffectiveWith("manage_tenants");
        Assert.True(effective.HasSystemPermission("manage_tenants"));
        Assert.False(effective.HasSystemPermission("manage_users"));
        Assert.False(effective.IsSuperadmin);
    }

    [Fact]
    public void NoSuperadmin_NoAccessToUnknownObjects()
    {
        var effective = EffectiveWith("manage_users");
        Assert.False(effective.Object("sale").CanRead);
        Assert.False(effective.CanReadField("sale", "total"));
        Assert.True(effective.HasSystemPermission("manage_users"));
    }
}
