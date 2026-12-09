using System.Text.Json;
using Platform.Modules.Studio;

namespace Platform.Tests;

/// <summary>
/// App Studio backend rules, without a database: design validation
/// (the checks Publish blocks on and Save never does) and the version
/// and token rules. The service and store need Postgres and are
/// covered by StudioBackendDbTests once the merge adds the Studio
/// project reference to this test project (see MERGE-NOTES.md).
/// </summary>
public sealed class StudioBackendTests
{
    private static readonly StudioDesignValidator Validator = new();

    private static JsonElement Design(string json) =>
        JsonSerializer.Deserialize<JsonElement>(json);

    private const string CleanDesign = """
        {
            "id": "app-1", "name": "Till", "slug": "till",
            "landingPageId": "home", "tokenLifetimeHours": null,
            "pages": [
                {
                    "id": "home", "name": "Home", "isLandingPage": true,
                    "layout": "desktop", "width": 1280, "height": 800,
                    "components": [
                        {
                            "id": "pay", "type": "button", "parentId": null, "name": "Pay",
                            "x": 10, "y": 10, "width": 120, "height": 40,
                            "style": {}, "props": { "label": "Pay", "targetPage": "Checkout" },
                            "bindings": {}, "events": {}
                        },
                        {
                            "id": "total", "type": "text", "parentId": null, "name": "Total",
                            "x": 10, "y": 60, "width": 200, "height": 24,
                            "style": {}, "props": {},
                            "bindings": { "text": "@sale.total" }, "events": {}
                        },
                        {
                            "id": "logo", "type": "image", "parentId": null, "name": "Logo",
                            "x": 10, "y": 100, "width": 200, "height": 40,
                            "style": {}, "props": { "src": "@tenant.logo" },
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
        """;

    [Fact]
    public void ValidateDesign_CleanDesign_HasNoDiagnostics()
    {
        var diagnostics = Validator.ValidateDesign(Design(CleanDesign));

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ValidateDesign_NoLandingPage_IsError()
    {
        var design = Design(CleanDesign);
        var changed = design.GetRawText().Replace("\"isLandingPage\": true", "\"isLandingPage\": false");

        var diagnostics = Validator.ValidateDesign(Design(changed));

        Assert.Contains(diagnostics, d => d.Code == "no-landing-page" && d.Kind == "error");
    }

    [Fact]
    public void ValidateDesign_TwoLandingPages_IsError()
    {
        var design = Design(CleanDesign);
        var changed = design.GetRawText().Replace(
            "\"id\": \"checkout\", \"name\": \"Checkout\", \"isLandingPage\": false",
            "\"id\": \"checkout\", \"name\": \"Checkout\", \"isLandingPage\": true");

        var diagnostics = Validator.ValidateDesign(Design(changed));

        Assert.Contains(diagnostics, d => d.Code == "many-landing-pages");
    }

    [Fact]
    public void ValidateDesign_LandingPageIdMismatch_IsError()
    {
        var design = Design(CleanDesign);
        var changed = design.GetRawText().Replace("\"landingPageId\": \"home\"", "\"landingPageId\": \"checkout\"");

        var diagnostics = Validator.ValidateDesign(Design(changed));

        Assert.Contains(diagnostics, d => d.Code == "landing-page-mismatch");
    }

    [Fact]
    public void ValidateDesign_BadBinding_IsIncompleteFormula()
    {
        var changed = Design(CleanDesign).GetRawText().Replace("@sale.total", "@sale.");

        var diagnostics = Validator.ValidateDesign(Design(changed));

        Assert.Contains(diagnostics, d => d.Code == "binding-bad-path" && d.Kind == "incomplete-formula");
    }

    [Fact]
    public void ValidateDesign_NavigationToMissingPage_IsBrokenLink()
    {
        var changed = Design(CleanDesign).GetRawText().Replace("\"targetPage\": \"Checkout\"", "\"targetPage\": \"Nope\"");

        var diagnostics = Validator.ValidateDesign(Design(changed));

        Assert.Contains(diagnostics, d => d.Code == "navigation-target-missing" && d.Kind == "broken-link");
    }

    [Fact]
    public void ValidateDesign_NavigationByPageId_IsFine()
    {
        var changed = Design(CleanDesign).GetRawText().Replace("\"targetPage\": \"Checkout\"", "\"targetPage\": \"checkout\"");

        var diagnostics = Validator.ValidateDesign(Design(changed));

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ValidateDesign_ImageFilePath_IsBrokenLink()
    {
        var changed = Design(CleanDesign).GetRawText().Replace("@tenant.logo", "images/logo.png");

        var diagnostics = Validator.ValidateDesign(Design(changed));

        Assert.Contains(diagnostics, d => d.Code == "image-not-a-reference" && d.Kind == "broken-link");
    }

    [Fact]
    public void ValidateDesign_ImageAssetsUrl_IsFine()
    {
        var changed = Design(CleanDesign).GetRawText().Replace("@tenant.logo", "https://assets.example.com/logo.png");

        var diagnostics = Validator.ValidateDesign(Design(changed));

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ValidateDesign_ForbiddenWordInCode_IsError()
    {
        var changed = Design(CleanDesign).GetRawText().Replace("\"events\": {}", "\"events\": { \"OnClick\": \"Shell(\\\"notepad\\\")\" }");

        var diagnostics = Validator.ValidateDesign(Design(changed));

        Assert.Contains(diagnostics, d => d.Code == "code-forbidden-word" && d.Kind == "error");
    }

    [Fact]
    public void ValidateDesign_ParentNotOnPage_IsBrokenLink()
    {
        var changed = Design(CleanDesign).GetRawText().Replace("\"parentId\": null, \"name\": \"Pay\"", "\"parentId\": \"missing-parent\", \"name\": \"Pay\"");

        var diagnostics = Validator.ValidateDesign(Design(changed));

        Assert.Contains(diagnostics, d => d.Code == "component-parent-missing" && d.Kind == "broken-link");
    }

    [Fact]
    public void ValidateDesign_UnknownComponentType_IsError()
    {
        var changed = Design(CleanDesign).GetRawText().Replace("\"type\": \"button\"", "\"type\": \"spinner\"");

        var diagnostics = Validator.ValidateDesign(Design(changed));

        Assert.Contains(diagnostics, d => d.Code == "component-bad-type");
    }

    [Fact]
    public void ValidateDesign_CustomLayoutWithoutSize_IsError()
    {
        var changed = Design(CleanDesign).GetRawText().Replace("\"layout\": \"desktop\", \"width\": 1280, \"height\": 800", "\"layout\": \"custom\"");

        var diagnostics = Validator.ValidateDesign(Design(changed));

        Assert.Contains(diagnostics, d => d.Code == "page-custom-no-size");
    }

    private const string PageCodeDesign = """
        {
            "id": "app-1", "name": "Till", "slug": "till",
            "landingPageId": "home", "tokenLifetimeHours": null,
            "pages": [
                {
                    "id": "home", "name": "Home", "isLandingPage": true,
                    "layout": "desktop", "width": 1280, "height": 800,
                    "events": { "OnLoad": "MsgBox \"Welcome\"" },
                    "declarations": "Dim Total As Integer\nConst Max = 10",
                    "components": []
                },
                {
                    "id": "checkout", "name": "Checkout", "isLandingPage": false,
                    "layout": "desktop", "width": 1280, "height": 800,
                    "components": []
                }
            ]
        }
        """;

    [Fact]
    public void ValidateDesign_PageCode_CleanDesign_HasNoDiagnostics()
    {
        var diagnostics = Validator.ValidateDesign(Design(PageCodeDesign));

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ValidateDesign_PageEvent_ForbiddenWord_IsError()
    {
        var changed = Design(PageCodeDesign).GetRawText()
            .Replace("MsgBox \\\"Welcome\\\"", "Shell(\\\"notepad\\\")");

        var diagnostics = Validator.ValidateDesign(Design(changed));

        Assert.Contains(diagnostics, d => d.Code == "code-forbidden-word" && d.Kind == "error"
            && d.PageId == "home" && d.ComponentId == null);
    }

    [Fact]
    public void ValidateDesign_PageDeclarations_BadType_IsError()
    {
        var changed = Design(PageCodeDesign).GetRawText()
            .Replace("Dim Total As Integer", "Dim Total As Constan");

        var diagnostics = Validator.ValidateDesign(Design(changed));

        Assert.Contains(diagnostics, d => d.Code == "page-declarations-error" && d.Kind == "error"
            && d.PageId == "home" && d.ComponentId == null);
    }

    [Fact]
    public void ValidateDesign_PageDeclarations_MissingValue_IsError()
    {
        var changed = Design(PageCodeDesign).GetRawText()
            .Replace("Const Max = 10", "Const Max");

        var diagnostics = Validator.ValidateDesign(Design(changed));

        Assert.Contains(diagnostics, d => d.Code == "page-declarations-error" && d.Kind == "error");
    }

    [Fact]
    public void ValidateDesign_NotAnObject_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => Validator.ValidateDesign(Design("[]")));
    }

    [Fact]
    public void ValidateDesign_NoPages_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => Validator.ValidateDesign(Design("{}")));
    }

    [Fact]
    public void Versioning_NextVersion_Increments()
    {
        Assert.Equal(1, StudioVersioning.NextVersionNo(0));
        Assert.Equal(11, StudioVersioning.NextVersionNo(10));
    }

    [Fact]
    public void Versioning_Rotation_AtTenEditedVersions()
    {
        Assert.False(StudioVersioning.NeedsRotation(9));
        Assert.True(StudioVersioning.NeedsRotation(10));
        Assert.True(StudioVersioning.NeedsRotation(11));
        Assert.Equal(0, StudioVersioning.ProtectedVersion);
        Assert.Equal(11, StudioVersioning.MaxVersions);
        Assert.Equal(10, StudioVersioning.MaxEditedVersions);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(10, true)]
    [InlineData(11, false)]
    [InlineData(-1, false)]
    public void Versioning_PublishableVersions_AreV0ToV10(int versionNo, bool expected)
    {
        // Version 0 is the first publish (it goes live, like the
        // Store's install); later publishes are v1 to v10. Anything
        // else is not a version this app has.
        Assert.Equal(expected, StudioVersioning.IsPublishableVersion(versionNo));
    }

    [Theory]
    [InlineData(null, 4)]
    [InlineData(24, 24)]
    [InlineData(168, 168)]
    public void Versioning_TokenLifetime_DefaultsToFourHours(int? hours, int expected)
    {
        Assert.Equal(expected, StudioVersioning.TokenLifetimeHoursOrDefault(hours));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(169)]
    public void Versioning_TokenLifetime_OutOfRange_Throws(int hours)
    {
        Assert.Throws<InvalidOperationException>(() => StudioVersioning.TokenLifetimeHoursOrDefault(hours));
    }

    [Fact]
    public void Versioning_Slugify_MatchesRegistryRule()
    {
        Assert.Equal("my-till-app", StudioVersioning.Slugify("My Till App"));
        Assert.Equal("till", StudioVersioning.Slugify("  Till! "));
        Assert.Equal("a-b", StudioVersioning.Slugify("A & B"));
    }
}
