namespace AppRunner;

/// <summary>
/// A published app bundle: one version of one app, as written by the
/// Publish Worker. RootPath is the version folder (slug/v3); Files are
/// the relative paths inside it, as listed in app.json.
/// </summary>
public sealed record PublishedAppBundle(
    string AppId,
    string Slug,
    string AppName,
    int Version,
    string LandingPage,
    int? TokenLifetimeHours,
    string RootPath,
    IReadOnlyList<string> Files)
{
    /// <summary>Main platform token lifetime in hours, used when the app sets no per-app lifetime.</summary>
    public const int MainTokenHours = 4;

    /// <summary>
    /// The token lifetime this app uses: its per-app lifetime when set
    /// (for example 1 day), otherwise the main platform token (4 hours).
    /// </summary>
    public TimeSpan TokenLifetime => TimeSpan.FromHours(TokenLifetimeHours ?? MainTokenHours);

    /// <summary>True when a token issued at issuedAtUtc has run out for this app.</summary>
    public bool IsTokenExpired(DateTimeOffset issuedAtUtc, DateTimeOffset? nowUtc = null) =>
        (nowUtc ?? DateTimeOffset.UtcNow) - issuedAtUtc >= TokenLifetime;
}
