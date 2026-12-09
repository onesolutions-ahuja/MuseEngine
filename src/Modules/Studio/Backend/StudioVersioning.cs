namespace Platform.Modules.Studio;

/// <summary>
/// The version and token rules from the frozen contract, as pure
/// helpers: no database, so they are tested without Postgres.
/// - Save saves a version. Version 0 is protected and never deleted;
/// 10 edited versions are kept after it (v1 to v10): when the 11th
/// edited version comes, version 1 (the oldest non-protected
/// version) is deleted first. That is the Store's rule too — the
/// Studio side used to keep only 9 edited versions, which disagreed
/// with the Store and the plan.
/// - The first publish of an app publishes version 0 and makes it
///   live (the Store's install does the same for its version 0).
///   Later publishes are v1 to v10. Version 0 is never deleted, but
///   it is publishable: it is the app's first version.
/// - The main platform token lasts 4 hours. A per-app token lifetime
///   can be set in App Manager, e.g. 1 day; an app token may be longer
///   than the platform token, up to 1 week.
/// </summary>
public static class StudioVersioning
{
    /// <summary>Max versions kept per app: protected version 0 plus 10 edited versions (contract: MAX_VERSIONS).</summary>
    public const int MaxVersions = 11;

    /// <summary>The protected version (contract: PROTECTED_VERSION). Never deleted — and the first version published.</summary>
    public const int ProtectedVersion = 0;

    /// <summary>Main platform token lifetime, in hours (contract: MAIN_TOKEN_HOURS).</summary>
    public const int MainTokenHours = 4;

    /// <summary>Longest per-app token lifetime, in hours: 1 week, the longest the plan allows.</summary>
    public const int MaxTokenLifetimeHours = 168;

    /// <summary>Max non-protected versions kept: 11 versions total, minus protected version 0.</summary>
    public const int MaxEditedVersions = MaxVersions - 1;

    /// <summary>The next version number after the highest saved one. Version numbers never go backwards, even after rotation deletes version 1.</summary>
    public static int NextVersionNo(int maxVersionNo) => maxVersionNo + 1;

    /// <summary>True when saving one more version must delete the oldest non-protected version first.</summary>
    public static bool NeedsRotation(int nonProtectedCount) => nonProtectedCount >= MaxEditedVersions;

    /// <summary>
    /// True when a version may be published: version 0 (the first
    /// publish, which makes it live) through version 10 (the newest
    /// edited version). Anything else — a version that rotation has
    /// already deleted, or one that was never saved — cannot publish.
    /// </summary>
    public static bool IsPublishableVersion(int versionNo) =>
        versionNo is >= ProtectedVersion and <= MaxEditedVersions;

    /// <summary>
    /// Normalises a per-app token lifetime from the design or App
    /// Manager: null means the main token (4 hours). Anything outside
    /// 1 hour to 1 week is refused.
    /// </summary>
    public static int TokenLifetimeHoursOrDefault(int? hours)
    {
        if (hours is null)
        {
            return MainTokenHours;
        }
        if (hours.Value < 1 || hours.Value > MaxTokenLifetimeHours)
        {
            throw new InvalidOperationException(
                $"An app token lifetime must be between 1 hour and 1 week ({MaxTokenLifetimeHours} hours).");
        }
        return hours.Value;
    }

    /// <summary>
    /// The app's address and machine name, from its label: lowercase,
    /// non-alphanumerics become hyphens, hyphens trimmed — the same
    /// slug rule the app registry's backfill uses in migration 006.
    /// </summary>
    public static string Slugify(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var builder = new System.Text.StringBuilder();
        var lastWasHyphen = true; // trims leading hyphens too
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(ch);
                lastWasHyphen = false;
            }
            else if (!lastWasHyphen)
            {
                builder.Append('-');
                lastWasHyphen = true;
            }
        }
        return builder.ToString().Trim('-');
    }
}
