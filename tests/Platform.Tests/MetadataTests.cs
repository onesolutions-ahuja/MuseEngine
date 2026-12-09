using Platform.Modules.Metadata;

namespace Platform.Tests;

/// <summary>Module 2 rules that need no database: API names from labels, reserved names, field types.</summary>
public sealed class MetadataTests
{
    [Theory]
    [InlineData("Sale Item", "sale_item")]
    [InlineData("Category Name", "category_name")]
    [InlineData("Price", "price")]
    [InlineData("Email Address", "email_address")]
    [InlineData("  Total Amount!! ", "total_amount")]
    [InlineData("Item  2", "item_2")]
    public void ApiName_FromLabel(string label, string expected)
    {
        Assert.Equal(expected, ApiNames.FromLabel(label));
    }

    [Fact]
    public void ApiName_LabelWithOnlyPunctuation_IsRefused()
    {
        Assert.Throws<InvalidOperationException>(() => ApiNames.FromLabel("!!!"));
    }

    [Fact]
    public void ApiName_ReservedRoots_CannotBeObjectNames()
    {
        Assert.True(ApiNames.IsReserved("tenant"));
        Assert.True(ApiNames.IsReserved("credential"));
        Assert.False(ApiNames.IsReserved("sale"));
        Assert.Throws<InvalidOperationException>(() => ApiNames.ValidateObjectApiName("tenant"));
        Assert.Throws<InvalidOperationException>(() => ApiNames.ValidateObjectApiName("credential"));
        ApiNames.ValidateObjectApiName("sale_item");
    }

    [Fact]
    public void ApiName_InvalidNames_AreRefused()
    {
        Assert.False(ApiNames.IsValid("1sale"));
        Assert.False(ApiNames.IsValid("sale item"));
        Assert.False(ApiNames.IsValid("sale-item"));
        Assert.True(ApiNames.IsValid("sale_item"));
        Assert.True(ApiNames.IsValid("_sale"));
    }

    [Fact]
    public void FieldTypes_KnownTypes_AreListed()
    {
        foreach (var type in new[] { "text", "textarea", "email", "phone", "url", "number", "currency", "percent", "date", "datetime", "boolean", "picklist", "lookup", "secret" })
        {
            Assert.Contains(type, ApiNames.KnownFieldTypes);
        }
        Assert.DoesNotContain("file", ApiNames.KnownFieldTypes);
    }
}
