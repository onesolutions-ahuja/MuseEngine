using System.Text.Json;
using Platform.Modules.Studio;
using Platform.Modules.Studio.Converter.CSharp;

namespace Platform.Tests;

/// <summary>
/// Page code in the published app: page events become JavaScript
/// handlers that actually run (OnUnload before leaving a page, OnLoad
/// then OnActivate after showing one), and page declarations become
/// shared variables inside the page handler. A declaration that cannot
/// be converted blocks Publish instead of being dropped.
/// </summary>
public sealed class StudioPublishBuilderTests
{
    private static JsonElement Design(string pageEvents, string declarations) =>
        JsonSerializer.Deserialize<JsonElement>($$"""
            {
                "id": "app-1", "name": "Till", "slug": "till",
                "landingPageId": "home", "tokenLifetimeHours": null,
                "pages": [
                    {
                        "id": "home", "name": "Home", "isLandingPage": true,
                        "layout": "desktop", "width": 1280, "height": 800,
                        "events": {{pageEvents}},
                        "declarations": {{JsonSerializer.Serialize(declarations)}},
                        "components": [
                            {
                                "id": "pay", "type": "button", "parentId": null, "name": "Pay",
                                "x": 10, "y": 10, "width": 120, "height": 40,
                                "style": {}, "props": { "label": "Pay" },
                                "bindings": {}, "events": {}
                            }
                        ]
                    },
                    {
                        "id": "checkout", "name": "Checkout", "isLandingPage": false,
                        "layout": "desktop", "width": 1280, "height": 800,
                        "components": []
                    }
                ]
            }
            """);

    private static string FileContent(StudioPublishBuilder.BuildResult result, string relativePath) =>
        result.Files.First(f => f.RelativePath == relativePath).Content;

    [Fact]
    public void Build_PageEvents_Run_In_The_Published_App()
    {
        var design = Design(
            """{ "OnLoad": "MsgBox \"Welcome\"", "OnActivate": "MsgBox \"Shown\"", "OnUnload": "MsgBox \"Bye\"" }""",
            "Dim Total As Integer\nConst Max = 10");
        var result = new StudioPublishBuilder(new CSharpConverter()).Build(design, "Till", "till");

        Assert.True(result.Success);
        Assert.Empty(result.Diagnostics);

        var handler = FileContent(result, "handlers/HomePage.ts");
        Assert.Contains("handleHomePageLoad", handler);
        Assert.Contains("handleHomePageActivate", handler);
        Assert.Contains("handleHomePageUnload", handler);

        var appJs = FileContent(result, "app.js");
        Assert.Contains("let Total = 0;", appJs);
        Assert.Contains("const Max = 10;", appJs);
        Assert.Contains("prev.OnUnload", appJs);
        Assert.Contains("ph.OnLoad", appJs);
        Assert.Contains("ph.OnActivate", appJs);
    }

    [Fact]
    public void Build_PageWithoutEvents_HasNoPageHandler()
    {
        var design = Design("{}", string.Empty);
        var result = new StudioPublishBuilder(new CSharpConverter()).Build(design, "Till", "till");

        Assert.True(result.Success);
        Assert.DoesNotContain(result.Files, f => f.RelativePath == "handlers/HomePage.ts");
    }

    [Fact]
    public void Build_BadPageDeclaration_Blocks_Publish()
    {
        var design = Design("{}", "Dim Total As Integer = 5");
        var result = new StudioPublishBuilder(new CSharpConverter()).Build(design, "Till", "till");

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "PAGE_DECLARATION_ERROR" && d.PageName == "Home");
    }

    [Fact]
    public void Build_BadPageEvent_Blocks_Publish()
    {
        var design = Design("""{ "OnLoad": "Shell(\"notepad\")" }""", string.Empty);
        var result = new StudioPublishBuilder(new CSharpConverter()).Build(design, "Till", "till");

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "TS_FORBIDDEN");
    }
}
