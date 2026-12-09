namespace Platform.DataResolver;

/// <summary>
/// A parsed @ path, for example <c>@sale.item.categoryname</c>.
/// Root is the first segment after @; Hops are the rest, in order.
/// Reserved roots are checked first: <c>tenant</c> and <c>credential</c>
/// can never be used as object API names (see the plan).
/// </summary>
public sealed record AtPath(string Root, IReadOnlyList<string> Hops, string Raw)
{
    public static readonly IReadOnlySet<string> ReservedRoots =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "tenant", "credential" };

    public bool IsReservedRoot => ReservedRoots.Contains(Root);

    /// <summary>All segments after @, root first: sale, item, categoryname.</summary>
    public IReadOnlyList<string> Segments =>
        new[] { Root }.Concat(Hops).ToList();
}

public sealed class AtPathException : Exception
{
    public AtPathException(string message) : base(message)
    {
    }
}

/// <summary>
/// Parses @ paths. This is the first step of the Data Resolver (Phase 6
/// in the plan); walking metadata, checking permissions and building SQL
/// come later. Parsing is deliberately strict: a path that does not
/// follow the shape is an error here, not a silent empty value.
/// </summary>
public static class AtPathParser
{
    public static AtPath Parse(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new AtPathException("A data path must not be empty. Example: @sale.item.categoryname");
        }

        if (!path.StartsWith("@", StringComparison.Ordinal))
        {
            throw new AtPathException(
                $"Data path '{path}' must start with @. Example: @sale.item.categoryname");
        }

        var body = path[1..];
        if (body.Length == 0)
        {
            throw new AtPathException("Data path '@' has no object. Example: @sale.item.categoryname");
        }

        var segments = body.Split('.');
        foreach (var segment in segments)
        {
            if (segment.Length == 0)
            {
                throw new AtPathException(
                    $"Data path '{path}' has an empty part. Use one name between dots.");
            }

            if (!IsValidName(segment))
            {
                throw new AtPathException(
                    $"Data path '{path}' has an invalid name '{segment}'. " +
                    "Names start with a letter or _ and contain only letters, digits and _.");
            }
        }

        return new AtPath(segments[0], segments.Skip(1).ToList(), path);
    }

    private static bool IsValidName(string name)
    {
        if (!char.IsLetter(name[0]) && name[0] != '_')
        {
            return false;
        }

        return name.All(c => char.IsLetterOrDigit(c) || c == '_');
    }
}
