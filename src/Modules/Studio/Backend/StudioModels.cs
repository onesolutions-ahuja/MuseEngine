using System.Text.Json;

namespace Platform.Modules.Studio;

/// <summary>
/// One app in App Studio. The app row itself lives in the shared
/// registry (apps, migration 006, source 'own'); the landing page and
/// per-app token lifetime live in app_settings, which is their
/// canonical home; the design lives in app_versions.definition.
/// TokenLifetimeHours is null in the design model when the app uses the
/// main platform token (4 hours); here it is always filled in, in
/// hours, defaulting to 4.
/// </summary>
public sealed record StudioApp(
    Guid Id,
    string Name,
    string Slug,
    string Label,
    string LandingPageId,
    int TokenLifetimeHours,
    bool IsLive,
    DateTimeOffset CreatedAt);

/// <summary>
/// One saved version of an app design. Version 0 is protected and
/// never deleted. Status is read from app_publications: 'live' when
/// this version is the live one, 'published' when it was published
/// before, 'draft' otherwise.
/// </summary>
public sealed record StudioVersion(
    Guid Id,
    Guid AppId,
    int VersionNo,
    bool IsProtected,
    string Status,
    JsonElement Design,
    Guid? CreatedBy,
    DateTimeOffset CreatedAt);

/// <summary>
/// A publish job: a row the Publish Worker picks up and converts.
/// Publish only starts a job — the converter runs outside the
/// request, so a slow conversion never blocks the Studio UI, and a
/// publish can never mark a version live before the build finishes
/// (the worker flips the live publication only when the build
/// succeeds). Status: queued, running, succeeded, failed.
/// </summary>
public sealed record PublishJob(
    Guid Id,
    Guid AppId,
    int VersionNo,
    Guid VersionId,
    string Status,
    string? Error,
    string BundleUri,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt);

/// <summary>One custom permission an app declares, e.g. "can_refund". Grants live in the Security module's app_permissions table (one call loads platform AND app permissions together); this table only defines the names an app offers.</summary>
public sealed record AppCustomPermission(
    Guid AppId,
    string Name,
    string Description,
    DateTimeOffset CreatedAt);

/// <summary>Thrown when Publish is refused because the design has broken links, incomplete formulas or code errors. The diagnostics say exactly what to fix.</summary>
public sealed class StudioPublishBlockedException : Exception
{
    public StudioPublishBlockedException(IReadOnlyList<DesignDiagnostic> diagnostics)
        : base($"Publish is blocked: {diagnostics.Count} problem(s) in the design. Fix them and publish again.")
    {
        Diagnostics = diagnostics;
    }

    public IReadOnlyList<DesignDiagnostic> Diagnostics { get; }
}

/// <summary>Thrown when a Studio rule is refused (deleting version 0, a duplicate name). Endpoints turn this into a 409.</summary>
public sealed class StudioConflictException : Exception
{
    public StudioConflictException(string message) : base(message)
    {
    }
}
