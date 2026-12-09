using Platform.DataResolver;

namespace Platform.Tests;

public sealed class AtPathParserTests
{
    [Fact]
    public void Parses_A_Related_Field_Path()
    {
        var path = AtPathParser.Parse("@sale.item.categoryname");

        Assert.Equal("sale", path.Root);
        Assert.Equal(["item", "categoryname"], path.Hops);
        Assert.Equal(["sale", "item", "categoryname"], path.Segments);
        Assert.False(path.IsReservedRoot);
    }

    [Fact]
    public void Parses_A_Whole_Object_Path()
    {
        var path = AtPathParser.Parse("@sale.item");

        Assert.Equal("sale", path.Root);
        Assert.Equal(["item"], path.Hops);
    }

    [Fact]
    public void Reserved_Roots_Are_Tenant_And_Credential()
    {
        Assert.True(AtPathParser.Parse("@tenant.logo").IsReservedRoot);
        Assert.True(AtPathParser.Parse("@tenant.name").IsReservedRoot);
        Assert.True(AtPathParser.Parse("@credential.uber").IsReservedRoot);
        Assert.False(AtPathParser.Parse("@sale.item").IsReservedRoot);
    }

    [Theory]
    [InlineData("")]
    [InlineData("sale.item")]
    [InlineData("@")]
    [InlineData("@sale.")]
    [InlineData("@sale..item")]
    [InlineData("@sale.1item")]
    public void Rejects_Bad_Paths(string badPath)
    {
        Assert.Throws<AtPathException>(() => AtPathParser.Parse(badPath));
    }
}
