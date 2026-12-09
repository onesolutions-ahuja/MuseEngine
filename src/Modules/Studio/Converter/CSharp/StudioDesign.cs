namespace Platform.Modules.Studio.Converter.CSharp;

// ---------------------------------------------------------------------------
// C# mirror of the frozen shared contract
// (client/src/studio/design-model.ts, version 1.0.0).
// The TypeScript file is the contract; this mirror only carries the same
// shapes into C# so the converters can work on them. If the contract
// changes, change this file to match — and list the change in MERGE-NOTES.md.
// ---------------------------------------------------------------------------

/// <summary>The four page layouts. Custom uses the page's own width/height.</summary>
public enum StudioLayoutKind
{
    Mobile,
    Desktop,
    Tablet,
    Custom,
}

/// <summary>Component types in the library. Menubar is a user-made component.</summary>
public enum StudioComponentKind
{
    Button,
    Text,
    Input,
    List,
    Table,
    Image,
    Menubar,
    Menuitem,
    Container,
}

/// <summary>Events a component can handle. Value is VB6-style user code.</summary>
public enum StudioEventKind
{
    OnClick,
    OnLoad,
    OnChange,
    OnSubmit,
    OnFocus,
    OnBlur,
}

/// <summary>Every visual property, written out in full. No shortcuts.</summary>
public sealed record StudioComponentStyle(
    string BackgroundColor,
    string BorderColor,
    int BorderWidth,
    int BorderRadius,
    string Shadow,
    string Color,
    int FontSize,
    string FontWeight,
    int Padding,
    string TextAlign)
{
    /// <summary>Defaults a human would write when a property is not set.</summary>
    public static StudioComponentStyle Default => new(
        BackgroundColor: "transparent",
        BorderColor: "transparent",
        BorderWidth: 0,
        BorderRadius: 0,
        Shadow: "none",
        Color: "#111111",
        FontSize: 14,
        FontWeight: "400",
        Padding: 8,
        TextAlign: "left");
}

/// <summary>
/// One component on a page. Flat list; nesting is by ParentId.
/// Bindings: prop name -> @ path, for example { text: "@sale.item.categoryname" }.
/// Props: plain values, for example { label: "Pay", targetPage: "Checkout" }.
/// For an image, Props["src"] is an assets-library URL or an @ field such
/// as @user.photo — never a file saved in the app folder.
/// Events: event name -> VB6-style code for that event.
/// </summary>
public sealed record StudioComponentDesign(
    string Id,
    StudioComponentKind Type,
    string? ParentId,
    string Name,
    int X,
    int Y,
    int Width,
    int Height,
    StudioComponentStyle Style,
    IReadOnlyDictionary<string, object?> Props,
    IReadOnlyDictionary<string, string> Bindings,
    IReadOnlyDictionary<StudioEventKind, string> Events);

/// <summary>One page of an app. Exactly one page per app is the landing page.</summary>
public sealed record StudioPageDesign(
    string Id,
    string Name,
    bool IsLandingPage,
    StudioLayoutKind Layout,
    int Width,
    int Height,
    IReadOnlyList<StudioComponentDesign> Components);

/// <summary>
/// One app design: the whole App Studio document.
/// TokenLifetimeHours is the per-app token lifetime in hours.
/// Null means the main platform token (4 hours).
/// </summary>
public sealed record StudioAppDesign(
    string Id,
    string Name,
    string Slug,
    string? LandingPageId,
    int? TokenLifetimeHours,
    IReadOnlyList<StudioPageDesign> Pages);

/// <summary>One file the converter emits, by relative path in the app folder.</summary>
public sealed record GeneratedFile(string RelativePath, string Content);

/// <summary>
/// A problem found while converting. Every kind blocks Publish
/// (Save never blocks, but that is the Studio backend's job).
/// Kind is broken-link, incomplete-formula or error, matching the contract.
/// </summary>
public sealed record CSharpDiagnostic(string Code, string Message, string? PageName, string? ComponentName, string Kind);

/// <summary>Result of converting one app design to C#.</summary>
public sealed record CSharpConversionResult(
    bool Success,
    IReadOnlyList<GeneratedFile> Files,
    IReadOnlyList<CSharpDiagnostic> Diagnostics);
