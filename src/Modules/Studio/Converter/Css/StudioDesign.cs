namespace Platform.Modules.Studio.Converter.Css;

/// <summary>
/// The four page layouts from the frozen design-model contract
/// (client/src/studio/design-model.ts). `custom` uses the page's own
/// width/height. A null layout on a page means no layout was designed:
/// the page falls back to fit-to-screen (width 100%, height auto).
/// </summary>
public enum StudioLayout
{
    Mobile,
    Desktop,
    Tablet,
    Custom,
}

/// <summary>
/// Canvas size in px for each designed layout (LAYOUT_SIZE in the
/// contract). Custom has no fixed size: it uses the page's own
/// width/height.
/// </summary>
public static class StudioLayoutSizes
{
    public static (int Width, int Height) For(StudioLayout layout) =>
        layout switch
        {
            StudioLayout.Mobile => (390, 844),
            StudioLayout.Desktop => (1280, 800),
            StudioLayout.Tablet => (820, 1180),
            StudioLayout.Custom => throw new ArgumentException(
                "A custom layout has no fixed size: use the page's own width and height.",
                nameof(layout)),
            _ => throw new ArgumentOutOfRangeException(nameof(layout), layout, "Unknown layout."),
        };
}

/// <summary>
/// Every visual property, written out in full. Mirrors ComponentStyle
/// in the contract, except each property is nullable here: null means
/// "not set in the designer", and the converter writes the human
/// default for it (see <see cref="Defaults"/>). The TypeScript side
/// always carries a full style because createEmptyComponent fills the
/// defaults in; the C# side keeps "not set" visible so the converter
/// can prove it applied the defaults.
/// </summary>
public sealed record StudioStyle(
    string? BackgroundColor = null,
    string? BorderColor = null,
    int? BorderWidth = null,
    int? BorderRadius = null,
    string? Shadow = null,
    string? Color = null,
    int? FontSize = null,
    string? FontWeight = null,
    int? Padding = null,
    string? TextAlign = null)
{
    /// <summary>
    /// Defaults a human would write when a property is not set
    /// (DEFAULT_STYLE in the contract).
    /// </summary>
    public static StudioStyle Defaults { get; } = new(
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

    /// <summary>Returns a copy with every unset property filled from <see cref="Defaults"/>.</summary>
    public StudioStyle WithDefaults() => new(
        BackgroundColor: BackgroundColor ?? Defaults.BackgroundColor,
        BorderColor: BorderColor ?? Defaults.BorderColor,
        BorderWidth: BorderWidth ?? Defaults.BorderWidth,
        BorderRadius: BorderRadius ?? Defaults.BorderRadius,
        Shadow: Shadow ?? Defaults.Shadow,
        Color: Color ?? Defaults.Color,
        FontSize: FontSize ?? Defaults.FontSize,
        FontWeight: FontWeight ?? Defaults.FontWeight,
        Padding: Padding ?? Defaults.Padding,
        TextAlign: TextAlign ?? Defaults.TextAlign);
}

/// <summary>
/// One component on a page. Mirrors StudioComponent in the contract:
/// a flat list, nesting by ParentId (null for a top-level component).
/// Props and bindings are carried for fidelity with the contract; the
/// CSS converter does not use them — bindings are resolved by the Data
/// Resolver, events by the code converter.
/// </summary>
public sealed record StudioComponent(
    string Id,
    string Type,
    string? ParentId,
    string Name,
    int X,
    int Y,
    int Width,
    int Height,
    StudioStyle Style,
    IReadOnlyDictionary<string, string>? Props = null,
    IReadOnlyDictionary<string, string>? Bindings = null,
    IReadOnlyDictionary<string, string>? Events = null);

/// <summary>
/// One page of an app. Mirrors StudioPage in the contract. Width and
/// Height are only used when Layout is Custom; a null Layout means no
/// layout was designed and the page fits to the screen.
/// </summary>
public sealed record StudioPage(
    string Id,
    string Name,
    bool IsLandingPage,
    StudioLayout? Layout,
    int Width,
    int Height,
    IReadOnlyList<StudioComponent> Components);

/// <summary>
/// One app design: the whole App Studio document. Mirrors StudioApp
/// in the contract.
/// </summary>
public sealed record StudioApp(
    string Id,
    string Name,
    string Slug,
    string? LandingPageId,
    int? TokenLifetimeHours,
    IReadOnlyList<StudioPage> Pages);
