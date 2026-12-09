using System.Text.Json;

namespace Platform.Modules.Store;

/// <summary>A Store listing. Global: every tenant reads the same packages.</summary>
public sealed record StorePackage(
    Guid Id,
    string Name,
    string Label,
    string Description,
    Guid PublisherTenantId,
    string PublisherName,
    bool IsListed,
    DateTimeOffset CreatedAt);

/// <summary>One published version of a Store package. Definition is the whole app definition as JSON.</summary>
public sealed record StorePackageVersion(
    Guid Id,
    Guid PackageId,
    int VersionNo,
    JsonElement Definition,
    Guid? CreatedBy,
    DateTimeOffset CreatedAt);

/// <summary>
/// A package with its versions, as returned by the Store API.
/// </summary>
public sealed record StorePackageDetail(
    StorePackage Package,
    IReadOnlyList<StorePackageVersion> Versions);

/// <summary>One app owned by a tenant: their own app, or an installed Store app.</summary>
public sealed record TenantApp(
    Guid Id,
    string Name,
    string Label,
    Guid? PublisherTenantId,
    Guid? SourcePackageId,
    int? SourcePackageVersion,
    bool IsLive,
    string LandingPage,
    int TokenLifetimeSeconds,
    DateTimeOffset CreatedAt);

/// <summary>One saved version of a tenant app. Version 0 is protected and never deleted.</summary>
public sealed record AppVersion(
    Guid Id,
    Guid AppId,
    int VersionNo,
    bool IsProtected,
    JsonElement Definition,
    Guid? CreatedBy,
    DateTimeOffset CreatedAt);

/// <summary>Which version of a tenant app is live.</summary>
public sealed record AppPublication(
    Guid Id,
    Guid AppId,
    Guid VersionId,
    string Status,
    bool IsLive,
    DateTimeOffset PublishedAt);

/// <summary>
/// What installing a package gives the tenant, in one answer.
/// </summary>
public sealed record InstallResult(
    TenantApp App,
    AppVersion InstalledVersion,
    bool IsNewApp,
    int ObjectsUpserted,
    int FieldsUpserted,
    int RecordsUpserted,
    int RecordsUpdated);

/// <summary>Thrown when a Store action is refused for a business rule (409), e.g. deleting version 0.</summary>
public sealed class StoreConflictException : Exception
{
    public StoreConflictException(string message) : base(message)
    {
    }
}

// ------------------------------------------------------- package definition

/// <summary>
/// The app definition a package version carries. Pages, components and
/// code are opaque JSON here — Module 3 (App Studio) owns their shape.
/// The Store only reads requiredObjects and requiredData, because those
/// are what install must upsert. Everything else is passed through
/// untouched into the tenant's version 0.
/// </summary>
public sealed record PackageDefinition(
    string Label,
    string LandingPage,
    int TokenLifetimeSeconds,
    IReadOnlyList<RequiredObject> RequiredObjects,
    IReadOnlyList<RequiredDataRow> RequiredData,
    JsonElement Raw);

/// <summary>An object a package needs in the installing tenant: reuse if it exists, add if not.</summary>
public sealed record RequiredObject(
    string Label,
    IReadOnlyList<RequiredField> Fields);

/// <summary>A field a package needs on a required object: reuse if it exists, add if not.</summary>
public sealed record RequiredField(
    string Label,
    string Type,
    bool Required,
    bool Unique,
    bool Indexed,
    string? LookupObject,
    IReadOnlyList<string> PicklistValues,
    bool Secret);

/// <summary>
/// One seed record a package needs: upsert by matching on a field.
/// The match field must be indexed (or unique) on the object, so the
/// lookup hits record_index, never a scan. Values must include the
/// object's Name field ("name"), which is required on every object.
/// </summary>
public sealed record RequiredDataRow(
    string ObjectApiName,
    string MatchField,
    IReadOnlyDictionary<string, JsonElement> Values);

/// <summary>
/// Reads a package definition out of its JSON and checks its shape.
/// The definition is stored as-is; only the parts install needs are
/// parsed here, so a future App Studio field never breaks the Store.
/// </summary>
public static class PackageDefinitionParser
{
    /// <summary>At most this many edited versions are kept per app (1-10); saving the 11th deletes version 1.</summary>
    public const int MaxEditedVersions = 10;

    public static PackageDefinition Parse(JsonElement definition)
    {
        if (definition.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("The app definition must be a JSON object.");
        }

        var label = RequiredString(definition, "label");
        var landingPage = OptionalString(definition, "landingPage") ?? "";
        var tokenLifetimeSeconds = OptionalInt(definition, "tokenLifetimeSeconds") ?? 14400;
        if (tokenLifetimeSeconds <= 0)
        {
            throw new InvalidOperationException("tokenLifetimeSeconds must be more than 0.");
        }

        var requiredObjects = new List<RequiredObject>();
        if (definition.TryGetProperty("requiredObjects", out var objectsElement))
        {
            if (objectsElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("requiredObjects must be an array.");
            }
            foreach (var objectElement in objectsElement.EnumerateArray())
            {
                if (objectElement.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidOperationException("Each required object must be an object.");
                }
                var objectLabel = RequiredString(objectElement, "label");
                var fields = new List<RequiredField>();
                if (objectElement.TryGetProperty("fields", out var fieldsElement))
                {
                    if (fieldsElement.ValueKind != JsonValueKind.Array)
                    {
                        throw new InvalidOperationException("fields must be an array.");
                    }
                    foreach (var fieldElement in fieldsElement.EnumerateArray())
                    {
                        if (fieldElement.ValueKind != JsonValueKind.Object)
                        {
                            throw new InvalidOperationException("Each required field must be an object.");
                        }
                        var fieldLabel = RequiredString(fieldElement, "label");
                        var type = RequiredString(fieldElement, "type").Trim().ToLowerInvariant();
                        var picklistValues = new List<string>();
                        if (fieldElement.TryGetProperty("picklistValues", out var picklistElement))
                        {
                            if (picklistElement.ValueKind != JsonValueKind.Array)
                            {
                                throw new InvalidOperationException("picklistValues must be an array.");
                            }
                            foreach (var value in picklistElement.EnumerateArray())
                            {
                                picklistValues.Add(value.GetString()
                                    ?? throw new InvalidOperationException("picklistValues must be strings."));
                            }
                        }
                        fields.Add(new RequiredField(
                            fieldLabel,
                            type,
                            OptionalBool(fieldElement, "required") ?? false,
                            OptionalBool(fieldElement, "unique") ?? false,
                            OptionalBool(fieldElement, "indexed") ?? false,
                            OptionalString(fieldElement, "lookupObject"),
                            picklistValues,
                            OptionalBool(fieldElement, "secret") ?? false));
                    }
                }
                requiredObjects.Add(new RequiredObject(objectLabel, fields));
            }
        }

        var requiredData = new List<RequiredDataRow>();
        if (definition.TryGetProperty("requiredData", out var dataElement))
        {
            if (dataElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("requiredData must be an array.");
            }
            foreach (var rowElement in dataElement.EnumerateArray())
            {
                if (rowElement.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidOperationException("Each required data row must be an object.");
                }
                var objectApiName = RequiredString(rowElement, "objectApiName");
                var matchField = RequiredString(rowElement, "matchField");
                if (!rowElement.TryGetProperty("values", out var valuesElement)
                    || valuesElement.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidOperationException("Each required data row needs a values object.");
                }
                var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var property in valuesElement.EnumerateObject())
                {
                    values[property.Name] = property.Value.Clone();
                }
                requiredData.Add(new RequiredDataRow(objectApiName, matchField, values));
            }
        }

        return new PackageDefinition(label, landingPage, tokenLifetimeSeconds, requiredObjects, requiredData, definition.Clone());
    }

    private static string RequiredString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)
            || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new InvalidOperationException($"The app definition needs a non-empty string '{property}'.");
        }
        return value.GetString()!;
    }

    private static string? OptionalString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool? OptionalBool(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static int? OptionalInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;
}
