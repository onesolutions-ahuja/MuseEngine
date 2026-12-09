using System.Text;

namespace Platform.Modules.Studio.Converter.Css;

/// <summary>One emitted CSS file: a page's file name and its contents.</summary>
public sealed record CssFile(string FileName, string Contents);

/// <summary>
/// One component's CSS file: the component's own rule, in a file named
/// after the component. ClassName is the leaf class (without the dot),
/// so a React component can use it directly; the rule itself keeps the
/// full descendant selector (`.cmp-container .cmp-pay`), so it still
/// matches when the component is nested inside its parent.
/// </summary>
public sealed record ComponentCssFile(
    string PageName,
    string ComponentId,
    string FileName,
    string Contents,
    string ClassName);

/// <summary>
/// Design-to-CSS converter: turns a StudioApp design into
/// hand-written-looking CSS, one file per page, one class per
/// component. Pure: no I/O, no database, no HTTP, standard library
/// only.
///
/// Rules (from the frozen design-model contract and Vishal's brief):
/// - Every property is written out in full — X, Y (position absolute,
///   left/top), width, height, background colour, border colour/width/
///   radius, shadow, text colour, font size/weight, padding, text
///   alignment. No shorthand that hides a value: border is written as
///   border-width / border-style / border-color, never `border: ...`.
/// - A property that is not set gets the default a human would write
///   (DEFAULT_STYLE in the contract): transparent for no border
///   colour, `box-shadow: none` for no shadow, and so on.
/// - Each page gets the canvas size of its designed layout
///   (mobile 390x844, desktop 1280x800, tablet 820x1180, custom uses
///   the page's own width/height). A page with no designed layout
///   falls back to fit-to-screen: width 100%, height auto.
/// - Nested components (parentId) emit descendant selectors, so a
///   button inside a container reads `.cmp-container .cmp-pay`.
/// </summary>
public sealed class CssConverter
{
    /// <summary>
    /// Converts a whole app design: one <see cref="CssFile"/> per page,
    /// named after the page (e.g. Home.css), in page order.
    /// </summary>
    public IReadOnlyList<CssFile> Convert(StudioApp app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<CssFile>(app.Pages.Count);
        foreach (var page in app.Pages)
        {
            files.Add(ConvertPage(page, app.Name, usedNames));
        }

        return files;
    }

    /// <summary>
    /// Converts a whole app design to one CSS file per component, named
    /// after the component (e.g. Pay.css). The rule is exactly the one
    /// the per-page file writes for that component — same selector,
    /// same properties, same defaults — so the per-page and
    /// per-component files never disagree. Two components with the same
    /// name (on different pages, or twice on one page) get suffixed
    /// file names (Pay-2.css); their classes stay the per-page ones
    /// (`.cmp-pay`, `.cmp-pay-2`), so a same-named component on another
    /// page shares the class — the same rule the per-page files use.
    /// </summary>
    public IReadOnlyList<ComponentCssFile> ConvertComponents(StudioApp app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<ComponentCssFile>();
        foreach (var page in app.Pages)
        {
            var byId = page.Components.ToDictionary(c => c.Id, StringComparer.Ordinal);
            var classNames = AllocateClassNames(page.Components);
            foreach (var component in page.Components)
            {
                var fileName = UniqueComponentFileName(component.Name, usedNames);
                var css = new StringBuilder();
                css.Append("/* ").Append(fileName).Append(" — App Studio design for \"")
                    .Append(app.Name).Append("\", page \"").Append(page.Name).Append("\".").AppendLine();
                css.Append("   One file per component: this component's rule only,")
                    .AppendLine();
                css.Append("   written out in full, no shortcuts. */").AppendLine();
                css.AppendLine();
                WriteComponentRule(css, page, component, byId, classNames);
                files.Add(new ComponentCssFile(
                    page.Name,
                    component.Id,
                    fileName,
                    css.ToString(),
                    classNames[component.Id].TrimStart('.')));
            }
        }

        return files;
    }

    private static string UniqueComponentFileName(string componentName, HashSet<string> usedNames)
    {
        var baseName = Slug(componentName, keepCase: true);
        if (baseName.Length == 0)
        {
            baseName = "Component";
        }

        var fileName = baseName + ".css";
        var count = 1;
        while (!usedNames.Add(fileName))
        {
            count++;
            fileName = baseName + "-" + count + ".css";
        }

        return fileName;
    }

    /// <summary>Converts a single page to its CSS file.</summary>
    public CssFile ConvertPage(StudioPage page, string appName)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentException.ThrowIfNullOrWhiteSpace(appName);

        return ConvertPage(page, appName, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    private static CssFile ConvertPage(
        StudioPage page,
        string appName,
        HashSet<string> usedNames)
    {
        if (string.IsNullOrWhiteSpace(page.Name))
        {
            throw new ArgumentException("A page must have a name: the CSS file is named after it.", nameof(page));
        }

        var fileName = UniqueFileName(page.Name, usedNames);
        var css = new StringBuilder();

        css.Append("/* ").Append(fileName).Append(" — App Studio design for \"")
            .Append(appName).Append("\".").AppendLine();
        css.Append("   One file per page, one class per component. Every property")
            .AppendLine();
        css.Append("   is written out in full, no shortcuts. */").AppendLine();
        css.AppendLine();

        if (page.IsLandingPage)
        {
            css.AppendLine("/* Landing page */");
        }

        WritePageRule(css, page);
        WriteComponentRules(css, page);

        return new CssFile(fileName, css.ToString());
    }

    /// <summary>
    /// The page canvas: position relative so absolutely-positioned
    /// components sit inside it, then the designed layout's size —
    /// or width 100% / height auto when no layout was designed.
    /// </summary>
    private static void WritePageRule(StringBuilder css, StudioPage page)
    {
        css.Append(".page-").Append(Slug(page.Name)).AppendLine(" {");
        css.AppendLine("  position: relative;");
        css.AppendLine("  box-sizing: border-box;");
        css.AppendLine("  margin: 0 auto;");
        css.AppendLine("  background-color: #ffffff;");
        css.AppendLine("  overflow: hidden;");

        if (page.Layout is null)
        {
            css.AppendLine("  width: 100%;");
            css.AppendLine("  height: auto;");
        }
        else if (page.Layout == StudioLayout.Custom)
        {
            css.Append("  width: ").Append(page.Width).AppendLine("px;");
            css.Append("  height: ").Append(page.Height).AppendLine("px;");
        }
        else
        {
            var (width, height) = StudioLayoutSizes.For(page.Layout.Value);
            css.Append("  width: ").Append(width).AppendLine("px;");
            css.Append("  height: ").Append(height).AppendLine("px;");
        }

        css.AppendLine("}");
        css.AppendLine();
    }

    private static void WriteComponentRules(StringBuilder css, StudioPage page)
    {
        var byId = page.Components.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var classNames = AllocateClassNames(page.Components);

        foreach (var component in page.Components)
        {
            WriteComponentRule(css, page, component, byId, classNames);
        }
    }

    /// <summary>One component's rule: its selector, then every property written out in full.</summary>
    private static void WriteComponentRule(
        StringBuilder css,
        StudioPage page,
        StudioComponent component,
        Dictionary<string, StudioComponent> byId,
        Dictionary<string, string> classNames)
    {
        var selector = SelectorFor(component, byId, classNames);
        var style = component.Style.WithDefaults();

        css.Append("/* ").Append(component.Type).Append(": ").Append(component.Name)
            .AppendLine(" */");
        css.Append(selector).AppendLine(" {");
        css.AppendLine("  position: absolute;");
        css.Append("  left: ").Append(component.X).AppendLine("px;");
        css.Append("  top: ").Append(component.Y).AppendLine("px;");
        css.Append("  width: ").Append(component.Width).AppendLine("px;");
        css.Append("  height: ").Append(component.Height).AppendLine("px;");
        css.AppendLine("  box-sizing: border-box;");
        css.Append("  background-color: ").Append(style.BackgroundColor).AppendLine(";");
        css.Append("  border-width: ").Append(style.BorderWidth).AppendLine("px;");
        css.AppendLine("  border-style: solid;");
        css.Append("  border-color: ").Append(style.BorderColor).AppendLine(";");
        css.Append("  border-radius: ").Append(style.BorderRadius).AppendLine("px;");
        css.Append("  box-shadow: ").Append(style.Shadow).AppendLine(";");
        css.Append("  color: ").Append(style.Color).AppendLine(";");
        css.Append("  font-size: ").Append(style.FontSize).AppendLine("px;");
        css.Append("  font-weight: ").Append(style.FontWeight).AppendLine(";");
        css.Append("  padding: ").Append(style.Padding).AppendLine("px;");
        css.Append("  text-align: ").Append(style.TextAlign).AppendLine(";");
        css.AppendLine("}");
        css.AppendLine();
    }

    /// <summary>
    /// One class per component, from its name (`.cmp-pay`), so the CSS
    /// reads like a developer named it. Two components with the same
    /// name on one page get `.cmp-pay`, `.cmp-pay-2`, and so on.
    /// </summary>
    private static Dictionary<string, string> AllocateClassNames(
        IReadOnlyList<StudioComponent> components)
    {
        var used = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var classNames = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var component in components)
        {
            var slug = Slug(component.Name);
            if (slug.Length == 0)
            {
                slug = "component";
            }

            var baseName = "cmp-" + slug;
            if (!used.TryGetValue(baseName, out var count))
            {
                used[baseName] = 1;
                classNames[component.Id] = "." + baseName;
            }
            else
            {
                count++;
                used[baseName] = count;
                classNames[component.Id] = "." + baseName + "-" + count;
            }
        }

        return classNames;
    }

    /// <summary>
    /// The selector for a component: its own class, prefixed by each
    /// ancestor's class for nested components
    /// (`.cmp-container .cmp-pay`). A component whose parent is missing
    /// or whose parent chain loops is treated as top-level rather than
    /// failing the whole page.
    /// </summary>
    private static string SelectorFor(
        StudioComponent component,
        Dictionary<string, StudioComponent> byId,
        Dictionary<string, string> classNames)
    {
        var parts = new List<string> { classNames[component.Id] };
        var seen = new HashSet<string>(StringComparer.Ordinal) { component.Id };
        var parentId = component.ParentId;

        while (parentId is not null
            && byId.TryGetValue(parentId, out var parent)
            && seen.Add(parentId))
        {
            parts.Add(classNames[parent.Id]);
            parentId = parent.ParentId;
        }

        parts.Reverse();
        return string.Join(" ", parts);
    }

    private static string UniqueFileName(string pageName, HashSet<string> usedNames)
    {
        var baseName = Slug(pageName, keepCase: true);
        if (baseName.Length == 0)
        {
            baseName = "Page";
        }

        var fileName = baseName + ".css";
        var count = 1;
        while (!usedNames.Add(fileName))
        {
            count++;
            fileName = baseName + "-" + count + ".css";
        }

        return fileName;
    }

    /// <summary>
    /// Turns a name into a CSS-safe slug: letters and digits kept,
    /// anything else becomes one `-`, leading/trailing `-` trimmed.
    /// </summary>
    private static string Slug(string value, bool keepCase = false)
    {
        var builder = new StringBuilder(value.Length);
        var lastWasDash = true; // trims a leading dash for free
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(keepCase ? ch : char.ToLowerInvariant(ch));
                lastWasDash = false;
            }
            else if (!lastWasDash)
            {
                builder.Append('-');
                lastWasDash = true;
            }
        }

        // Trim a trailing dash.
        while (builder.Length > 0 && builder[^1] == '-')
        {
            builder.Length--;
        }

        return builder.ToString();
    }
}
