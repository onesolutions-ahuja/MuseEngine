namespace Platform.DataResolver;

/// <summary>
/// Builds the SQL for resolved @ paths. Pure string building over a
/// <see cref="ResolvedPath"/>: no database access, so it is tested
/// without Postgres (see DataResolverTests).
///
/// How records are stored (Module 2): one shared records table, values
/// in JSONB keyed by the field's storage key (f_17), never the API name.
/// A lookup field stores the target record's id as a JSON string, so
/// each lookup hop is a JOIN on records by id. Parameter names are
/// generated; user input never becomes SQL text. Storage keys come from
/// the platform's own sequence (f_17), but they are still quoted as
/// string literals, never interpolated as identifiers.
///
/// RLS on the tenant connection is the second line of defence; like the
/// Store, every query also filters tenant_id explicitly, as defence in
/// depth — the API now refuses to start as a database superuser, and a
/// superuser bypasses RLS.
/// </summary>
public static class DataResolverSql
{
    /// <summary>
    /// One value for one record: the leaf field of the path, or the
    /// record id when the path ends at an object or a lookup field.
    /// A missing or deleted record (or a lookup pointing at one)
    /// returns no row, which the resolver reads as null.
    /// </summary>
    public static BuiltQuery BuildSingleValueSql(ResolvedPath path, Guid tenantId, Guid recordId)
    {
        if (path.IsCredential)
        {
            throw new DataResolverException("A credential has no record value. Use ResolveCredentialAsync for @credential paths.");
        }
        if (path.RootObject is null)
        {
            throw new DataResolverException($"Data path '{path.Parsed.Raw}' has no root object to read from.");
        }

        var joins = BuildJoins(path);
        var leaf = LeafExpression(path);
        var sql = $"SELECT {leaf} FROM records r0{joins} " +
                  "WHERE r0.id = @record_id AND r0.object_id = @object_id AND r0.tenant_id = @tenant_id AND NOT r0.is_deleted";
        return new BuiltQuery(sql, [
            new SqlParameter("record_id", recordId),
            new SqlParameter("object_id", path.RootObject.Id),
            new SqlParameter("tenant_id", tenantId),
        ]);
    }

    /// <summary>
    /// A list for a list/table component: every record of the root
    /// object, newest first, with the resolved leaf projected as
    /// "value". A path that ends at an object lists the records with
    /// "value" as the record id; a path through lookups joins each hop.
    /// </summary>
    public static BuiltQuery BuildListSql(ResolvedPath path, Guid tenantId, int limit, int offset)
    {
        if (path.IsCredential)
        {
            throw new DataResolverException("A credential has no record list. Lists come from objects, never from @credential.");
        }
        if (path.RootObject is null)
        {
            throw new DataResolverException($"Data path '{path.Parsed.Raw}' has no root object to list.");
        }

        var joins = BuildJoins(path);
        var leaf = LeafExpression(path);
        var sql = $"SELECT r0.id AS id, r0.name AS name, {leaf} AS value FROM records r0{joins} " +
                  "WHERE r0.object_id = @object_id AND r0.tenant_id = @tenant_id AND NOT r0.is_deleted " +
                  "ORDER BY r0.created_at DESC LIMIT @limit OFFSET @offset";
        return new BuiltQuery(sql, [
            new SqlParameter("object_id", path.RootObject.Id),
            new SqlParameter("tenant_id", tenantId),
            new SqlParameter("limit", limit),
            new SqlParameter("offset", offset),
        ]);
    }

    /// <summary>
    /// Many values for one object, in one query: every leaf the page
    /// asks for, for the given records. One SELECT, one row per
    /// record, one column per path (v0, v1, …). The caller groups
    /// paths by their root object first, so every path here reads the
    /// same records table: the root record is r0, and each path's own
    /// lookup hops get their own aliases (p0r1, p1r1, …) so two paths
    /// that walk different lookups never share a join. A missing
    /// record returns no row, which the resolver reads as null for
    /// every path in the group — the same as the single-value query.
    /// </summary>
    public static BuiltQuery BuildMultiValueSql(IReadOnlyList<ResolvedPath> paths, Guid tenantId, IReadOnlyList<Guid> recordIds)
    {
        if (paths.Count == 0)
        {
            throw new DataResolverException("A batch resolve needs at least one path.");
        }
        if (paths.Any(p => p.IsCredential))
        {
            throw new DataResolverException("A credential has no record value. Use ResolveCredentialAsync for @credential paths.");
        }
        var rootObject = paths[0].RootObject
            ?? throw new DataResolverException($"Data path '{paths[0].Parsed.Raw}' has no root object to read from.");
        if (paths.Any(p => p.RootObject is null || p.RootObject.Id != rootObject.Id))
        {
            throw new DataResolverException(
                "A batch resolve groups paths by their root object: every path in one query must read the same object.");
        }
        if (recordIds.Count == 0)
        {
            throw new DataResolverException("A batch resolve needs at least one record to read from.");
        }

        var columns = new List<string>();
        var joins = new System.Text.StringBuilder();
        for (var i = 0; i < paths.Count; i++)
        {
            var (pathJoins, leaf) = MultiLeafAndJoins(paths[i], i);
            joins.Append(pathJoins);
            columns.Add($"{leaf} AS v{i}");
        }

        var sql = $"SELECT r0.id AS id, {string.Join(", ", columns)} FROM records r0{joins} " +
                  "WHERE r0.id = ANY(@record_ids) AND r0.object_id = @object_id AND r0.tenant_id = @tenant_id AND NOT r0.is_deleted";
        return new BuiltQuery(sql, [
            new SqlParameter("record_ids", recordIds.ToArray()),
            new SqlParameter("object_id", rootObject.Id),
            new SqlParameter("tenant_id", tenantId),
        ]);
    }

    /// <summary>
    /// One path's joins and leaf, with its own alias namespace: the
    /// root record is r0 (shared by the whole batch), and lookup hop
    /// m of path i lands on p{i}r{m}. Same rules as the single-value
    /// query: a lookup leaf is the target record's id, a scalar leaf
    /// is the JSONB value cast to its field type, no leaf is the root
    /// record's id.
    /// </summary>
    private static (string Joins, string Leaf) MultiLeafAndJoins(ResolvedPath path, int index)
    {
        var joins = new System.Text.StringBuilder();
        var lookupCount = 0;
        foreach (var step in path.Steps)
        {
            if (step.LookupTarget is null)
            {
                continue;
            }
            var source = lookupCount == 0 ? "r0" : $"p{index}r{lookupCount}";
            lookupCount++;
            var target = $"p{index}r{lookupCount}";
            joins.Append($" JOIN records {target} ON {target}.id = ({source}.data->>{Quote(step.Field.StorageKey)})::uuid");
            joins.Append($" AND {target}.tenant_id = @tenant_id AND NOT {target}.is_deleted");
        }

        // The record the leaf field lives on: one alias per lookup hop
        // before the leaf step.
        var leafLookupsBefore = 0;
        for (var k = 0; k < path.Steps.Count - 1; k++)
        {
            if (path.Steps[k].LookupTarget is not null)
            {
                leafLookupsBefore++;
            }
        }
        var leafAlias = leafLookupsBefore == 0 ? "r0" : $"p{index}r{leafLookupsBefore}";

        var leaf = path.LeafField;
        string leafSql;
        if (leaf is null)
        {
            // The path ends at the root object itself (@sale, @tenant).
            leafSql = "r0.id";
        }
        else if (leaf.Type == "lookup")
        {
            leafSql = $"p{index}r{leafLookupsBefore + 1}.id";
        }
        else
        {
            var key = Quote(leaf.StorageKey);
            leafSql = leaf.Type switch
            {
                "number" or "currency" or "percent" => $"({leafAlias}.data->>{key})::numeric",
                "boolean" => $"({leafAlias}.data->>{key})::boolean",
                "date" or "datetime" => $"({leafAlias}.data->>{key})::timestamptz",
                _ => $"{leafAlias}.data->>{key}",
            };
        }

        return (joins.ToString(), leafSql);
    }

    /// <summary>
    /// One JOIN per lookup hop: the target record is the record whose
    /// id is the JSON string stored under the lookup field's storage
    /// key. r0 is the root record; r1, r2, ... follow the hops.
    /// </summary>
    private static string BuildJoins(ResolvedPath path)
    {
        var sql = new System.Text.StringBuilder();
        var alias = 0; // alias of the record the current hop reads from
        foreach (var step in path.Steps)
        {
            if (step.LookupTarget is null)
            {
                continue;
            }
            var next = alias + 1;
            sql.Append($" JOIN records r{next} ON r{next}.id = (r{alias}.data->>{Quote(step.Field.StorageKey)})::uuid");
            sql.Append($" AND r{next}.tenant_id = @tenant_id AND NOT r{next}.is_deleted");
            alias = next;
        }
        return sql.ToString();
    }

    /// <summary>
    /// The value the path points at. A lookup leaf is the target
    /// record's id; a scalar leaf is the JSONB value, cast to its
    /// field type so the database returns a typed value.
    /// </summary>
    private static string LeafExpression(ResolvedPath path)
    {
        // Alias of the record the leaf field lives on: one alias per
        // lookup hop before it.
        var alias = 0;
        foreach (var step in path.Steps)
        {
            if (step == path.Steps[^1])
            {
                break;
            }
            if (step.LookupTarget is not null)
            {
                alias++;
            }
        }

        var leaf = path.LeafField;
        if (leaf is null)
        {
            // The path ends at the root object itself (@sale, @tenant).
            return "r0.id";
        }
        if (leaf.Type == "lookup")
        {
            return $"r{alias + 1}.id";
        }
        var key = Quote(leaf.StorageKey);
        return leaf.Type switch
        {
            "number" or "currency" or "percent" => $"(r{alias}.data->>{key})::numeric",
            "boolean" => $"(r{alias}.data->>{key})::boolean",
            "date" or "datetime" => $"(r{alias}.data->>{key})::timestamptz",
            _ => $"r{alias}.data->>{key}",
        };
    }

    /// <summary>Storage keys are platform-generated (f_17), but they are quoted as literals anyway: never an identifier.</summary>
    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
