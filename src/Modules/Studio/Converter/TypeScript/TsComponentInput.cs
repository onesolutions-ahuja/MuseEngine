namespace Platform.Modules.Studio.Converter.TypeScript;

/// <summary>
/// The input to the TypeScript converter: one component from the App
/// Studio design model, in plain C# form.
///
/// The design model itself lives in TypeScript
/// (<c>client/src/studio/design-model.ts</c>) and there is no C# copy of
/// it yet, so the caller maps a <c>StudioComponent</c> onto this record:
/// <c>Type</c> and <c>Name</c> straight across, <c>Props</c> as the
/// string values the converter needs (for example
/// <c>targetPage: "Checkout"</c>), <c>Bindings</c> as the @ paths
/// (for example <c>text: "@sale.item.categoryname"</c>) and
/// <c>Events</c> as the VB6-style code per event
/// (OnClick, OnLoad, OnChange, OnSubmit, OnFocus, OnBlur).
/// </summary>
public sealed record TsComponentInput(
    string Type,
    string Name,
    IReadOnlyDictionary<string, string> Props,
    IReadOnlyDictionary<string, string> Bindings,
    IReadOnlyDictionary<string, string> Events)
{
    /// <summary>The page name this component navigates to on click, if any (props.targetPage).</summary>
    public string? TargetPage =>
        Props.TryGetValue("targetPage", out var page) && !string.IsNullOrWhiteSpace(page)
            ? page
            : null;

    /// <summary>True for a list or table: its rows come from a @ binding, not from fixed props.</summary>
    public bool IsList => Type is "list" or "table";

    /// <summary>The @ path the list rows come from (bindings["items"]), if any.</summary>
    public string? ItemsBinding =>
        Bindings.TryGetValue("items", out var path) && !string.IsNullOrWhiteSpace(path)
            ? path
            : null;
}

/// <summary>One problem found while converting. Publish blocks on these; Save never does.</summary>
public sealed record TsDiagnostic(string Code, string Message, string? Event = null);

/// <summary>
/// The result of converting one component. <c>Success</c> is false when
/// a VB6-only construct was found: no TypeScript is emitted for that
/// component, and the diagnostics say what to fix.
/// </summary>
public sealed record TsConversionResult(
    bool Success,
    string TypeScript,
    IReadOnlyList<TsDiagnostic> Diagnostics);
