using System.Text.Json;
using Platform.CodeEngine;
using Platform.DataResolver;

namespace Platform.Modules.Studio;

/// <summary>
/// One problem found in a design, in the shape of the frozen contract's
/// DesignDiagnostic: which page and component, a short code, a plain
/// message, and the kind. Kinds: 'broken-link', 'incomplete-formula',
/// 'error'. Publish is blocked by any diagnostic; Save never is.
/// </summary>
public sealed record DesignDiagnostic(
    string? PageId,
    string? ComponentId,
    string Code,
    string Message,
    string Kind);

/// <summary>
/// Checks a StudioApp design (the frozen contract's JSON shape) without
/// a database. Pure: every check here is testable without Postgres.
/// Deeper checks — whether an @ binding actually resolves against this
/// tenant's objects and permissions — need the Data Resolver and run
/// at Publish time in the service, not here.
/// </summary>
public sealed class StudioDesignValidator
{
    /// <summary>Component types in the frozen contract's library.</summary>
    public static readonly IReadOnlySet<string> KnownComponentTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "button", "text", "input", "list", "table", "image", "menubar", "menuitem", "container",
    };

    /// <summary>Layouts in the frozen contract. 'custom' uses the page's own width/height.</summary>
    public static readonly IReadOnlySet<string> KnownLayouts = new HashSet<string>(StringComparer.Ordinal)
    {
        "mobile", "desktop", "tablet", "custom",
    };

    /// <summary>Forbidden words in user code, from the frozen contract. Checked as whole words, case-insensitive.</summary>
    public static readonly IReadOnlyList<string> ForbiddenWords = ["Declare", "CreateObject", "Shell", "GoTo"];

    /// <summary>
    /// Validates a design. Returns every problem found; an empty list
    /// means the design is structurally sound. Structural problems
    /// (a design that is not an object, or has no pages) are not
    /// diagnostics: they throw, because there is no design to save.
    /// </summary>
    public IReadOnlyList<DesignDiagnostic> ValidateDesign(JsonElement design)
    {
        if (design.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("The app design must be a JSON object with a pages list.");
        }
        if (!design.TryGetProperty("pages", out var pages) || pages.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("The app design must have a pages list.");
        }

        var diagnostics = new List<DesignDiagnostic>();
        var pageIds = new HashSet<string>(StringComparer.Ordinal);
        var pageNames = new HashSet<string>(StringComparer.Ordinal);
        var landingPages = new List<string>();
        string? landingPageId = null;
        if (design.TryGetProperty("landingPageId", out var landing) && landing.ValueKind == JsonValueKind.String)
        {
            landingPageId = landing.GetString();
        }

        // First pass: every page id and name, so a navigation target
        // that points at a later page is not wrongly called missing.
        foreach (var page in pages.EnumerateArray())
        {
            var pageId = GetString(page, "id");
            var pageName = GetString(page, "name");
            if (string.IsNullOrEmpty(pageId))
            {
                diagnostics.Add(new DesignDiagnostic(null, null, "page-no-id",
                    $"Page '{pageName ?? "(unnamed page)"}' has no id.", "error"));
                continue;
            }
            if (!pageIds.Add(pageId))
            {
                diagnostics.Add(new DesignDiagnostic(pageId, null, "page-duplicate-id",
                    $"Two pages have the id '{pageId}'. Page ids must be unique.", "error"));
            }
            if (!string.IsNullOrEmpty(pageName))
            {
                pageNames.Add(pageName);
            }
        }

        foreach (var page in pages.EnumerateArray())
        {
            ValidatePage(page, diagnostics, pageIds, pageNames, landingPages);
        }

        if (landingPages.Count == 0)
        {
            diagnostics.Add(new DesignDiagnostic(null, null, "no-landing-page",
                "No page is marked as the landing page. Mark one page as the landing page in App Studio.", "error"));
        }
        else if (landingPages.Count > 1)
        {
            diagnostics.Add(new DesignDiagnostic(null, null, "many-landing-pages",
                $"More than one page is marked as the landing page ({string.Join(", ", landingPages)}). Exactly one page is the landing page.", "error"));
        }
        else if (!string.IsNullOrEmpty(landingPageId) && landingPages[0] != landingPageId)
        {
            diagnostics.Add(new DesignDiagnostic(landingPages[0], null, "landing-page-mismatch",
                "The app's landing page does not match the page marked as the landing page. Set the landing page again in App Studio.", "error"));
        }

        return diagnostics;
    }

    private static void ValidatePage(
        JsonElement page,
        List<DesignDiagnostic> diagnostics,
        HashSet<string> pageIds,
        HashSet<string> pageNames,
        List<string> landingPages)
    {
        var pageId = GetString(page, "id");
        var pageName = GetString(page, "name") ?? "(unnamed page)";

        if (string.IsNullOrEmpty(pageId))
        {
            // Already reported in the first pass.
            return;
        }

        var layout = GetString(page, "layout");
        if (layout is null || !KnownLayouts.Contains(layout))
        {
            diagnostics.Add(new DesignDiagnostic(pageId, null, "page-bad-layout",
                $"Page '{pageName}' has an unknown layout '{layout}'. Use mobile, desktop, tablet or custom.", "error"));
        }
        else if (layout == "custom" && (!HasNumber(page, "width") || !HasNumber(page, "height")))
        {
            diagnostics.Add(new DesignDiagnostic(pageId, null, "page-custom-no-size",
                $"Page '{pageName}' uses the custom layout but has no width and height.", "error"));
        }

        if (IsTrue(page, "isLandingPage"))
        {
            landingPages.Add(pageId);
        }

        // Page code, VB6 form style: the page's own events, and its
        // (General)/(Declarations) section. Validated even when the
        // page has no components at all.
        if (page.TryGetProperty("events", out var pageEvents) && pageEvents.ValueKind == JsonValueKind.Object)
        {
            foreach (var evt in pageEvents.EnumerateObject())
            {
                ValidateEventCode(pageId, null, $"Page '{pageName}'", evt, diagnostics);
            }
        }

        if (page.TryGetProperty("declarations", out var declarations)
            && declarations.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(declarations.GetString()))
        {
            var result = new VbCodeCompiler().Compile(declarations.GetString()!);
            if (!result.Success)
            {
                foreach (var problem in result.Diagnostics)
                {
                    diagnostics.Add(new DesignDiagnostic(pageId, null, "page-declarations-error",
                        $"Page '{pageName}' has a problem in its declarations (line {problem.Line}): {problem.Message}", "error"));
                }
            }
        }

        // Page events are compiled the way Publish compiles them: with
        // the page's declarations known, so a page OnLoad using a
        // declared variable is fine, and a truly undeclared variable
        // is an error here — not a surprise at Publish time.
        if (page.TryGetProperty("events", out var pageEventsForCompile)
            && pageEventsForCompile.ValueKind == JsonValueKind.Object)
        {
            var declarationsText = page.TryGetProperty("declarations", out var decl)
                && decl.ValueKind == JsonValueKind.String ? decl.GetString() : null;
            var knownVariables = Platform.Modules.Studio.Converter.CSharp.VbDeclarationTranslator.TryParseVariables(
                declarationsText, out var variables, out _)
                ? variables : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var evt in pageEventsForCompile.EnumerateObject())
            {
                if (evt.Value.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(evt.Value.GetString()))
                {
                    continue;
                }

                var result = new VbCodeCompiler().CompileEventHandler(evt.Value.GetString()!, evt.Name, knownVariables);
                if (!result.Success)
                {
                    foreach (var problem in result.Diagnostics)
                    {
                        diagnostics.Add(new DesignDiagnostic(pageId, null, "page-code-error",
                            $"Page '{pageName}' has a problem in its {evt.Name} code (line {problem.Line}): {problem.Message}", "error"));
                    }
                }
            }
        }

        if (!page.TryGetProperty("components", out var components) || components.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var componentIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var component in components.EnumerateArray())
        {
            ValidateComponent(page, component, diagnostics, componentIds);
        }

        // A component's parent must be another component on the same
        // page (nesting is by parentId). A parent that is not there is
        // a broken link, like a navigation target that is not there.
        foreach (var component in components.EnumerateArray())
        {
            var componentId = GetString(component, "id");
            var parentId = GetString(component, "parentId");
            if (componentId is not null && parentId is not null && !componentIds.Contains(parentId))
            {
                diagnostics.Add(new DesignDiagnostic(pageId, componentId, "component-parent-missing",
                    $"Component '{GetString(component, "name") ?? componentId}' has a parent '{parentId}' that is not on page '{pageName}'.", "broken-link"));
            }
        }

        // Navigation targets must be pages of this app: the menubar is
        // a component the user makes, and its click goes to a page.
        foreach (var component in components.EnumerateArray())
        {
            ValidateNavigationTarget(pageId, component, diagnostics, pageIds, pageNames);
        }
    }

    private static void ValidateComponent(
        JsonElement page,
        JsonElement component,
        List<DesignDiagnostic> diagnostics,
        HashSet<string> componentIds)
    {
        var pageId = GetString(page, "id");
        var componentId = GetString(component, "id");
        var name = GetString(component, "name") ?? componentId ?? "(unnamed component)";

        if (string.IsNullOrEmpty(componentId))
        {
            diagnostics.Add(new DesignDiagnostic(pageId, null, "component-no-id",
                $"A component on page '{GetString(page, "name")}' has no id.", "error"));
            return;
        }
        if (!componentIds.Add(componentId))
        {
            diagnostics.Add(new DesignDiagnostic(pageId, componentId, "component-duplicate-id",
                $"Two components have the id '{componentId}' on page '{GetString(page, "name")}'. Component ids must be unique on a page.", "error"));
            return;
        }

        var type = GetString(component, "type");
        if (type is null || !KnownComponentTypes.Contains(type))
        {
            diagnostics.Add(new DesignDiagnostic(pageId, componentId, "component-bad-type",
                $"Component '{name}' has an unknown type '{type}'.", "error"));
        }

        foreach (var number in new[] { "x", "y", "width", "height" })
        {
            if (!HasNumber(component, number))
            {
                diagnostics.Add(new DesignDiagnostic(pageId, componentId, "component-no-position",
                    $"Component '{name}' has no {number}. Set its position in the property panel.", "error"));
            }
        }

        if (component.TryGetProperty("bindings", out var bindings) && bindings.ValueKind == JsonValueKind.Object)
        {
            foreach (var binding in bindings.EnumerateObject())
            {
                ValidateBinding(pageId, componentId, name, binding, diagnostics);
            }
        }

        if (component.TryGetProperty("props", out var props) && props.ValueKind == JsonValueKind.Object)
        {
            ValidateImageSource(pageId, componentId, name, type, props, diagnostics);
        }

        if (component.TryGetProperty("events", out var events) && events.ValueKind == JsonValueKind.Object)
        {
            foreach (var evt in events.EnumerateObject())
            {
                ValidateEventCode(pageId, componentId, $"Component '{name}'", evt, diagnostics);
            }
        }
    }

    private static void ValidateBinding(
        string? pageId, string? componentId, string name,
        JsonProperty binding, List<DesignDiagnostic> diagnostics)
    {
        if (binding.Value.ValueKind != JsonValueKind.String)
        {
            diagnostics.Add(new DesignDiagnostic(pageId, componentId, "binding-not-text",
                $"Component '{name}' binds '{binding.Name}' to something that is not text.", "incomplete-formula"));
            return;
        }
        var value = binding.Value.GetString()!;
        if (!value.StartsWith("@", StringComparison.Ordinal))
        {
            // A plain value is not a binding: nothing to check.
            return;
        }
        try
        {
            _ = AtPathParser.Parse(value);
        }
        catch (AtPathException ex)
        {
            diagnostics.Add(new DesignDiagnostic(pageId, componentId, "binding-bad-path",
                $"Component '{name}' binds '{binding.Name}' to '{value}', which is not a valid @ path: {ex.Message}", "incomplete-formula"));
        }
    }

    /// <summary>
    /// Images are references only: an assets-library URL or an @ field
    /// such as @user.photo. A file path would mean saving image bytes
    /// in the app folder, which the converter never does.
    /// </summary>
    private static void ValidateImageSource(
        string? pageId, string? componentId, string name, string? type,
        JsonElement props, List<DesignDiagnostic> diagnostics)
    {
        if (type != "image" || !props.TryGetProperty("src", out var src) || src.ValueKind != JsonValueKind.String)
        {
            return;
        }
        var value = src.GetString()!;
        if (value.StartsWith("@", StringComparison.Ordinal))
        {
            try
            {
                _ = AtPathParser.Parse(value);
            }
            catch (AtPathException ex)
            {
                diagnostics.Add(new DesignDiagnostic(pageId, componentId, "image-bad-path",
                    $"Image '{name}' refers to '{value}', which is not a valid @ path: {ex.Message}", "incomplete-formula"));
            }
            return;
        }
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            diagnostics.Add(new DesignDiagnostic(pageId, componentId, "image-not-a-reference",
                $"Image '{name}' refers to '{value}', which is neither an assets-library URL nor an @ field. Images are references only — never save image bytes in the app folder.", "broken-link"));
        }
    }

    private static void ValidateNavigationTarget(
        string? pageId, JsonElement component,
        List<DesignDiagnostic> diagnostics,
        HashSet<string> pageIds, HashSet<string> pageNames)
    {
        var componentId = GetString(component, "id");
        var name = GetString(component, "name") ?? componentId ?? "(unnamed component)";
        if (!component.TryGetProperty("props", out var props) || props.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        if (!props.TryGetProperty("targetPage", out var target) || target.ValueKind != JsonValueKind.String)
        {
            return;
        }
        var targetPage = target.GetString()!;
        if (string.IsNullOrWhiteSpace(targetPage))
        {
            return;
        }
        if (!pageIds.Contains(targetPage) && !pageNames.Contains(targetPage))
        {
            diagnostics.Add(new DesignDiagnostic(pageId, componentId, "navigation-target-missing",
                $"Component '{name}' navigates to page '{targetPage}', which does not exist in this app.", "broken-link"));
        }
    }

    private static void ValidateEventCode(
        string? pageId, string? componentId, string subject,
        JsonProperty evt, List<DesignDiagnostic> diagnostics)
    {
        if (evt.Value.ValueKind != JsonValueKind.String)
        {
            return;
        }
        var code = evt.Value.GetString()!;
        var words = code.Split([' ', '\t', '\r', '\n', '(', ')', '.', ',', ';', ':', '=', '+', '-', '*', '/', '"', '\''],
            StringSplitOptions.RemoveEmptyEntries);
        foreach (var forbidden in ForbiddenWords)
        {
            if (words.Any(w => string.Equals(w, forbidden, StringComparison.OrdinalIgnoreCase)))
            {
                diagnostics.Add(new DesignDiagnostic(pageId, componentId, "code-forbidden-word",
                    $"{subject} uses '{forbidden}' in its {evt.Name} code. That is not allowed in app code.", "error"));
                return;
            }
        }
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool HasNumber(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number;

    private static bool IsTrue(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind is JsonValueKind.True;
}
