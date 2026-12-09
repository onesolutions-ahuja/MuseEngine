namespace Platform.DataResolver;

/// <summary>
/// The Data Resolver (Phase 6 in the plan). It turns @ paths into
/// checked paths, query plans, list queries and dependency records:
/// parse the path, pick the root (reserved roots first), walk metadata
/// (each hop must be a field; a lookup field moves to its target object),
/// check object and field permissions, and build one query per data source.
/// Phase 1: parsing is real and tested (see AtPathParser). The metadata
/// walk, permission checks and SQL building are not built yet and fail
/// loudly instead of pretending to work.
/// </summary>
public sealed class DataResolver
{
    public AtPath ParsePath(string path) => AtPathParser.Parse(path);

    public Task<object> ResolveAsync(string path, CancellationToken cancellationToken = default)
    {
        _ = AtPathParser.Parse(path);
        throw new NotImplementedException(
            "Data Resolver: metadata walk, permission checks and SQL building " +
            "are built in Phase 6. Parsing the @ path already works.");
    }
}
