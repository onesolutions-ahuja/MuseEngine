using System.Text.Json;
using CssConverterTypes = Platform.Modules.Studio.Converter.Css;
using CSharpConverterTypes = Platform.Modules.Studio.Converter.CSharp;
using TsConverterTypes = Platform.Modules.Studio.Converter.TypeScript;

namespace Platform.Modules.Studio;

/// <summary>
/// Parses a saved App Studio design (the frozen design-model JSON the
/// client sends) into the three converter inputs. One parser, so the
/// CSS, TypeScript and C# converters always see the same design:
/// <list type="bullet">
/// <item>CSS converter: <see cref="CssConverterTypes.StudioApp"/> (nullable style = "not set", defaults applied by the converter).</item>
/// <item>C# converter: <see cref="CSharpConverterTypes.StudioAppDesign"/> (full style, defaults filled here).</item>
/// <item>TypeScript converter: one <see cref="TsConverterTypes.TsComponentInput"/> per component.</item>
/// </list>
/// A design the parser cannot read (missing pages, unknown layout or
/// component type) throws <see cref="InvalidOperationException"/> with a
/// plain message — the publish job then fails and nothing goes live.
/// </summary>
public static class StudioDesignParser
{
    public sealed record ParsedDesign(
        CssConverterTypes.StudioApp CssApp,
        CSharpConverterTypes.StudioAppDesign CSharpApp,
        IReadOnlyList<(string PageName, TsConverterTypes.TsComponentInput Component)> TypeScriptComponents,
        string LandingPageName);

    public static ParsedDesign Parse(JsonElement design)
    {
        if (design.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("The saved design is not an object with a pages list.");
        }

        var appName = RequiredString(design, "name", "The design must have an app name.");
        var appId = OptionalString(design, "id") ?? string.Empty;
        var slug = OptionalString(design, "slug") ?? Slugify(appName);
        var landingPageId = OptionalString(design, "landingPageId");
        var tokenHours = design.TryGetProperty("tokenLifetimeHours", out var hours)
            && hours.ValueKind == JsonValueKind.Number
            && hours.TryGetInt32(out var value)
            ? value
            : (int?)null;

        if (!design.TryGetProperty("pages", out var pagesElement) || pagesElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("The design must have a pages list.");
        }

        var cssPages = new List<CssConverterTypes.StudioPage>();
        var csharpPages = new List<CSharpConverterTypes.StudioPageDesign>();
        var tsComponents = new List<(string, TsConverterTypes.TsComponentInput)>();
        string? landingPageName = null;

        foreach (var pageElement in pagesElement.EnumerateArray())
        {
            var pageName = RequiredString(pageElement, "name", "Every page must have a name.");
            var pageId = OptionalString(pageElement, "id") ?? string.Empty;
            var isLanding = pageElement.TryGetProperty("isLandingPage", out var landing)
                && landing.ValueKind == JsonValueKind.True;
            if (isLanding)
            {
                landingPageName = pageName;
            }

            var layoutText = OptionalString(pageElement, "layout") ?? "desktop";
            var cssLayout = ParseCssLayout(layoutText, pageName);
            var csharpLayout = ParseCSharpLayout(layoutText, pageName);
            var width = IntOr(pageElement, "width", 1280);
            var height = IntOr(pageElement, "height", 800);

            // Page code, VB6 form style: the page's own events
            // (OnLoad, OnActivate, OnUnload, OnClick) and its
            // (General)/(Declarations) section — module-level Dim/Const
            // lines, shared by the page's handlers. Anything else in
            // the events map is not a page event and is not carried.
            var pageEvents = new Dictionary<CSharpConverterTypes.StudioPageEventKind, string>();
            foreach (var (eventName, code) in ReadStringMap(pageElement, "events"))
            {
                if (Enum.TryParse<CSharpConverterTypes.StudioPageEventKind>(eventName, ignoreCase: true, out var kind))
                {
                    pageEvents[kind] = code;
                }
            }

            var declarations = OptionalString(pageElement, "declarations");

            var cssComponents = new List<CssConverterTypes.StudioComponent>();
            var csharpComponents = new List<CSharpConverterTypes.StudioComponentDesign>();
            foreach (var componentElement in EnumerateArray(pageElement, "components"))
            {
                var componentName = RequiredString(componentElement, "name", $"A component on page '{pageName}' must have a name.");
                var componentId = OptionalString(componentElement, "id") ?? string.Empty;
                var typeText = RequiredString(componentElement, "type", $"Component '{componentName}' must have a type.");
                var parentId = OptionalString(componentElement, "parentId");
                var x = IntOr(componentElement, "x", 0);
                var y = IntOr(componentElement, "y", 0);
                var compWidth = IntOr(componentElement, "width", 200);
                var compHeight = IntOr(componentElement, "height", 40);
                var style = ReadStyle(componentElement);
                var props = ReadProps(componentElement);
                var bindings = ReadStringMap(componentElement, "bindings");
                var events = ReadStringMap(componentElement, "events");

                cssComponents.Add(new CssConverterTypes.StudioComponent(
                    componentId, typeText, parentId, componentName, x, y, compWidth, compHeight,
                    new CssConverterTypes.StudioStyle(
                        style.BackgroundColor, style.BorderColor, style.BorderWidth, style.BorderRadius,
                        style.Shadow, style.Color, style.FontSize, style.FontWeight, style.Padding, style.TextAlign),
                    PropsAsStrings(props), bindings, events));

                var csharpEvents = new Dictionary<CSharpConverterTypes.StudioEventKind, string>();
                foreach (var (eventName, code) in events)
                {
                    if (Enum.TryParse<CSharpConverterTypes.StudioEventKind>(eventName, ignoreCase: true, out var kind))
                    {
                        csharpEvents[kind] = code;
                    }
                }

                csharpComponents.Add(new CSharpConverterTypes.StudioComponentDesign(
                    componentId, ParseComponentKind(typeText, componentName), parentId, componentName,
                    x, y, compWidth, compHeight,
                    new CSharpConverterTypes.StudioComponentStyle(
                        style.BackgroundColor ?? "transparent",
                        style.BorderColor ?? "transparent",
                        style.BorderWidth ?? 0,
                        style.BorderRadius ?? 0,
                        style.Shadow ?? "none",
                        style.Color ?? "#111111",
                        style.FontSize ?? 14,
                        style.FontWeight ?? "400",
                        style.Padding ?? 8,
                        style.TextAlign ?? "left"),
                    props, bindings, csharpEvents));

                tsComponents.Add((pageName, new TsConverterTypes.TsComponentInput(
                    typeText, componentName, PropsAsStrings(props), bindings, events)));
            }

            cssPages.Add(new CssConverterTypes.StudioPage(pageId, pageName, isLanding, cssLayout, width, height, cssComponents));
            csharpPages.Add(new CSharpConverterTypes.StudioPageDesign(pageId, pageName, isLanding, csharpLayout, width, height, csharpComponents, pageEvents, declarations));
        }

        if (cssPages.Count == 0)
        {
            throw new InvalidOperationException("The design has no pages. Add a page in App Studio first.");
        }

        landingPageName ??= cssPages[0].Name;
        if (landingPageId is not null && cssPages.All(p => p.Id != landingPageId))
        {
            // The design's landing page id does not match any page; the
            // C# converter reports this as a diagnostic, so publish
            // still fails cleanly instead of publishing the wrong page.
        }

        var cssApp = new CssConverterTypes.StudioApp(appId, appName, slug, landingPageId, tokenHours, cssPages);
        var csharpApp = new CSharpConverterTypes.StudioAppDesign(appId, appName, slug, landingPageId, tokenHours, csharpPages);
        return new ParsedDesign(cssApp, csharpApp, tsComponents, landingPageName);
    }

    private sealed record RawStyle(
        string? BackgroundColor, string? BorderColor, int? BorderWidth, int? BorderRadius,
        string? Shadow, string? Color, int? FontSize, string? FontWeight, int? Padding, string? TextAlign);

    private static RawStyle ReadStyle(JsonElement component)
    {
        if (!component.TryGetProperty("style", out var style) || style.ValueKind != JsonValueKind.Object)
        {
            return new RawStyle(null, null, null, null, null, null, null, null, null, null);
        }

        return new RawStyle(
            StringOr(style, "backgroundColor"),
            StringOr(style, "borderColor"),
            IntOrNull(style, "borderWidth"),
            IntOrNull(style, "borderRadius"),
            StringOr(style, "shadow"),
            StringOr(style, "color"),
            IntOrNull(style, "fontSize"),
            StringOr(style, "fontWeight"),
            IntOrNull(style, "padding"),
            StringOr(style, "textAlign"));
    }

    private static IReadOnlyDictionary<string, object?> ReadProps(JsonElement component)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (!component.TryGetProperty("props", out var props) || props.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var property in props.EnumerateObject())
        {
            result[property.Name] = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Number when property.Value.TryGetInt32(out var i) => i,
                JsonValueKind.Number when property.Value.TryGetDouble(out var d) => d,
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => property.Value.GetRawText(),
            };
        }

        return result;
    }

    private static IReadOnlyDictionary<string, string> PropsAsStrings(IReadOnlyDictionary<string, object?> props)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in props)
        {
            result[key] = value switch
            {
                null => string.Empty,
                string text => text,
                bool flag => flag ? "true" : "false",
                _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            };
        }

        return result;
    }

    private static IReadOnlyDictionary<string, string> ReadStringMap(JsonElement element, string property)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!element.TryGetProperty(property, out var map) || map.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var item in map.EnumerateObject())
        {
            if (item.Value.ValueKind == JsonValueKind.String)
            {
                result[item.Name] = item.Value.GetString()!;
            }
        }

        return result;
    }

    private static IEnumerable<JsonElement> EnumerateArray(JsonElement element, string property)
    {
        if (element.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                yield return item;
            }
        }
    }

    private static CssConverterTypes.StudioLayout? ParseCssLayout(string layout, string pageName) =>
        layout.ToLowerInvariant() switch
        {
            "mobile" => CssConverterTypes.StudioLayout.Mobile,
            "desktop" => CssConverterTypes.StudioLayout.Desktop,
            "tablet" => CssConverterTypes.StudioLayout.Tablet,
            "custom" => CssConverterTypes.StudioLayout.Custom,
            "" => null,
            _ => throw new InvalidOperationException($"Page '{pageName}' has an unknown layout '{layout}'."),
        };

    private static CSharpConverterTypes.StudioLayoutKind ParseCSharpLayout(string layout, string pageName) =>
        layout.ToLowerInvariant() switch
        {
            "mobile" => CSharpConverterTypes.StudioLayoutKind.Mobile,
            "desktop" => CSharpConverterTypes.StudioLayoutKind.Desktop,
            "tablet" => CSharpConverterTypes.StudioLayoutKind.Tablet,
            "custom" => CSharpConverterTypes.StudioLayoutKind.Custom,
            "" => CSharpConverterTypes.StudioLayoutKind.Desktop,
            _ => throw new InvalidOperationException($"Page '{pageName}' has an unknown layout '{layout}'."),
        };

    private static CSharpConverterTypes.StudioComponentKind ParseComponentKind(string type, string componentName) =>
        type.ToLowerInvariant() switch
        {
            "button" => CSharpConverterTypes.StudioComponentKind.Button,
            "text" => CSharpConverterTypes.StudioComponentKind.Text,
            "input" => CSharpConverterTypes.StudioComponentKind.Input,
            "list" => CSharpConverterTypes.StudioComponentKind.List,
            "table" => CSharpConverterTypes.StudioComponentKind.Table,
            "image" => CSharpConverterTypes.StudioComponentKind.Image,
            "menubar" => CSharpConverterTypes.StudioComponentKind.Menubar,
            "menuitem" => CSharpConverterTypes.StudioComponentKind.Menuitem,
            "container" => CSharpConverterTypes.StudioComponentKind.Container,
            _ => throw new InvalidOperationException($"Component '{componentName}' has an unknown type '{type}'."),
        };

    private static string RequiredString(JsonElement element, string property, string error)
    {
        if (element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString()))
        {
            return value.GetString()!;
        }

        throw new InvalidOperationException(error);
    }

    private static string? OptionalString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? StringOr(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int IntOr(JsonElement element, string property, int fallback) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var result)
            ? result
            : fallback;

    private static int? IntOrNull(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var result)
            ? result
            : null;

    private static string Slugify(string name)
    {
        var slug = new System.Text.StringBuilder();
        foreach (var ch in name.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                slug.Append(ch);
            }
            else if (slug.Length > 0 && slug[^1] != '-')
            {
                slug.Append('-');
            }
        }

        var result = slug.ToString().Trim('-');
        return result.Length == 0 ? "app" : result;
    }
}
