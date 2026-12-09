using Npgsql;
using NpgsqlTypes;
using Platform.Infrastructure;

namespace Platform.Modules.AppSwitcher;

/// <summary>
/// The rows the App Switcher reads and the registry seam the
/// Publisher (Module 3) and the Store installer (Module 5) write.
/// Every method runs inside the caller's tenant-scoped connection,
/// so RLS filters the rows even if a query forgets its tenant
/// filter. Npgsql takes $1 positional parameters only — never
/// $name.
/// </summary>
public interface IAppSwitcherStore
{
    /// <summary>Live published apps in this tenant, ordered by label.</summary>
    Task<IReadOnlyList<AppRow>> ListLiveAppsAsync(TenantConnection connection, CancellationToken cancellationToken = default);

    /// <summary>One live published app, or null when it is missing, deleted or not live.</summary>
    Task<AppRow?> GetLiveAppAsync(TenantConnection connection, Guid appId, CancellationToken cancellationToken = default);

    /// <summary>True when the app exists in this tenant and is not deleted (live or not).</summary>
    Task<bool> AppExistsAsync(TenantConnection connection, Guid appId, CancellationToken cancellationToken = default);

    /// <summary>App ids that have any app_permission rows in this tenant.</summary>
    Task<IReadOnlySet<Guid>> GetAppIdsWithPermissionRowsAsync(TenantConnection connection, CancellationToken cancellationToken = default);

    /// <summary>
    /// Registry seam (Module 3 Publisher / Module 5 Store installer):
    /// insert the app row and its settings. Throws
    /// <see cref="InvalidOperationException"/> when the slug or the
    /// name is already used in this tenant. The optional Store
    /// fields (name, publisher, source package) default to the
    /// slug / this tenant / no package, so an own app needs none
    /// of them; the Store installer passes them all.
    /// </summary>
    Task<Guid> RegisterAppAsync(
        TenantConnection connection,
        string slug,
        string label,
        string description,
        string source,
        string landingPage,
        int tokenLifetimeSeconds,
        Guid? createdBy,
        string? name = null,
        Guid? publisherTenantId = null,
        Guid? sourcePackageId = null,
        int? sourcePackageVersion = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Registry seam (Module 3 Publisher): insert the version and
    /// flip the live pointer to it in the same transaction — the old
    /// live publication becomes superseded, so rollback is flipping
    /// the pointer back. Throws <see cref="InvalidOperationException"/>
    /// when the version number is already used for this app.
    /// </summary>
    Task<(Guid VersionId, Guid PublicationId)> PublishVersionAsync(
        TenantConnection connection,
        Guid appId,
        int versionNo,
        bool isProtected,
        string definitionJson,
        string bundleUri,
        Guid? createdBy,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// One row of the unified apps registry (Modules 5 + 7), with its
/// settings and live version. Name / PublisherTenantId /
/// SourcePackageId / SourcePackageVersion / IsLive are the Module 5
/// Store columns; Slug is the Module 7 launch address.
/// </summary>
public sealed record AppRow(
    Guid Id,
    string Slug,
    string Name,
    string Label,
    string Description,
    string Source,
    Guid? PublisherTenantId,
    Guid? SourcePackageId,
    int? SourcePackageVersion,
    bool IsLive,
    string LandingPage,
    int TokenLifetimeSeconds,
    Guid LiveVersionId);

public sealed class DbAppSwitcherStore : IAppSwitcherStore
{
    private const string LiveAppsSql =
        """
        SELECT a.id, a.slug, a.name, a.label, a.description, a.source,
               a.publisher_tenant_id, a.source_package_id, a.source_package_version, a.is_live,
               s.landing_page, s.token_lifetime_seconds, p.version_id
        FROM apps a
        JOIN app_settings s ON s.tenant_id = a.tenant_id AND s.app_id = a.id
        JOIN app_publications p ON p.tenant_id = a.tenant_id AND p.app_id = a.id AND p.is_live
        WHERE NOT a.is_deleted
        """;

    public async Task<IReadOnlyList<AppRow>> ListLiveAppsAsync(TenantConnection connection, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(LiveAppsSql + " ORDER BY a.label", connection.Connection, connection.Transaction);
        var apps = new List<AppRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            apps.Add(ReadAppRow(reader));
        }
        return apps;
    }

    public async Task<AppRow?> GetLiveAppAsync(TenantConnection connection, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            LiveAppsSql + " AND a.id = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(appId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAppRow(reader) : null;
    }

    public async Task<bool> AppExistsAsync(TenantConnection connection, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT COUNT(*) FROM apps WHERE id = $1 AND NOT is_deleted",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(appId);
        var count = await command.ExecuteScalarAsync(cancellationToken);
        return count is long c && c > 0;
    }

    public async Task<IReadOnlySet<Guid>> GetAppIdsWithPermissionRowsAsync(TenantConnection connection, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT DISTINCT app_id FROM app_permissions",
            connection.Connection, connection.Transaction);
        var ids = new HashSet<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetGuid(0));
        }
        return ids;
    }

    public async Task<Guid> RegisterAppAsync(
        TenantConnection connection,
        string slug,
        string label,
        string description,
        string source,
        string landingPage,
        int tokenLifetimeSeconds,
        Guid? createdBy,
        string? name = null,
        Guid? publisherTenantId = null,
        Guid? sourcePackageId = null,
        int? sourcePackageVersion = null,
        CancellationToken cancellationToken = default)
    {
        var appId = Guid.NewGuid();
        // An own app has no separate machine name: it is the slug.
        // A Store-installed app passes its package name.
        var appName = string.IsNullOrWhiteSpace(name) ? slug : name;
        try
        {
            await using var app = new NpgsqlCommand(
                """
                INSERT INTO apps (tenant_id, id, slug, name, label, description, source,
                                  publisher_tenant_id, source_package_id, source_package_version, created_by)
                VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
                """,
                connection.Connection, connection.Transaction);
            app.Parameters.AddWithValue(appId);
            app.Parameters.AddWithValue(slug);
            app.Parameters.AddWithValue(appName);
            app.Parameters.AddWithValue(label);
            app.Parameters.AddWithValue(description);
            app.Parameters.AddWithValue(source);
            app.Parameters.AddWithValue(publisherTenantId.HasValue ? publisherTenantId.Value : DBNull.Value);
            app.Parameters.AddWithValue(sourcePackageId.HasValue ? sourcePackageId.Value : DBNull.Value);
            app.Parameters.AddWithValue(sourcePackageVersion.HasValue ? sourcePackageVersion.Value : DBNull.Value);
            app.Parameters.AddWithValue(createdBy.HasValue ? createdBy.Value : DBNull.Value);
            await app.ExecuteNonQueryAsync(cancellationToken);

            await using var settings = new NpgsqlCommand(
                """
                INSERT INTO app_settings (tenant_id, app_id, landing_page, token_lifetime_seconds)
                VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3)
                """,
                connection.Connection, connection.Transaction);
            settings.Parameters.AddWithValue(appId);
            settings.Parameters.AddWithValue(landingPage);
            settings.Parameters.AddWithValue(tokenLifetimeSeconds);
            await settings.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            throw new InvalidOperationException("An app with this slug or name already exists in this tenant.", ex);
        }
        return appId;
    }

    public async Task<(Guid VersionId, Guid PublicationId)> PublishVersionAsync(
        TenantConnection connection,
        Guid appId,
        int versionNo,
        bool isProtected,
        string definitionJson,
        string bundleUri,
        Guid? createdBy,
        CancellationToken cancellationToken = default)
    {
        var versionId = Guid.NewGuid();
        var publicationId = Guid.NewGuid();
        try
        {
            await using var version = new NpgsqlCommand(
                """
                INSERT INTO app_versions (tenant_id, id, app_id, version_no, is_protected, definition, created_by)
                VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3, $4, $5::jsonb, $6)
                """,
                connection.Connection, connection.Transaction);
            version.Parameters.AddWithValue(versionId);
            version.Parameters.AddWithValue(appId);
            version.Parameters.AddWithValue(versionNo);
            version.Parameters.AddWithValue(isProtected);
            version.Parameters.AddWithValue(NpgsqlDbType.Jsonb, definitionJson);
            version.Parameters.AddWithValue(createdBy.HasValue ? createdBy.Value : DBNull.Value);
            await version.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            throw new InvalidOperationException("This app already has a version with this number.", ex);
        }

        // Flip the live pointer: the old live publication becomes
        // superseded, and the new one goes live, in the same
        // transaction. Rollback is flipping it back.
        await using var supersede = new NpgsqlCommand(
            "UPDATE app_publications SET is_live = false, status = 'superseded' WHERE app_id = $1 AND is_live",
            connection.Connection, connection.Transaction);
        supersede.Parameters.AddWithValue(appId);
        await supersede.ExecuteNonQueryAsync(cancellationToken);

        await using var publication = new NpgsqlCommand(
            """
            INSERT INTO app_publications (tenant_id, id, app_id, version_id, bundle_uri, status, is_live)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3, $4, 'live', true)
            """,
            connection.Connection, connection.Transaction);
        publication.Parameters.AddWithValue(publicationId);
        publication.Parameters.AddWithValue(appId);
        publication.Parameters.AddWithValue(versionId);
        publication.Parameters.AddWithValue(bundleUri);
        await publication.ExecuteNonQueryAsync(cancellationToken);

        // Keep the Module 5 app-level live flag in step: this app
        // now has a live publication. The Switcher still lists from
        // app_publications, never from this flag alone.
        await using var markLive = new NpgsqlCommand(
            "UPDATE apps SET is_live = true, updated_at = now() WHERE id = $1",
            connection.Connection, connection.Transaction);
        markLive.Parameters.AddWithValue(appId);
        await markLive.ExecuteNonQueryAsync(cancellationToken);

        return (versionId, publicationId);
    }

    private static AppRow ReadAppRow(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetGuid(6),
        reader.IsDBNull(7) ? null : reader.GetGuid(7),
        reader.IsDBNull(8) ? null : reader.GetInt32(8),
        reader.GetBoolean(9),
        reader.GetString(10),
        reader.GetInt32(11),
        reader.GetGuid(12));
}
