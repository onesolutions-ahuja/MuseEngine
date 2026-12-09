using Platform.Modules.Studio.Converter.Css;

namespace Platform.Tests;

/// <summary>
/// Module 3 CSS converter: the design-to-CSS output must look like a
/// developer wrote it by hand — every property written out in full,
/// human defaults for anything not set, one file per page, descendant
/// selectors for nested components, and the canvas size of each of the
/// four layouts (or fit-to-screen when no layout was designed).
///
/// NOTE: this file needs one merge step before it compiles: add
///   &lt;ProjectReference Include="..\..\src\Modules\Studio\Platform.Modules.Studio.csproj" /&gt;
/// to tests/Platform.Tests/Platform.Tests.csproj (see MERGE-NOTES.md
/// in the css agent copy). Pure converter tests: no database, no HTTP.
/// </summary>
public sealed class CssConverterTests
{
    private static StudioStyle FullStyle => new(
        BackgroundColor: "#2563eb",
        BorderColor: "#1e40af",
        BorderWidth: 1,
        BorderRadius: 6,
        Shadow: "0 2px 4px rgba(0, 0, 0, 0.2)",
        Color: "#ffffff",
        FontSize: 16,
        FontWeight: "600",
        Padding: 12,
        TextAlign: "center");

    private static StudioComponent Button(string id, string name, StudioStyle? style = null, string? parentId = null) =>
        new(
            Id: id,
            Type: "button",
            ParentId: parentId,
            Name: name,
            X: 120,
            Y: 40,
            Width: 120,
            Height: 40,
            Style: style ?? FullStyle);

    private static StudioPage Page(
        string name,
        StudioLayout? layout,
        bool isLandingPage = false,
        params StudioComponent[] components) =>
        new(
            Id: Guid.NewGuid().ToString(),
            Name: name,
            IsLandingPage: isLandingPage,
            Layout: layout,
            Width: 1024,
            Height: 768,
            Components: components);

    private static StudioApp App(params StudioPage[] pages) =>
        new(
            Id: Guid.NewGuid().ToString(),
            Name: "Till App",
            Slug: "till-app",
            LandingPageId: null,
            TokenLifetimeHours: null,
            Pages: pages);

    [Fact]
    public void Every_Property_Is_Written_Out_In_Full()
    {
        var css = new CssConverter()
            .ConvertPage(Page("Home", StudioLayout.Desktop, components: Button("b1", "Pay")), "Till App")
            .Contents;

        Assert.Contains(".cmp-pay {", css);
        Assert.Contains("position: absolute;", css);
        Assert.Contains("left: 120px;", css);
        Assert.Contains("top: 40px;", css);
        Assert.Contains("width: 120px;", css);
        Assert.Contains("height: 40px;", css);
        Assert.Contains("background-color: #2563eb;", css);
        Assert.Contains("border-width: 1px;", css);
        Assert.Contains("border-color: #1e40af;", css);
        Assert.Contains("border-radius: 6px;", css);
        Assert.Contains("box-shadow: 0 2px 4px rgba(0, 0, 0, 0.2);", css);
        Assert.Contains("color: #ffffff;", css);
        Assert.Contains("font-size: 16px;", css);
        Assert.Contains("font-weight: 600;", css);
        Assert.Contains("padding: 12px;", css);
        Assert.Contains("text-align: center;", css);
        // No shorthand that hides a value.
        Assert.DoesNotContain("border: ", css);
    }

    [Fact]
    public void Unset_Properties_Use_Human_Defaults()
    {
        var css = new CssConverter()
            .ConvertPage(Page("Home", StudioLayout.Desktop, components: Button("b1", "Pay", new StudioStyle())), "Till App")
            .Contents;

        Assert.Contains("background-color: transparent;", css);
        Assert.Contains("border-width: 0px;", css);
        Assert.Contains("border-color: transparent;", css);
        Assert.Contains("border-radius: 0px;", css);
        Assert.Contains("box-shadow: none;", css);
        Assert.Contains("color: #111111;", css);
        Assert.Contains("font-size: 14px;", css);
        Assert.Contains("font-weight: 400;", css);
        Assert.Contains("padding: 8px;", css);
        Assert.Contains("text-align: left;", css);
    }

    [Fact]
    public void Partly_Set_Style_Keeps_Set_Values_And_Defaults_The_Rest()
    {
        var css = new CssConverter()
            .ConvertPage(
                Page("Home", StudioLayout.Desktop, components: Button("b1", "Pay", new StudioStyle(BackgroundColor: "#ff0000", FontSize: 20))),
                "Till App")
            .Contents;

        Assert.Contains("background-color: #ff0000;", css);
        Assert.Contains("font-size: 20px;", css);
        Assert.Contains("border-color: transparent;", css);
        Assert.Contains("box-shadow: none;", css);
    }

    [Fact]
    public void One_File_Per_Page_Named_After_The_Page()
    {
        var files = new CssConverter().Convert(App(
            Page("Home", StudioLayout.Desktop, isLandingPage: true),
            Page("Checkout", StudioLayout.Mobile)));

        Assert.Equal(2, files.Count);
        Assert.Equal("Home.css", files[0].FileName);
        Assert.Equal("Checkout.css", files[1].FileName);
        Assert.Contains(".page-home {", files[0].Contents);
        Assert.Contains(".page-checkout {", files[1].Contents);
        Assert.Contains("/* Landing page */", files[0].Contents);
        Assert.DoesNotContain("/* Landing page */", files[1].Contents);
    }

    [Fact]
    public void Nested_Components_Emit_Descendant_Selectors()
    {
        var container = new StudioComponent(
            Id: "c1", Type: "container", ParentId: null, Name: "Panel",
            X: 0, Y: 0, Width: 400, Height: 300, Style: new StudioStyle());
        var pay = Button("b1", "Pay", parentId: "c1");
        var label = new StudioComponent(
            Id: "t1", Type: "text", ParentId: "b1", Name: "Pay label",
            X: 4, Y: 4, Width: 100, Height: 20, Style: new StudioStyle());

        var css = new CssConverter()
            .ConvertPage(Page("Home", StudioLayout.Desktop, components: new[] { container, pay, label }), "Till App")
            .Contents;

        Assert.Contains(".cmp-panel {", css);
        Assert.Contains(".cmp-panel .cmp-pay {", css);
        Assert.Contains(".cmp-panel .cmp-pay .cmp-pay-label {", css);
    }

    [Theory]
    [InlineData(StudioLayout.Mobile, 390, 844)]
    [InlineData(StudioLayout.Desktop, 1280, 800)]
    [InlineData(StudioLayout.Tablet, 820, 1180)]
    public void Designed_Layout_Emits_Its_Canvas_Size(StudioLayout layout, int width, int height)
    {
        var css = new CssConverter()
            .ConvertPage(Page("Home", layout), "Till App")
            .Contents;

        Assert.Contains($"width: {width}px;", css);
        Assert.Contains($"height: {height}px;", css);
    }

    [Fact]
    public void Custom_Layout_Uses_The_Pages_Own_Size()
    {
        var css = new CssConverter()
            .ConvertPage(Page("Home", StudioLayout.Custom), "Till App")
            .Contents;

        Assert.Contains("width: 1024px;", css);
        Assert.Contains("height: 768px;", css);
    }

    [Fact]
    public void No_Designed_Layout_Falls_Back_To_Fit_To_Screen()
    {
        var css = new CssConverter()
            .ConvertPage(Page("Home", null), "Till App")
            .Contents;

        Assert.Contains("width: 100%;", css);
        Assert.Contains("height: auto;", css);
    }

    [Fact]
    public void Duplicate_Component_Names_Get_Numbered_Classes()
    {
        var css = new CssConverter()
            .ConvertPage(
                Page("Home", StudioLayout.Desktop, components: new[] { Button("b1", "Pay"), Button("b2", "Pay") }),
                "Till App")
            .Contents;

        Assert.Contains(".cmp-pay {", css);
        Assert.Contains(".cmp-pay-2 {", css);
    }

    [Fact]
    public void Convert_Null_App_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new CssConverter().Convert(null!));
    }
}
