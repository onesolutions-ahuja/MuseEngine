namespace PublishWorker;

/// <summary>One file in a published app folder, by relative path.</summary>
public sealed record PublishFile(string RelativePath, string Content);

/// <summary>
/// A problem found in a design. Kind matches the Studio contract:
/// broken-link, incomplete-formula or error. Any of these blocks Publish.
/// </summary>
public sealed record PublishDiagnostic(
    string Code,
    string Message,
    string? PageName,
    string? ComponentName,
    string Kind);

/// <summary>
/// One publish job: a saved app version, already converted to files by
/// the converters (C# from the C# converter, TypeScript from the TS
/// converter, CSS from the CSS converter), plus the diagnostics the
/// converters reported. The pipeline refuses the job when any diagnostic
/// blocks Publish.
/// </summary>
public sealed record PublishJob(
    string AppId,
    string Slug,
    string AppName,
    int Version,
    string LandingPage,
    int? TokenLifetimeHours,
    IReadOnlyList<PublishFile> Files,
    IReadOnlyList<PublishDiagnostic> Diagnostics);

/// <summary>One step of a publish run, for the log and the result.</summary>
public sealed record PublishStepResult(string Step, bool Success, string? Detail);

/// <summary>
/// Result of a publish run. LiveVersion is the version now live after
/// this run (or the version that was already live when the run failed).
/// </summary>
public sealed record PublishResult(
    bool Success,
    string AppId,
    int Version,
    int? LiveVersion,
    IReadOnlyList<PublishStepResult> Steps,
    string? Error);
