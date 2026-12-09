namespace Platform.Modules.Assets;

/// <summary>
/// One file in the assets library. The bytes live on disk, not in
/// the database: <c>StorageKey</c> is the relative path under the
/// assets root (<c>&lt;tenant-id&gt;/&lt;asset-id&gt;.&lt;ext&gt;</c>).
/// The builder and the published app never see that path — they use
/// the URL <c>/api/assets/&lt;id&gt;</c>, so a file can never be
/// reached outside its tenant.
/// </summary>
public sealed record Asset(
    Guid Id,
    Guid TenantId,
    string Name,
    string MimeType,
    long SizeBytes,
    string StorageKey,
    Guid? CreatedBy,
    DateTimeOffset CreatedAt);
