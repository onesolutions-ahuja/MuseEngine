using Npgsql;
using Platform.Infrastructure;
using Platform.Modules.Metadata;
using Platform.Modules.Security;

namespace Platform.DataResolver;

/// <summary>Thrown when an @ path cannot be resolved: unknown object or field, a hop that is not a lookup, a missing credential, or a value that must never be read (a secret field).</summary>
public sealed class DataResolverException : Exception
{
    public DataResolverException(string message) : base(message)
    {
    }
}

/// <summary>One hop of a resolved path: a field on one object. LookupTarget is set only when the field is a lookup.</summary>
public sealed record ResolvedStep(
    ObjectDefinition Object,
    FieldDefinition Field,
    ObjectDefinition? LookupTarget);

/// <summary>
/// A checked @ path: parsed, walked through metadata, permission-checked.
/// Steps are in path order. LeafField is null when the path ends at an
/// object (@sale, or @sale.item where item is a lookup — the leaf is
/// then the lookup field itself, and LeafObject is its target).
/// For @credential paths RootObject and LeafObject are null and
/// Credential holds the descriptor instead; there is no metadata walk.
/// </summary>
public sealed record ResolvedPath(
    AtPath Parsed,
    IReadOnlyList<ResolvedStep> Steps,
    ObjectDefinition? RootObject,
    FieldDefinition? LeafField,
    ObjectDefinition? LeafObject,
    bool IsTenant,
    ResolvedCredential? Credential)
{
    public bool IsCredential => Credential is not null;

    /// <summary>True when the path ends at an object rather than a scalar field value.</summary>
    public bool EndsAtObject => LeafField is null || LeafField.Type == "lookup";
}

/// <summary>
/// A Named Credential as the resolver may show it: the call key, label,
/// auth type and endpoint URL only. Secrets are never here — they live
/// encrypted in credential_secrets and are only ever used server-side
/// by the Callout Gateway.
/// </summary>
public sealed record ResolvedCredential(
    Guid Id,
    string ApiName,
    string Label,
    string AuthType,
    string EndpointUrl);

/// <summary>One SQL parameter for a query the resolver built. Values are data, never SQL text.</summary>
public sealed record SqlParameter(string Name, object? Value);

/// <summary>A query the resolver built, with its parameters. The caller runs it on a tenant connection.</summary>
public sealed record BuiltQuery(string Sql, IReadOnlyList<SqlParameter> Parameters);

public interface IDataResolver
{
    /// <summary>Parses, walks metadata and checks permissions for an @ path, without reading any record. Used by Publish to find broken links.</summary>
    Task<ResolvedPath> CheckPathAsync(TenantContext tenant, string rawPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves one @ path to one value for one record. recordId is the
    /// root record; it is not needed for @tenant (one record per tenant)
    /// or @credential (which returns a <see cref="ResolvedCredential"/>).
    /// A path ending at an object or lookup returns the record id (Guid).
    /// A missing or deleted record resolves to null, not an error.
    /// </summary>
    Task<object?> ResolveValueAsync(TenantContext tenant, string rawPath, Guid? recordId = null, CancellationToken cancellationToken = default);

    /// <summary>Builds the list query for a path: root-object records with the resolved leaf projected as "value". The caller runs it.</summary>
    Task<BuiltQuery> BuildListQueryAsync(TenantContext tenant, string rawPath, int limit = 20, int offset = 0, CancellationToken cancellationToken = default);

    /// <summary>Resolves @credential.&lt;apiName&gt; to its non-secret descriptor. Secrets can never be read from a page.</summary>
    Task<ResolvedCredential> ResolveCredentialAsync(TenantContext tenant, string rawPath, CancellationToken cancellationToken = default);
}

/// <summary>
/// The Data Resolver (Phase 6 in the plan). It turns @ paths into
/// checked paths, values and list queries:
/// parse the path, pick the root (reserved roots first), walk metadata
/// (each hop must be a field; a lookup field moves to its target
/// object), check object and field permissions, and build one query
/// per data source.
///
/// Roots:
/// - @tenant: the Company Setting system object (Module 6). One record
///   per tenant; any logged-in user of the tenant may read it, and RLS
///   confines every query to their own tenant. @tenant.logo and
///   @tenant.name are reserved.
/// - @credential: a Named Credential (Module 8), called by its API id,
///   e.g. @credential.uber. Only the non-secret descriptor is ever
///   returned; settings and secrets are server-side only.
/// - anything else: a custom object from the Object Manager (Module 2).
///
/// This project does NOT reference the NamedCredentials module: that
/// module already references this one, so a reference back would be a
/// cycle. The credential lookup below is one small SELECT on
/// named_credentials (non-secret columns only).
/// </summary>
public sealed class DataResolver : IDataResolver
{
    /// <summary>The @tenant root. Reserved: no custom object may use this API name.</summary>
    public const string TenantRoot = "tenant";

    /// <summary>The @credential root. Reserved: no custom object may use this API name.</summary>
    public const string CredentialRoot = "credential";

    private readonly ITenantConnectionFactory connectionFactory;
    private readonly IMetadataStore store;
    private readonly IPermissionService permissions;

    public DataResolver(
        ITenantConnectionFactory connectionFactory,
        IMetadataStore store,
        IPermissionService permissions)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(permissions);
        this.connectionFactory = connectionFactory;
        this.store = store;
        this.permissions = permissions;
    }

    /// <summary>Parsing only — the first step, already tested (see AtPathParserTests).</summary>
    public AtPath ParsePath(string path) => AtPathParser.Parse(path);

    public async Task<ResolvedPath> CheckPathAsync(TenantContext tenant, string rawPath, CancellationToken cancellationToken = default)
    {
        var path = AtPathParser.Parse(rawPath);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var resolved = await WalkAsync(connection, tenant, path, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return resolved;
    }

    public async Task<object?> ResolveValueAsync(TenantContext tenant, string rawPath, Guid? recordId = null, CancellationToken cancellationToken = default)
    {
        var path = AtPathParser.Parse(rawPath);

        if (string.Equals(path.Root, CredentialRoot, StringComparison.OrdinalIgnoreCase))
        {
            return await ResolveCredentialAsync(tenant, rawPath, cancellationToken);
        }

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var resolved = await WalkAsync(connection, tenant, path, cancellationToken);

        Guid rootRecordId;
        if (resolved.IsTenant)
        {
            // @tenant has exactly one record per tenant; the caller never passes an id.
            rootRecordId = await GetTenantRecordIdAsync(connection, resolved.RootObject!, cancellationToken);
        }
        else if (recordId.HasValue)
        {
            rootRecordId = recordId.Value;
        }
        else
        {
            throw new DataResolverException(
                $"Data path '{rawPath}' needs a record to read from. Pass the record id of the '{path.Root}' record.");
        }

        var query = DataResolverSql.BuildSingleValueSql(resolved, tenant.TenantId, rootRecordId);
        var value = await ExecuteScalarAsync(connection, query, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return value;
    }

    public async Task<BuiltQuery> BuildListQueryAsync(TenantContext tenant, string rawPath, int limit = 20, int offset = 0, CancellationToken cancellationToken = default)
    {
        var path = AtPathParser.Parse(rawPath);
        if (string.Equals(path.Root, CredentialRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new DataResolverException(
                $"Data path '{rawPath}' is a credential, not a list of records. Lists come from objects — @sale, @sale.item.categoryname — never from @credential.");
        }

        if (limit < 1 || limit > 100)
        {
            limit = 20;
        }
        if (offset < 0)
        {
            offset = 0;
        }

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var resolved = await WalkAsync(connection, tenant, path, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return DataResolverSql.BuildListSql(resolved, tenant.TenantId, limit, offset);
    }

    public async Task<ResolvedCredential> ResolveCredentialAsync(TenantContext tenant, string rawPath, CancellationToken cancellationToken = default)
    {
        var path = AtPathParser.Parse(rawPath);
        if (!string.Equals(path.Root, CredentialRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new DataResolverException(
                $"Data path '{rawPath}' is not a credential path. Use @credential.<name>, for example @credential.uber.");
        }
        if (path.Hops.Count == 0)
        {
            throw new DataResolverException(
                $"Data path '{rawPath}' names no credential. Use @credential.<name>, for example @credential.uber.");
        }
        if (path.Hops.Count > 1)
        {
            throw new DataResolverException(
                $"Data path '{rawPath}' has more parts after the credential name. Credential settings and secrets are server-side only and can never be read from a page — call the credential from VB6-style code instead.");
        }

        await RequireCredentialPermissionAsync(tenant, cancellationToken);

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var credential = await GetCredentialAsync(connection, path.Hops[0], cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return credential;
    }

    // ------------------------------------------------------------ walk

    /// <summary>
    /// Walks one parsed path through metadata: the root must be an
    /// object, each hop must be a field on the current object, and a
    /// lookup field moves to its target object. Every object and field
    /// on the way is permission-checked, so a checked path is a path
    /// the user may actually read. Reserved roots are checked first:
    /// @tenant is the Company Setting object (readable by any
    /// logged-in user of the tenant), @credential is handled by
    /// ResolveCredentialAsync and never walks metadata.
    /// </summary>
    private async Task<ResolvedPath> WalkAsync(TenantConnection connection, TenantContext tenant, AtPath path, CancellationToken cancellationToken)
    {
        if (string.Equals(path.Root, CredentialRoot, StringComparison.OrdinalIgnoreCase))
        {
            if (path.Hops.Count == 0)
            {
                throw new DataResolverException(
                    $"Data path '{path.Raw}' names no credential. Use @credential.<name>, for example @credential.uber.");
            }
            if (path.Hops.Count > 1)
            {
                throw new DataResolverException(
                    $"Data path '{path.Raw}' has more parts after the credential name. Credential settings and secrets are server-side only and can never be read from a page — call the credential from VB6-style code instead.");
            }
            await RequireCredentialPermissionAsync(tenant, cancellationToken);
            var credential = await GetCredentialAsync(connection, path.Hops[0], cancellationToken);
            return new ResolvedPath(path, [], null, null, null, IsTenant: false, credential);
        }

        ObjectDefinition rootObject;
        var isTenant = string.Equals(path.Root, TenantRoot, StringComparison.OrdinalIgnoreCase);
        if (isTenant)
        {
            rootObject = await store.GetObjectByApiNameAsync(connection, TenantRoot, cancellationToken)
                ?? throw new DataResolverException(
                    "Company Setting (@tenant) has not been set up in this tenant yet. Open Company Setting once first.");
        }
        else
        {
            rootObject = await store.GetObjectByApiNameAsync(connection, path.Root, cancellationToken)
                ?? throw new DataResolverException(
                    $"Object '{path.Root}' was not found in this tenant. Check the name in the Object Manager.");
            await permissions.RequireObjectReadAsync(tenant, rootObject.ApiName, cancellationToken);
        }

        var steps = new List<ResolvedStep>();
        var current = rootObject;
        FieldDefinition? leafField = null;

        foreach (var hop in path.Hops)
        {
            var field = await store.GetFieldByApiNameAsync(connection, current.Id, hop, cancellationToken)
                ?? throw new DataResolverException(
                    $"Field '{current.ApiName}.{hop}' was not found in this tenant. Check the name in the Object Manager.");

            if (!isTenant)
            {
                // Field read needs object read AND field read. The
                // tenant object is readable by any logged-in user
                // (Module 6 rule); secret fields are still never read.
                await permissions.RequireFieldReadAsync(tenant, current.ApiName, field.ApiName, cancellationToken);
            }
            if (field.IsSecret)
            {
                throw new DataResolverException(
                    $"Field '{current.ApiName}.{field.ApiName}' is secret and can never be read from a page.");
            }

            ObjectDefinition? target = null;
            if (field.Type == "lookup")
            {
                if (!field.LookupObjectId.HasValue)
                {
                    throw new DataResolverException(
                        $"Field '{current.ApiName}.{field.ApiName}' is a lookup with no target object. Fix it in the Object Manager.");
                }
                target = await store.GetObjectByIdAsync(connection, field.LookupObjectId.Value, cancellationToken)
                    ?? throw new DataResolverException(
                        $"Field '{current.ApiName}.{field.ApiName}' looks up an object that does not exist.");
            }

            steps.Add(new ResolvedStep(current, field, target));
            leafField = field;

            if (target is not null)
            {
                current = target;
            }
            else if (!string.Equals(hop, path.Hops[^1], StringComparison.Ordinal))
            {
                throw new DataResolverException(
                    $"Field '{current.ApiName}.{field.ApiName}' is not a lookup, so '{path.Raw}' cannot go any further after it. Only lookup fields lead to another object.");
            }
        }

        return new ResolvedPath(path, steps, rootObject, leafField, current, isTenant, Credential: null);
    }

    private async Task<Guid> GetTenantRecordIdAsync(TenantConnection connection, ObjectDefinition tenantObject, CancellationToken cancellationToken)
    {
        var rows = await store.ListRecordRowsAsync(connection, tenantObject.Id, [], sort: null, limit: 1, offset: 0, cancellationToken);
        var row = rows.FirstOrDefault();
        if (row.Id == Guid.Empty)
        {
            throw new DataResolverException(
                "Company Setting (@tenant) has no record in this tenant yet. Open Company Setting once first.");
        }
        return row.Id;
    }

    /// <summary>One small SELECT on named_credentials — non-secret columns only. No reference to the NamedCredentials module (it references this project).</summary>
    private static async Task<ResolvedCredential> GetCredentialAsync(TenantConnection connection, string apiName, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, api_name, label, auth_type, endpoint_url FROM named_credentials WHERE api_name = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(apiName);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DataResolverException(
                $"Named Credential '{apiName}' was not found in this tenant. Check the name in Named Credentials.");
        }
        return new ResolvedCredential(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4));
    }

    /// <summary>
    /// Reading a credential's (non-secret) descriptor needs
    /// manage_credentials — unless nobody in the tenant holds it yet
    /// (bootstrap, the same shape as manage_users, manage_objects and
    /// manage_company_setting). Using the credential for a callout is
    /// the Callout Gateway's job, with its own checks; this only
    /// decides whether the resolver may name it.
    /// </summary>
    private async Task RequireCredentialPermissionAsync(TenantContext tenant, CancellationToken cancellationToken)
    {
        var effective = await permissions.GetEffectivePermissionsAsync(tenant, cancellationToken);
        if (effective.HasSystemPermission("manage_credentials"))
        {
            return;
        }
        if (!await permissions.HasAnyManageCredentialsHolderAsync(tenant, cancellationToken))
        {
            return;
        }
        throw new PermissionDeniedException("You do not have permission to use Named Credentials.");
    }

    private static async Task<object?> ExecuteScalarAsync(TenantConnection connection, BuiltQuery query, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(query.Sql, connection.Connection, connection.Transaction);
        foreach (var parameter in query.Parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        }
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : value;
    }
}
