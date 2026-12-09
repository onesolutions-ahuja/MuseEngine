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

    [Fact]
    public void Build_Emits_A_Buildable_Project_And_Manifest()
    {
        var design = Design("{}", string.Empty);
        var result = new StudioPublishBuilder(new CSharpConverter()).Build(design, "Till", "till", 3);

        Assert.True(result.Success);
        Assert.Empty(result.Diagnostics);

        var project = FileContent(result, "TillApp.csproj");
        Assert.Contains("<TargetFramework>net10.0</TargetFramework>", project);
        Assert.Contains("<AssemblyName>TillApp</AssemblyName>", project);
        Assert.DoesNotContain("PackageReference", project);

        using var manifest = JsonDocument.Parse(FileContent(result, "app.json"));
        var root = manifest.RootElement;
        Assert.Equal("till", root.GetProperty("slug").GetString());
        Assert.Equal(3, root.GetProperty("version").GetInt32());
        Assert.Equal("Home", root.GetProperty("landingPage").GetString());
        Assert.True(root.TryGetProperty("tokenLifetimeHours", out _));
    }

    [Fact]
    public void Build_Emits_The_React_Tree_And_Per_Component_Css()
    {
        var design = Design("{}", string.Empty);
        var result = new StudioPublishBuilder(new CSharpConverter()).Build(design, "Till", "till", 1);

        Assert.True(result.Success);

        // The project tree a developer recognises.
        Assert.Contains("\"react\"", FileContent(result, "react/package.json"));
        Assert.Contains("plugin-react", FileContent(result, "react/vite.config.ts"));
        Assert.Contains("/src/main.tsx", FileContent(result, "react/index.html"));
        Assert.Contains("createRoot", FileContent(result, "react/src/main.tsx"));
        Assert.Contains("HomePage", FileContent(result, "react/src/App.tsx"));

        // One page file per page, composing its components.
        var homePage = FileContent(result, "react/src/pages/HomePage.tsx");
        Assert.Contains("import Pay from '../components/Pay';", homePage);
        Assert.Contains("<Pay />", homePage);
        Assert.Contains(result.Files, f => f.RelativePath == "react/src/pages/CheckoutPage.tsx");

        // One component file per component, with its own CSS.
        var pay = FileContent(result, "react/src/components/Pay.tsx");
        Assert.Contains("import './Pay.css';", pay);
        Assert.Contains("className=\"cmp-pay\"", pay);
        Assert.Contains("{\"Pay\"}</button>", pay);

        var payCss = FileContent(result, "react/src/components/Pay.css");
        Assert.Contains(".cmp-pay", payCss);
        Assert.Contains("background-color:", payCss);

        // The per-component rule is the same rule the per-page file writes.
        var homeCss = FileContent(result, "styles/Home.css");
        Assert.Contains(".cmp-pay", homeCss);
        Assert.Contains("background-color: transparent;", payCss);
        Assert.Contains("background-color: transparent;", homeCss);

        // A component with no events and no bindings still gets a file.
        Assert.Contains(result.Files, f => f.RelativePath == "react/src/components/Pay.tsx");
    }

    [Fact]
    public void Build_React_Component_Imports_Its_Handler()
    {
        var design = JsonSerializer.Deserialize<JsonElement>("""
            {
                "id": "app-1", "name": "Till", "slug": "till",
                "landingPageId": "home", "tokenLifetimeHours": 24,
                "pages": [
                    {
                        "id": "home", "name": "Home", "isLandingPage": true,
                        "layout": "desktop", "width": 1280, "height": 800,
                        "components": [
                            {
                                "id": "pay", "type": "button", "parentId": null, "name": "Pay",
                                "x": 10, "y": 10, "width": 120, "height": 40,
                                "style": {}, "props": { "label": "Pay" },
                                "bindings": {}, "events": { "OnClick": "MsgBox \"Paid\"" }
                            }
                        ]
                    }
                ]
            }
            """);
        var result = new StudioPublishBuilder(new CSharpConverter()).Build(design, "Till", "till", 1);

        Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));

        var pay = FileContent(result, "react/src/components/Pay.tsx");
        Assert.Contains("handlePayClick", pay);
        Assert.Contains("from '../../handlers/Pay'", pay);
        Assert.Contains("onClick", pay);
    }

    [Fact]
    public void Build_Runtime_Fetches_App_Token_And_Calls_Out_With_It()
    {
        var design = Design("{}", string.Empty);
        var result = new StudioPublishBuilder(new CSharpConverter()).Build(design, "Till", "till", 1);

        Assert.True(result.Success);

        var appJs = FileContent(result, "app.js");
        // Per-app token first, platform token as the fallback.
        Assert.Contains("initAppToken", appJs);
        Assert.Contains("/api/apps/' + APP_SLUG + '/token", appJs);
        Assert.Contains("using the platform token", appJs);
        Assert.Contains("const authToken = () => appToken || token();", appJs);
        Assert.Contains("'Authorization': 'Bearer ' + (authToken() || '')", appJs);
        // Named Credential callout, server-side — and the VB6 spelling.
        Assert.Contains("async function callCredential(credentialApiName, operation, payload)", appJs);
        Assert.Contains("/api/apps/' + APP_SLUG + '/callout", appJs);
        Assert.Contains("async function CallCredential(credentialApiName, operation, payload)", appJs);
        // Running a generated handler on the server.
        Assert.Contains("async function runAppHandler(method, args)", appJs);
        Assert.Contains("/api/apps/' + APP_SLUG + '/run", appJs);
    }
}
