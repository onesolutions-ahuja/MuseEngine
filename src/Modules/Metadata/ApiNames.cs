using System.Text;

namespace Platform.Modules.Metadata;

/// <summary>
/// Thrown when a field cannot be deleted or its API name cannot change
/// because something still uses it. The message lists the apps and
/// versions that use it, so the user knows what to remove first.
/// </summary>
public sealed class FieldInUseException : Exception
{
    public FieldInUseException(string message, IReadOnlyList<MetadataDependency> usedBy)
        : base(message)
    {
        UsedBy = usedBy;
    }

    public IReadOnlyList<MetadataDependency> UsedBy { get; }
}

/// <summary>
/// Thrown when an object cannot be deleted because it is a system
/// object, or because one of its fields is still in use.
/// </summary>
public sealed class ObjectInUseException : Exception
{
    public ObjectInUseException(string message) : base(message)
    {
    }
}

/// <summary>
/// API name rules for objects and fields (Module 2). The API name is
/// auto-created from the label on create and then locked once anything
/// uses it. The plan's rule: "Sale Item" becomes "sale_item". Reserved
/// roots can never be object API names: tenant and credential are the
/// @tenant and @credential roots, so an object called "tenant" would
/// make @tenant ambiguous.
/// </summary>
public static class ApiNames
{
    public static readonly IReadOnlySet<string> ReservedObjectApiNames =
        new HashSet<string>(StringComparer.Ordinal) { "tenant", "credential" };

    /// <summary>
    /// The field types Module 2 knows. Unknown types are refused when
    /// a field is created, so a bad type can never reach the database.
    /// </summary>
    public static readonly IReadOnlySet<string> KnownFieldTypes =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "text", "textarea", "email", "phone", "url",
            "number", "currency", "percent",
            "date", "datetime", "boolean",
            "picklist", "lookup", "secret",
        };

    /// <summary>Turns a label into an API name: lower case, every run of other characters becomes one underscore.</summary>
    public static string FromLabel(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var builder = new StringBuilder();
        var lastWasUnderscore = true; // trims leading underscores too
        foreach (var ch in label.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(ch);
                lastWasUnderscore = false;
            }
            else if (!lastWasUnderscore)
            {
                builder.Append('_');
                lastWasUnderscore = true;
            }
        }

        // A label of only punctuation would leave a trailing underscore.
        var result = builder.ToString().TrimEnd('_');
        if (result.Length == 0)
        {
            throw new InvalidOperationException(
                $"Label '{label}' has no letters or digits, so no API name can be made from it.");
        }

        if (!char.IsLetter(result[0]) && result[0] != '_')
        {
            result = "_" + result;
        }

        return result;
    }

    public static bool IsReserved(string apiName) =>
        ReservedObjectApiNames.Contains(apiName);

    public static bool IsValid(string apiName)
    {
        if (string.IsNullOrWhiteSpace(apiName))
        {
            return false;
        }

        if (!char.IsLetter(apiName[0]) && apiName[0] != '_')
        {
            return false;
        }

        return apiName.All(c => char.IsLetterOrDigit(c) || c == '_');
    }

    public static void ValidateObjectApiName(string apiName)
    {
        if (!IsValid(apiName))
        {
            throw new InvalidOperationException(
                $"API name '{apiName}' is invalid. Names start with a letter or _ and contain only letters, digits and _.");
        }

        if (IsReserved(apiName))
        {
            throw new InvalidOperationException(
                $"API name '{apiName}' is reserved for the platform (@{apiName}). Choose another name.");
        }
    }
}
