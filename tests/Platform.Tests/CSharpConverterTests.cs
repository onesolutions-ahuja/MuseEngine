using Platform.Modules.Studio.Converter.CSharp;

namespace Platform.Tests;

/// <summary>
/// The C# converter: one file per page, one file per component, style
/// written out in full, landing page and token lifetime in the app config.
/// </summary>
public sealed class CSharpConverterTests
{
    private static readonly CSharpConverter.TranslateEventCode FakeTranslate =
        (vbCode, methodName) => ($"public void {methodName}()\n{{\n    // {vbCode}\n}}", (string?)null);

    private static StudioAppDesign SampleApp(
        string? brokenTarget = null,
        string? binding = "@sale.total",
        bool landingPage = true,
        int? tokenLifetimeHours = 24)
    {
        var home = new StudioPageDesign(
            "home-id", "Home", landingPage, StudioLayoutKind.Desktop, 1280, 800,
            [
                new StudioComponentDesign(
                    "pay-id", StudioComponentKind.Button, null, "Pay Button", 24, 120, 120, 40,
                    StudioComponentStyle.Default,
                    new Dictionary<string, object?> { ["label"] = "Pay", ["targetPage"] = "Checkout" },
                    new Dictionary<string, string>(),
                    new Dictionary<StudioEventKind, string> { [StudioEventKind.OnClick] = "MsgBox \"Paid\"" }),
                new StudioComponentDesign(
                    "total-id", StudioComponentKind.Text, null, "Total Text", 24, 40, 200, 24,
                    StudioComponentStyle.Default,
                    new Dictionary<string, object?>(),
                    new Dictionary<string, string> { ["text"] = binding },
                    new Dictionary<StudioEventKind, string>()),
            ]);
        var checkout = new StudioPageDesign(
            "checkout-id", "Checkout", false, StudioLayoutKind.Desktop, 1280, 800,
            [
                new StudioComponentDesign(
                    "back-id", StudioComponentKind.Button, null, "Back Button", 24, 120, 120, 40,
                    StudioComponentStyle.Default,
                    new Dictionary<string, object?> { ["label"] = "Back", ["targetPage"] = brokenTarget ?? "Home" },
                    new Dictionary<string, string>(),
                    new Dictionary<StudioEventKind, string>()),
            ]);
        return new StudioAppDesign(
            "app-id", "Till", "till", "home-id", tokenLifetimeHours, [home, checkout]);
    }

    private static string FileContent(CSharpConversionResult result, string relativePath) =>
        result.Files.First(f => f.RelativePath == relativePath).Content;

    [Fact]
    public void Convert_Emits_One_File_Per_Page_And_Component()
    {
        var result = new CSharpConverter().Convert(SampleApp(), FakeTranslate);

        Assert.True(result.Success);
        Assert.Empty(result.Diagnostics);
        Assert.Contains(result.Files, f => f.RelativePath == "AppConfig.cs");
        Assert.Contains(result.Files, f => f.RelativePath == "TillApp.cs");
        Assert.Contains(result.Files, f => f.RelativePath == "Pages/HomePage.cs");
        Assert.Contains(result.Files, f => f.RelativePath == "Pages/CheckoutPage.cs");
        Assert.Contains(result.Files, f => f.RelativePath == "Components/PayButtonComponent.cs");
        Assert.Contains(result.Files, f => f.RelativePath == "Components/TotalTextComponent.cs");
        Assert.Contains(result.Files, f => f.RelativePath == "Components/BackButtonComponent.cs");
        Assert.Equal(7, result.Files.Count);
    }

    [Fact]
    public void AppConfig_Carries_Landing_Page_And_Token_Lifetime()
    {
        var result = new CSharpConverter().Convert(SampleApp(), FakeTranslate);
        var config = FileContent(result, "AppConfig.cs");

        Assert.Contains("public const string LandingPage = \"Home\";", config);
        Assert.Contains("public static readonly int? TokenLifetimeHours = 24;", config);
    }

    [Fact]
    public void Null_Token_Lifetime_Means_Main_Token()
    {
        var result = new CSharpConverter().Convert(SampleApp(tokenLifetimeHours: null), FakeTranslate);
        var config = FileContent(result, "AppConfig.cs");

        Assert.Contains("public static readonly int? TokenLifetimeHours = null;", config);
    }

    [Fact]
    public void Page_File_Holds_Its_Components_And_Navigation()
    {
        var result = new CSharpConverter().Convert(SampleApp(), FakeTranslate);
        var page = FileContent(result, "Pages/HomePage.cs");

        Assert.Contains("public PayButtonComponent PayButton { get; } = new();", page);
        Assert.Contains("public TotalTextComponent TotalText { get; } = new();", page);
        Assert.Contains("public void NavigateTo(string pageName)", page);
        Assert.Contains("public bool IsLandingPage => true;", page);
    }

    [Fact]
    public void Component_File_Writes_Style_Out_In_Full_And_The_Event_Method()
    {
        var result = new CSharpConverter().Convert(SampleApp(), FakeTranslate);
        var component = FileContent(result, "Components/PayButtonComponent.cs");

        Assert.Contains("public int X { get; } = 24;", component);
        Assert.Contains("public int Y { get; } = 120;", component);
        Assert.Contains("public string BackgroundColor { get; } = \"transparent\";", component);
        Assert.Contains("public string BorderColor { get; } = \"transparent\";", component);
        Assert.Contains("public int FontSize { get; } = 14;", component);
        Assert.Contains("public string Label { get; } = \"Pay\";", component);
        Assert.Contains("public void OnClick()", component);
    }

    [Fact]
    public void Binding_Becomes_A_Data_Lookup_On_The_Page()
    {
        var result = new CSharpConverter().Convert(SampleApp(), FakeTranslate);
        var component = FileContent(result, "Components/TotalTextComponent.cs");

        Assert.Contains("public object? Text => Page.Data[\"@sale.total\"];", component);
    }

    [Fact]
    public void Broken_Link_Blocks_Publish()
    {
        var result = new CSharpConverter().Convert(SampleApp(brokenTarget: "Missing"), FakeTranslate);

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "BROKEN_LINK" && d.Kind == "broken-link");
    }

    [Fact]
    public void Incomplete_Formula_Blocks_Publish()
    {
        var result = new CSharpConverter().Convert(SampleApp(binding: "sale.total"), FakeTranslate);

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "INCOMPLETE_FORMULA" && d.Kind == "incomplete-formula");
    }

    [Fact]
    public void Missing_Landing_Page_Blocks_Publish()
    {
        var result = new CSharpConverter().Convert(SampleApp(landingPage: false), FakeTranslate);

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "LANDING_PAGE_MISSING");
    }

    [Fact]
    public void Event_Code_That_Cannot_Compile_Blocks_Publish()
    {
        CSharpConverter.TranslateEventCode failing = (_, _) => ((string?)null, "boom");
        var result = new CSharpConverter().Convert(SampleApp(), failing);

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "CODE_ERROR");
    }

    private static StudioAppDesign PageCodeApp(
        IReadOnlyDictionary<StudioPageEventKind, string>? events = null,
        string? declarations = null)
    {
        var home = new StudioPageDesign(
            "home-id", "Home", true, StudioLayoutKind.Desktop, 1280, 800,
            [],
            Events: events ?? new Dictionary<StudioPageEventKind, string>
            {
                [StudioPageEventKind.OnLoad] = "MsgBox \"Welcome\"",
                [StudioPageEventKind.OnActivate] = "MsgBox \"Shown\"",
            },
            Declarations: declarations ?? "Dim Total As Integer\nConst Max = 10");
        return new StudioAppDesign(
            "app-id", "Till", "till", "home-id", 24, [home]);
    }

    [Fact]
    public void Page_File_Emits_Page_Events_And_Declarations_As_Fields()
    {
        // Translator that really emits the MsgBox call, so the
        // ShowMessage stub is needed.
        CSharpConverter.TranslateEventCode msgBoxTranslate = (vbCode, methodName) =>
            ($"public void {methodName}()\n{{\n    ShowMessage(\"x\");\n}}", null);
        var result = new CSharpConverter().Convert(PageCodeApp(), msgBoxTranslate);
        var page = FileContent(result, "Pages/HomePage.cs");

        Assert.True(result.Success);
        Assert.Empty(result.Diagnostics);
        Assert.Contains("private int Total;", page);
        Assert.Contains("private const int Max = 10;", page);
        Assert.Contains("public void OnLoad()", page);
        Assert.Contains("public void OnActivate()", page);
        // The events use MsgBox, so the page class needs the
        // ShowMessage stub or the generated C# will not compile.
        Assert.Contains("private static void ShowMessage(string message)", page);
    }

    [Fact]
    public void Page_Declarations_And_Events_Are_Optional()
    {
        var home = new StudioPageDesign(
            "home-id", "Home", true, StudioLayoutKind.Desktop, 1280, 800, []);
        var app = new StudioAppDesign(
            "app-id", "Till", "till", "home-id", 24, [home]);
        var result = new CSharpConverter().Convert(app, FakeTranslate);
        var page = FileContent(result, "Pages/HomePage.cs");

        Assert.True(result.Success);
        Assert.DoesNotContain("private int Total;", page);
        Assert.DoesNotContain("public void OnLoad()", page);
    }

    [Fact]
    public void Page_Declaration_That_Cannot_Convert_Blocks_Publish()
    {
        var result = new CSharpConverter().Convert(
            PageCodeApp(declarations: "Dim Total As Integer = 5"), FakeTranslate);

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "CODE_ERROR" && d.PageName == "Home");
    }

    [Fact]
    public void Page_Declaration_With_Bad_Type_Blocks_Publish()
    {
        var result = new CSharpConverter().Convert(
            PageCodeApp(declarations: "Dim Total As Constan"), FakeTranslate);

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "CODE_ERROR" && d.PageName == "Home");
    }

    [Fact]
    public void Page_Event_That_Cannot_Compile_Blocks_Publish()
    {
        CSharpConverter.TranslateEventCode failing = (_, _) => ((string?)null, "boom");
        var result = new CSharpConverter().Convert(PageCodeApp(), failing);

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "CODE_ERROR" && d.PageName == "Home");
    }

    [Fact]
    public void Page_Event_Using_Declared_Variable_Compiles_With_Real_Translator()
    {
        // The gap the editor used to hide: a page OnLoad using a
        // (General) Dim must not block Publish. The real page-event
        // translator knows the declarations, so Total is declared.
        var app = PageCodeApp(
            events: new Dictionary<StudioPageEventKind, string>
            {
                [StudioPageEventKind.OnLoad] = "Total = Total + 1",
            });
        var result = new CSharpConverter().Convert(
            app,
            Platform.Modules.Studio.StudioCodeTranslator.Translate,
            Platform.Modules.Studio.StudioCodeTranslator.TranslatePageEvent);

        Assert.True(result.Success);
        Assert.Empty(result.Diagnostics);
        Assert.Contains("private int Total;", FileContent(result, "Pages/HomePage.cs"));
    }
}
