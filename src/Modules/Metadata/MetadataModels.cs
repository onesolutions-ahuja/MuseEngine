namespace Platform.Modules.Metadata;

/// <summary>An object in the Object Manager: a custom table in a tenant.</summary>
public sealed record ObjectDefinition(
    Guid Id,
    string ApiName,
    string Label,
    bool IsSystem,
    bool IsDeletable,
    Guid? NameFieldId);

/// <summary>
/// A field on an object. StorageKey (f_17) is the key used inside
/// records.data — never the API name, so a label change never touches
/// data. LookupObjectId is set only for lookup fields; PicklistValues
/// only for picklist fields.
/// </summary>
public sealed record FieldDefinition(
    Guid Id,
    Guid ObjectId,
    string ApiName,
    string Label,
    string Type,
    string StorageKey,
    bool Required,
    bool IsUnique,
    bool Indexed,
    Guid? LookupObjectId,
    IReadOnlyList<string> PicklistValues,
    bool IsSecret);

/// <summary>A named, ordered group of fields, like a Salesforce field set.</summary>
public sealed record FieldSet(
    Guid Id,
    Guid ObjectId,
    string ApiName,
    string Label,
    IReadOnlyList<FieldDefinition> Fields);

/// <summary>
/// One row in metadata_dependencies: something uses an object or field.
/// ConsumerType is app_version, field_set or formula. ConsumerVersion
/// is the app version number (0 for the protected installed version);
/// old saved versions count too, so a rollback can never break.
/// </summary>
public sealed record MetadataDependency(
    Guid Id,
    string ConsumerType,
    Guid ConsumerId,
    int ConsumerVersion,
    string ConsumerLabel,
    string TargetObjectApiName,
    string? TargetFieldApiName);

/// <summary>
/// A record read back through the API. Values are keyed by field API
/// name (never by storage key), and secret field values are never
/// included — they are write-only through the API.
/// </summary>
public sealed record RecordData(
    Guid Id,
    string ObjectApiName,
    string Name,
    Guid? OwnerId,
    IReadOnlyDictionary<string, object?> Values,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>A page of records from ListRecordsAsync.</summary>
public sealed record RecordPage(
    IReadOnlyList<RecordData> Records,
    int TotalCount,
    int Page,
    int PageSize);
