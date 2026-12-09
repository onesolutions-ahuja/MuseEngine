namespace Platform.Modules.CompanySetting;

/// <summary>
/// One field on the @tenant system object, as App Studio shows it.
/// Values are never included here; see <see cref="TenantSetting.Values"/>.
/// </summary>
public sealed record TenantFieldInfo(
    Guid Id,
    string ApiName,
    string Label,
    string Type,
    bool Required,
    bool IsSecret);

/// <summary>
/// The tenant's own Company Setting: the single record of the @tenant
/// system object. Values are keyed by field API name (never by storage
/// key), and secret field values are never included — they are
/// write-only, like every other secret field in the platform.
/// </summary>
public sealed record TenantSetting(
    Guid RecordId,
    Guid TenantId,
    string Name,
    string? TaxNumber,
    IReadOnlyDictionary<string, object?> Values,
    IReadOnlyList<TenantFieldInfo> Fields);
