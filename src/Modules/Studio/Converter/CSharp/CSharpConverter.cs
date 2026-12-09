using System.Globalization;
using System.Text;

namespace Platform.Modules.Studio.Converter.CSharp;

/// <summary>
/// The C# converter (Module 3 App Studio). Takes a StudioApp design and
/// emits C# code-behind the way a developer would write it by hand:
/// one file per page, one file per component — never one heavy file.
/// Each property is written out in full (X, Y, background colour, border
/// colour, shadow, and all the rest); a property that is not set gets the
/// default a human would write, for example transparent for no border colour.
/// Event code is VB6-style user code; it is translated by the caller-supplied
/// translator (the VB6 code compiler) into one C# method per event, placed
/// inside that component's file. The converter itself does no I/O and never
/// invents a helper library.
/// </summary>
public sealed class CSharpConverter
{
    /// <summary>
    /// Translates one event's VB6-style code into one C# method.
    /// Returns the method text and no error on success, or no method text
    /// and an error message when the code cannot be compiled.
    /// The Publish Worker wires this to VbCodeCompiler.CompileEventHandler.
    /// </summary>
    public delegate (string? CSharp, string? Error) TranslateEventCode(string vbCode, string methodName);

    /// <summary>
    /// Translates one page event's code, knowing the page's
    /// (General)/(Declarations) variables. Same shape as
    /// <see cref="TranslateEventCode"/>, plus the declarations text.
    /// </summary>
    public delegate (string? CSharp, string? Error) TranslatePageEventCode(string declarations, string vbCode, string methodName);

    private readonly List<CSharpDiagnostic> _diagnostics = new();
    private readonly HashSet<string> _usedPageClasses = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _usedComponentClasses = new(StringComparer.OrdinalIgnoreCase);

    public CSharpConversionResult Convert(
        StudioAppDesign app,
        TranslateEventCode translateEventCode,
        TranslatePageEventCode? translatePageEventCode = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(translateEventCode);

        _diagnostics.Clear();
        _usedPageClasses.Clear();
        _usedComponentClasses.Clear();
        _pendingComponentFiles.Clear();

        var landingPage = FindLandingPage(app);
        var files = new List<GeneratedFile>();

        // One class name per page, worked out once and shared by the app
        // class, the page files and the component files.
        var pageClasses = new Dictionary<string, string>();
        foreach (var page in app.Pages)
        {
            pageClasses[page.Id] = UniqueClassName(ToPascalCase(page.Name) + "Page", _usedPageClasses);
        }

        files.Add(new GeneratedFile("AppConfig.cs", EmitAppConfig(app, landingPage)));
        files.Add(new GeneratedFile($"{ToPascalCase(app.Name)}App.cs", EmitAppClass(app, landingPage, pageClasses)));

        foreach (var page in app.Pages)
        {
            var pageClass = pageClasses[page.Id];
            files.Add(new GeneratedFile($"Pages/{pageClass}.cs", EmitPageClass(app, page, pageClass, translateEventCode, translatePageEventCode)));
        }

        files.AddRange(_pendingComponentFiles);
        _pendingComponentFiles.Clear();

        return new CSharpConversionResult(_diagnostics.Count == 0, files, _diagnostics.ToList());
    }

    private StudioPageDesign? FindLandingPage(StudioAppDesign app)
    {
        var landingPages = app.Pages.Where(p => p.IsLandingPage).ToList();
        if (landingPages.Count == 0)
        {
            _diagnostics.Add(new CSharpDiagnostic(
                "LANDING_PAGE_MISSING",
                "No page is marked as the landing page. Mark one page as the landing page in App Studio.",
                null, null, "error"));
            return app.Pages.Count > 0 ? app.Pages[0] : null;
        }

        if (landingPages.Count > 1)
        {
            _diagnostics.Add(new CSharpDiagnostic(
                "LANDING_PAGE_MISSING",
                $"Pages '{string.Join("', '", landingPages.Select(p => p.Name))}' are all marked as the landing page. Only one page can be the landing page.",
                null, null, "error"));
        }

        if (app.LandingPageId is not null && app.Pages.All(p => p.Id != app.LandingPageId))
        {
            _diagnostics.Add(new CSharpDiagnostic(
                "LANDING_PAGE_MISSING",
                "The app's landing page id does not match any page.",
                null, null, "error"));
        }

        return landingPages[0];
    }

    // ------------------------------------------------------------------
    // App files
    // ------------------------------------------------------------------

    private string EmitAppConfig(StudioAppDesign app, StudioPageDesign? landingPage)
    {
        var output = new StringBuilder();
        output.AppendLine("// ---------------------------------------------------------------------------");
        output.AppendLine("// Generated from the App Studio design by the Module 3 C# converter.");
        output.AppendLine("// App settings: the landing page, and the per-app token lifetime.");
        output.AppendLine("// ---------------------------------------------------------------------------");
        output.AppendLine("namespace GeneratedApp;");
        output.AppendLine();
        output.AppendLine($"public static class {ToPascalCase(app.Name)}AppConfig");
        output.AppendLine("{");
        output.AppendLine($"    public const string AppName = {Quote(app.Name)};");
        output.AppendLine($"    public const string Slug = {Quote(app.Slug)};");
        output.AppendLine($"    public const string LandingPage = {Quote(landingPage?.Name ?? string.Empty)};");
        output.AppendLine();
        output.AppendLine("    /// <summary>");
        output.AppendLine("    /// Per-app token lifetime in hours. Null means the main platform");
        output.AppendLine("    /// token (4 hours) is used for this app.");
        output.AppendLine("    /// </summary>");
        output.AppendLine(app.TokenLifetimeHours is null
            ? "    public static readonly int? TokenLifetimeHours = null;"
            : $"    public static readonly int? TokenLifetimeHours = {app.TokenLifetimeHours.Value};");
        output.AppendLine("}");
        return output.ToString();
    }

    private string EmitAppClass(StudioAppDesign app, StudioPageDesign? landingPage, Dictionary<string, string> pageClasses)
    {
        var output = new StringBuilder();
        output.AppendLine("// ---------------------------------------------------------------------------");
        output.AppendLine("// Generated from the App Studio design by the Module 3 C# converter.");
        output.AppendLine("// One property per page, so the app reads like a hand-written app.");
        output.AppendLine("// ---------------------------------------------------------------------------");
        output.AppendLine("using GeneratedApp.Pages;");
        output.AppendLine();
        output.AppendLine("namespace GeneratedApp;");
        output.AppendLine();
        var appClass = ToPascalCase(app.Name) + "App";
        output.AppendLine($"public sealed class {appClass}");
        output.AppendLine("{");
        output.AppendLine($"    public string Name => {Quote(app.Name)};");
        output.AppendLine($"    public string Slug => {Quote(app.Slug)};");
        output.AppendLine($"    public string LandingPageName => {Quote(landingPage?.Name ?? string.Empty)};");
        output.AppendLine();

        var pageProperties = new Dictionary<string, string>();
        foreach (var page in app.Pages)
        {
            var pageClass = pageClasses[page.Id];
            var propertyName = ToPascalCase(page.Name);
            var uniqueProperty = propertyName;
            var suffix = 2;
            while (pageProperties.Values.Contains(uniqueProperty, StringComparer.OrdinalIgnoreCase))
            {
                uniqueProperty = propertyName + suffix;
                suffix++;
            }

            pageProperties[page.Id] = uniqueProperty;
            output.AppendLine($"    public {pageClass} {uniqueProperty} {{ get; }} = new();");
        }

        if (landingPage is not null)
        {
            output.AppendLine();
            output.AppendLine($"    public {pageClasses[landingPage.Id]} LandingPage => {pageProperties[landingPage.Id]};");
        }

        output.AppendLine("}");
        return output.ToString();
    }

    // ------------------------------------------------------------------
    // Page files: one file per page.
    // ------------------------------------------------------------------

    private string EmitPageClass(
        StudioAppDesign app,
        StudioPageDesign page,
        string pageClass,
        TranslateEventCode translateEventCode,
        TranslatePageEventCode? translatePageEventCode = null)
    {
        var output = new StringBuilder();
        output.AppendLine("// ---------------------------------------------------------------------------");
        output.AppendLine($"// Generated from the App Studio design by the Module 3 C# converter.");
        output.AppendLine($"// Page '{page.Name}' ({page.Layout} layout).");
        output.AppendLine("// ---------------------------------------------------------------------------");
        output.AppendLine("using System.Collections.Generic;");
        output.AppendLine("using System.Globalization;");
        output.AppendLine("using GeneratedApp.Components;");
        output.AppendLine();
        output.AppendLine("namespace GeneratedApp.Pages;");
        output.AppendLine();
        output.AppendLine($"public sealed class {pageClass}");
        output.AppendLine("{");
        output.AppendLine($"    public string Name => {Quote(page.Name)};");
        output.AppendLine($"    public string Layout => {Quote(page.Layout.ToString().ToLowerInvariant())};");
        output.AppendLine($"    public int Width => {page.Width};");
        output.AppendLine($"    public int Height => {page.Height};");
        output.AppendLine($"    public bool IsLandingPage => {(page.IsLandingPage ? "true" : "false")};");
        output.AppendLine();
        output.AppendLine("    /// <summary>Data bindings, by @ path. App Runner fills this in.</summary>");
        output.AppendLine("    public IReadOnlyDictionary<string, object?> Data { get; set; } = new Dictionary<string, object?>();");
        output.AppendLine();
        output.AppendLine("    /// <summary>The page the last event asked to go to, if any.</summary>");
        output.AppendLine("    public string? RequestedPage { get; private set; }");
        output.AppendLine();
        output.AppendLine("    /// <summary>Go to another page of this app.</summary>");
        output.AppendLine("    public void NavigateTo(string pageName)");
        output.AppendLine("    {");
        output.AppendLine("        RequestedPage = pageName;");
        output.AppendLine("    }");
        output.AppendLine();

        var componentClasses = new Dictionary<string, string>();
        var componentProperties = new Dictionary<string, string>();
        foreach (var component in page.Components)
        {
            var componentClass = UniqueClassName(ToPascalCase(component.Name) + "Component", _usedComponentClasses);
            componentClasses[component.Id] = componentClass;
            var propertyName = ToPascalCase(component.Name);
            var uniqueProperty = propertyName;
            var suffix = 2;
            while (componentProperties.Values.Contains(uniqueProperty, StringComparer.OrdinalIgnoreCase))
            {
                uniqueProperty = propertyName + suffix;
                suffix++;
            }

            componentProperties[component.Id] = uniqueProperty;
            output.AppendLine($"    public {componentClass} {uniqueProperty} {{ get; }} = new();");
        }

        if (page.Components.Count > 0)
        {
            output.AppendLine();
            output.AppendLine($"    public {pageClass}()");
            output.AppendLine("    {");
            foreach (var component in page.Components)
            {
                output.AppendLine($"        {componentProperties[component.Id]}.Page = this;");
            }

            output.AppendLine("    }");
        }

        // Page declarations — the (General)/(Declarations) section:
        // module-level Dim/Const lines, one private field each. A line
        // that cannot be converted is never dropped silently: it is
        // written as a comment and reported, so Publish blocks.
        if (!string.IsNullOrWhiteSpace(page.Declarations))
        {
            output.AppendLine();
            output.AppendLine("    // Page declarations — shared by this page's handlers.");
            foreach (var rawLine in page.Declarations.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                if (VbDeclarationTranslator.IsBlankOrComment(line))
                {
                    continue;
                }

                if (VbDeclarationTranslator.TryTranslateToCSharp(line, out var field, out var error))
                {
                    output.AppendLine($"    {field}");
                }
                else
                {
                    output.AppendLine($"    // Could not convert this declaration: {line.Trim()}");
                    _diagnostics.Add(new CSharpDiagnostic(
                        "CODE_ERROR",
                        $"The declaration '{line.Trim()}' on page '{page.Name}' could not be converted: {error ?? "unknown error"}.",
                        page.Name, null, "error"));
                }
            }
        }

        // Page events: one C# method per event, translated from the
        // VB6-style code, the same way component events are translated.
        var pageMethods = new List<string>();
        var pageNeedsShowMessage = false;
        foreach (var eventKind in new[] { StudioPageEventKind.OnLoad, StudioPageEventKind.OnActivate, StudioPageEventKind.OnUnload, StudioPageEventKind.OnClick })
        {
            if (page.Events is null || !page.Events.TryGetValue(eventKind, out var vbCode) || string.IsNullOrWhiteSpace(vbCode))
            {
                continue;
            }

            var methodName = eventKind.ToString();
            // Page events know the page's declarations: a handler may
            // use a Dim from (General) without declaring it again.
            // When no page-event translator was wired in (old callers),
            // fall back to the plain translator.
            var (csharp, error) = translatePageEventCode is not null
                ? translatePageEventCode(page.Declarations ?? string.Empty, vbCode, methodName)
                : translateEventCode(vbCode, methodName);
            if (csharp is null)
            {
                _diagnostics.Add(new CSharpDiagnostic(
                    "CODE_ERROR",
                    $"The {methodName} code on page '{page.Name}' could not be compiled: {error ?? "unknown error"}.",
                    page.Name, null, "error"));
                continue;
            }

            if (csharp.Contains("ShowMessage(", StringComparison.Ordinal))
            {
                pageNeedsShowMessage = true;
            }

            pageMethods.Add(csharp);
        }

        if (pageMethods.Count > 0)
        {
            output.AppendLine();
            foreach (var method in pageMethods)
            {
                output.Append(Indent(method, 1));
                output.AppendLine();
            }
        }

        // Same as component classes: a page event that uses MsgBox
        // needs the ShowMessage stub, or the generated C# will not
        // compile.
        if (pageNeedsShowMessage)
        {
            output.AppendLine("    /// <summary>Shows a message in the browser. App Runner provides this.</summary>");
            output.AppendLine("    private static void ShowMessage(string message) =>");
            output.AppendLine("        throw new NotImplementedException(\"ShowMessage is provided by App Runner.\");");
            output.AppendLine();
        }

        output.AppendLine("}");

        // One file per component, after the page file.
        foreach (var component in page.Components)
        {
            var componentClass = componentClasses[component.Id];
            var file = new GeneratedFile(
                $"Components/{componentClass}.cs",
                EmitComponentClass(app, page, pageClass, component, componentClass, translateEventCode));
            _pendingComponentFiles.Add(file);
        }

        return output.ToString();
    }

    private readonly List<GeneratedFile> _pendingComponentFiles = new();

    // ------------------------------------------------------------------
    // Component files: one file per component.
    // ------------------------------------------------------------------

    private string EmitComponentClass(
        StudioAppDesign app,
        StudioPageDesign page,
        string pageClass,
        StudioComponentDesign component,
        string componentClass,
        TranslateEventCode translateEventCode)
    {
        var output = new StringBuilder();
        output.AppendLine("// ---------------------------------------------------------------------------");
        output.AppendLine($"// Generated from the App Studio design by the Module 3 C# converter.");
        output.AppendLine($"// Component '{component.Name}' ({component.Type}) on page '{page.Name}'.");
        output.AppendLine("// ---------------------------------------------------------------------------");
        output.AppendLine("using System;");
        output.AppendLine("using System.Globalization;");
        output.AppendLine("using GeneratedApp.Pages;");
        output.AppendLine();
        output.AppendLine("namespace GeneratedApp.Components;");
        output.AppendLine();
        output.AppendLine($"public sealed class {componentClass}");
        output.AppendLine("{");
        output.AppendLine("    /// <summary>The page this component sits on. Set by the page.</summary>");
        output.AppendLine($"    public {pageClass} Page {{ get; set; }} = null!;");
        output.AppendLine();
        output.AppendLine($"    public string Name => {Quote(component.Name)};");
        output.AppendLine($"    public string Type => {Quote(component.Type.ToString().ToLowerInvariant())};");
        output.AppendLine($"    public int X {{ get; }} = {component.X};");
        output.AppendLine($"    public int Y {{ get; }} = {component.Y};");
        output.AppendLine($"    public int Width {{ get; }} = {component.Width};");
        output.AppendLine($"    public int Height {{ get; }} = {component.Height};");
        output.AppendLine();

        var style = component.Style;
        output.AppendLine("    // Style, written out in full — no shortcuts.");
        output.AppendLine($"    public string BackgroundColor {{ get; }} = {Quote(style.BackgroundColor)};");
        output.AppendLine($"    public string BorderColor {{ get; }} = {Quote(style.BorderColor)};");
        output.AppendLine($"    public int BorderWidth {{ get; }} = {style.BorderWidth};");
        output.AppendLine($"    public int BorderRadius {{ get; }} = {style.BorderRadius};");
        output.AppendLine($"    public string Shadow {{ get; }} = {Quote(style.Shadow)};");
        output.AppendLine($"    public string Color {{ get; }} = {Quote(style.Color)};");
        output.AppendLine($"    public int FontSize {{ get; }} = {style.FontSize};");
        output.AppendLine($"    public string FontWeight {{ get; }} = {Quote(style.FontWeight)};");
        output.AppendLine($"    public int Padding {{ get; }} = {style.Padding};");
        output.AppendLine($"    public string TextAlign {{ get; }} = {Quote(style.TextAlign)};");
        output.AppendLine();

        // Props, with bindings winning over a plain prop of the same name:
        // live data beats a fixed value, the way a developer would write it.
        var emittedProps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, binding) in component.Bindings)
        {
            CheckBinding(binding, page, component);
            var propertyName = ToPascalCase(key);
            if (!emittedProps.Add(propertyName))
            {
                continue;
            }

            output.AppendLine($"    /// <summary>Bound to {binding}.</summary>");
            output.AppendLine($"    public object? {propertyName} => Page.Data[{Quote(binding)}];");
        }

        foreach (var (key, value) in component.Props)
        {
            var propertyName = ToPascalCase(key);
            if (emittedProps.Contains(propertyName))
            {
                continue;
            }

            emittedProps.Add(propertyName);
            CheckLink(key, value, app, page, component);
            if (!TryEmitProp(output, propertyName, value))
            {
                _diagnostics.Add(new CSharpDiagnostic(
                    "UNSUPPORTED_PROP",
                    $"Property '{key}' on component '{component.Name}' holds a value the converter cannot write as C#.",
                    page.Name, component.Name, "error"));
            }
        }

        // Events: one C# method per event, translated from the VB6-style code.
        var needsShowMessage = false;
        var methods = new List<string>();
        foreach (var (eventKind, vbCode) in component.Events)
        {
            if (string.IsNullOrWhiteSpace(vbCode))
            {
                continue;
            }

            var methodName = eventKind.ToString();
            var (csharp, error) = translateEventCode(vbCode, methodName);
            if (csharp is null)
            {
                _diagnostics.Add(new CSharpDiagnostic(
                    "CODE_ERROR",
                    $"The {methodName} code on component '{component.Name}' could not be compiled: {error ?? "unknown error"}.",
                    page.Name, component.Name, "error"));
                continue;
            }

            if (csharp.Contains("ShowMessage(", StringComparison.Ordinal))
            {
                needsShowMessage = true;
            }

            methods.Add(csharp);
        }

        if (methods.Count > 0)
        {
            output.AppendLine();
            foreach (var method in methods)
            {
                output.Append(Indent(method, 1));
                output.AppendLine();
            }
        }

        if (needsShowMessage)
        {
            output.AppendLine("    /// <summary>Shows a message in the browser. App Runner provides this.</summary>");
            output.AppendLine("    private static void ShowMessage(string message) =>");
            output.AppendLine("        throw new NotImplementedException(\"ShowMessage is provided by App Runner.\");");
            output.AppendLine();
        }

        // Images never live in the app folder: src is an assets-library URL
        // or an @ field, so nothing is copied here. Say so on the file.
        if (component.Type == StudioComponentKind.Image)
        {
            output.AppendLine("    // Image source is an assets-library URL or an @ field (see Src).");
            output.AppendLine("    // Images are never saved in the app folder.");
        }

        output.AppendLine("}");
        return output.ToString();
    }

    // ------------------------------------------------------------------
    // Checks
    // ------------------------------------------------------------------

    private void CheckBinding(string binding, StudioPageDesign page, StudioComponentDesign component)
    {
        if (IsBinding(binding))
        {
            return;
        }

        _diagnostics.Add(new CSharpDiagnostic(
            "INCOMPLETE_FORMULA",
            $"The binding '{binding}' on component '{component.Name}' is not a complete @ path, for example @sale.item.categoryname.",
            page.Name, component.Name, "incomplete-formula"));
    }

    private void CheckLink(string key, object? value, StudioAppDesign app, StudioPageDesign page, StudioComponentDesign component)
    {
        if (!key.Equals("targetPage", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var target = value as string;
        if (target is null || app.Pages.Any(p => p.Name.Equals(target, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        _diagnostics.Add(new CSharpDiagnostic(
            "BROKEN_LINK",
            $"Component '{component.Name}' links to page '{target}', which does not exist in this app.",
            page.Name, component.Name, "broken-link"));
    }

    private static bool IsBinding(string value)
    {
        if (!value.StartsWith("@", StringComparison.Ordinal) || value.Length <= 1 || value.Contains(' '))
        {
            return false;
        }

        return value[1..].Split('.').All(segment =>
            segment.Length > 0 &&
            (char.IsLetter(segment[0]) || segment[0] == '_') &&
            segment.All(c => char.IsLetterOrDigit(c) || c == '_'));
    }

    private static bool TryEmitProp(StringBuilder output, string propertyName, object? value)
    {
        switch (value)
        {
            case string text:
                output.AppendLine($"    public string {propertyName} {{ get; }} = {Quote(text)};");
                return true;
            case bool flag:
                output.AppendLine($"    public bool {propertyName} {{ get; }} = {(flag ? "true" : "false")};");
                return true;
            case int number:
                output.AppendLine($"    public int {propertyName} {{ get; }} = {number.ToString(CultureInfo.InvariantCulture)};");
                return true;
            case long number:
                output.AppendLine($"    public long {propertyName} {{ get; }} = {number.ToString(CultureInfo.InvariantCulture)};");
                return true;
            case double number:
                output.AppendLine($"    public double {propertyName} {{ get; }} = {number.ToString(CultureInfo.InvariantCulture)};");
                return true;
            case decimal number:
                output.AppendLine($"    public decimal {propertyName} {{ get; }} = {number.ToString(CultureInfo.InvariantCulture)}m;");
                return true;
            case null:
                output.AppendLine($"    public object? {propertyName} {{ get; }} = null;");
                return true;
            default:
                return false;
        }
    }

    // ------------------------------------------------------------------
    // Names and text
    // ------------------------------------------------------------------

    private static string UniqueClassName(string wanted, HashSet<string> used)
    {
        var name = wanted;
        var suffix = 2;
        while (!used.Add(name))
        {
            name = wanted + suffix;
            suffix++;
        }

        return name;
    }

    /// <summary>Turns a design name into a PascalCase C# name: "pay button" -> "PayButton".</summary>
    internal static string ToPascalCase(string name)
    {
        var parts = name.Split(new[] { ' ', '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries);
        var builder = new StringBuilder();
        foreach (var part in parts)
        {
            var cleaned = new string(part.Where(char.IsLetterOrDigit).ToArray());
            if (cleaned.Length == 0)
            {
                continue;
            }

            builder.Append(char.ToUpperInvariant(cleaned[0]));
            if (cleaned.Length > 1)
            {
                builder.Append(cleaned[1..]);
            }
        }

        var result = builder.ToString();
        if (result.Length == 0)
        {
            return "Unnamed";
        }

        if (char.IsDigit(result[0]))
        {
            result = "_" + result;
        }

        return result;
    }

    private static string Quote(string value)
    {
        var escaped = value.Replace("\\", "\\\\").Replace("\"", "\\\"");
        return $"\"{escaped}\"";
    }

    private static string Indent(string text, int levels)
    {
        var prefix = new string(' ', levels * 4);
        var lines = text.Split('\n');
        var builder = new StringBuilder();
        foreach (var line in lines)
        {
            var trimmed = line.TrimEnd('\r');
            builder.AppendLine(trimmed.Length == 0 ? string.Empty : prefix + trimmed);
        }

        return builder.ToString();
    }
}
