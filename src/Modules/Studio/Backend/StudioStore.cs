using System.Text.Json;
using Npgsql;
using Platform.Infrastructure;

namespace Platform.Modules.Studio;

/// <summary>
/// Raw SQL for App Studio. The app row, its versions and its settings
/// live in the shared registry tables (apps, app_versions,
/// app_settings — migration 006), which the Store and App Switcher
/// also use; Studio only ever touches its own apps, and only through
/// this store. The publish jobs and the custom-permission definitions
/// are Studio's own tables (migration 010).
/// Tenant tables take the tenant id as an explicit parameter on every
/// read and write: RLS on the tenant-scoped connection is the second
/// line of defence, but local dev runs the API as the postgres
/// superuser, which bypasses RLS — an unfiltered query would then see
/// another tenant's apps.
/// </summary>
public interface IStudioStore
{
    // ------------------------------------------------------------ apps (006 registry)
    Task<StudioApp?> GetAppByIdAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default);
    Task<StudioApp?> GetAppBySlugAsync(TenantConnection connection, Guid tenantId, string slug, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StudioApp>> ListAppsAsync(TenantConnection connection, Guid tenantId, CancellationToken cancellationToken = default);
    Task<Guid> CreateAppAsync(TenantConnection connection, Guid tenantId, string name, string slug, string label, Guid? createdBy, CancellationToken cancellationToken = default);
    Task SetAppSettingsAsync(TenantConnection connection, Guid tenantId, Guid appId, string landingPageId, int tokenLifetimeSeconds, CancellationToken cancellationToken = default);
    Task SetAppLandingPageAsync(TenantConnection connection, Guid tenantId, Guid appId, string landingPageId, CancellationToken cancellationToken = default);
    Task SetAppTokenLifetimeAsync(TenantConnection connection, Guid tenantId, Guid appId, int tokenLifetimeSeconds, CancellationToken cancellationToken = default);

    // ------------------------------------------------------------ versions (006 app_versions)
    Task<StudioVersion?> GetVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, int versionNo, CancellationToken cancellationToken = default);
    Task<StudioVersion?> GetLatestVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StudioVersion>> ListVersionsAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default);
    Task<int> GetMaxVersionNoAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default);
    Task<int> CountNonProtectedVersionsAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default);
    Task<StudioVersion?> GetLowestNonProtectedVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default);
    Task<Guid> CreateVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, int versionNo, bool isProtected, string designJson, Guid? createdBy, CancellationToken cancellationToken = default);
    Task DeleteVersionAsync(TenantConnection connection, Guid tenantId, Guid versionId, CancellationToken cancellationToken = default);

    // ------------------------------------------------------------ publish jobs (010)
    Task<PublishJob> CreatePublishJobAsync(TenantConnection connection, Guid tenantId, Guid appId, int versionNo, Guid versionId, CancellationToken cancellationToken = default);
    Task<PublishJob?> GetPublishJobAsync(TenantConnection connection, Guid tenantId, Guid jobId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PublishJob>> ListPublishJobsAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims one queued publish job for the in-process publisher:
    /// queued -&gt; running, in the same statement, so two workers can
    /// never run the same job. Returns null when nothing is queued.
    /// The caller must commit the connection, or the claim rolls back.
    /// </summary>
    Task<PublishJob?> ClaimQueuedPublishJobAsync(TenantConnection connection, Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>Marks a claimed job succeeded or failed, with its error and bundle address.</summary>
    Task UpdatePublishJobAsync(TenantConnection connection, Guid tenantId, Guid jobId, string status, string? error, string bundleUri, CancellationToken cancellationToken = default);

    /// <summary>
    /// Flips the database live pointer to an already-saved version:
    /// the old live publication becomes superseded and a new live
    /// publication points at this version, in one transaction. Only
    /// called after the build has passed, so a version can never go
    /// live before the build finishes. (The App Switcher lists live
    /// apps from app_publications.)
    /// </summary>
    Task PublishVersionLiveAsync(TenantConnection connection, Guid tenantId, Guid appId, Guid versionId, string bundleUri, CancellationToken cancellationToken = default);

    // ------------------------------------------------------------ custom permissions (010)
    Task<IReadOnlyList<AppCustomPermission>> ListCustomPermissionsAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default);
    Task DefineCustomPermissionAsync(TenantConnection connection, Guid tenantId, Guid appId, string name, string description, CancellationToken cancellationToken = default);
    Task DeleteCustomPermissionAsync(TenantConnection connection, Guid tenantId, Guid appId, string name, CancellationToken cancellationToken = default);
}

public sealed class DbStudioStore : IStudioStore
{
    private const string AppColumns =
        "a.id, a.name, a.slug, a.label, COALESCE(s.landing_page, ''), COALESCE(s.token_lifetime_seconds, 14400), a.is_live, a.created_at";

    private static StudioApp ReadApp(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetInt32(5) / 3600,
        reader.GetBoolean(6),
        reader.GetFieldValue<DateTimeOffset>(7));

    private static StudioVersion ReadVersion(NpgsqlDataReader reader)
    {
        var hasPublication = !reader.IsDBNull(7);
        var isLive = hasPublication && reader.GetBoolean(7);
        var status = !hasPublication ? "draft" : isLive ? "live" : "published";
        return new StudioVersion(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetInt32(2),
            reader.GetBoolean(3),
            status,
            JsonSerializer.Deserialize<JsonElement>(reader.GetString(4)),
            reader.IsDBNull(5) ? null : reader.GetGuid(5),
            reader.GetFieldValue<DateTimeOffset>(6));
    }

    private static PublishJob ReadJob(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetInt32(2),
        reader.GetGuid(3),
        reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.GetString(6),
        reader.GetFieldValue<DateTimeOffset>(7),
        reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
        reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9));

    // ------------------------------------------------------------ apps

    public async Task<StudioApp?> GetAppByIdAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {AppColumns} FROM apps a LEFT JOIN app_settings s ON s.tenant_id = a.tenant_id AND s.app_id = a.id WHERE a.id = @id AND a.tenant_id = @tenantId",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@id", appId);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadApp(reader) : null;
    }

    public async Task<StudioApp?> GetAppBySlugAsync(TenantConnection connection, Guid tenantId, string slug, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {AppColumns} FROM apps a LEFT JOIN app_settings s ON s.tenant_id = a.tenant_id AND s.app_id = a.id WHERE a.slug = @slug AND a.tenant_id = @tenantId",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@slug", slug);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadApp(reader) : null;
    }

    public async Task<IReadOnlyList<StudioApp>> ListAppsAsync(TenantConnection connection, Guid tenantId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {AppColumns} FROM apps a LEFT JOIN app_settings s ON s.tenant_id = a.tenant_id AND s.app_id = a.id WHERE a.tenant_id = @tenantId AND NOT a.is_deleted ORDER BY a.label",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        var result = new List<StudioApp>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadApp(reader));
        }
        return result;
    }

    public async Task<Guid> CreateAppAsync(TenantConnection connection, Guid tenantId, string name, string slug, string label, Guid? createdBy, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO apps (tenant_id, id, slug, name, label, source, publisher_tenant_id, created_by)
            VALUES (@tenantId, @id, @slug, @name, @label, 'own', @tenantId, @createdBy)
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@slug", slug);
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.AddWithValue("@label", label);
        command.Parameters.AddWithValue("@createdBy", createdBy ?? (object)DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return id;
    }

    public async Task SetAppSettingsAsync(TenantConnection connection, Guid tenantId, Guid appId, string landingPageId, int tokenLifetimeSeconds, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO app_settings (tenant_id, app_id, landing_page, token_lifetime_seconds)
            VALUES (@tenantId, @appId, @landingPage, @tokenLifetimeSeconds)
            ON CONFLICT (tenant_id, app_id) DO UPDATE
                SET landing_page = EXCLUDED.landing_page,
                    token_lifetime_seconds = EXCLUDED.token_lifetime_seconds,
                    updated_at = now()
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@appId", appId);
        command.Parameters.AddWithValue("@landingPage", landingPageId);
        command.Parameters.AddWithValue("@tokenLifetimeSeconds", tokenLifetimeSeconds);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetAppLandingPageAsync(TenantConnection connection, Guid tenantId, Guid appId, string landingPageId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE app_settings SET landing_page = @landingPage, updated_at = now() WHERE tenant_id = @tenantId AND app_id = @appId",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@landingPage", landingPageId);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@appId", appId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetAppTokenLifetimeAsync(TenantConnection connection, Guid tenantId, Guid appId, int tokenLifetimeSeconds, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE app_settings SET token_lifetime_seconds = @tokenLifetimeSeconds, updated_at = now() WHERE tenant_id = @tenantId AND app_id = @appId",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tokenLifetimeSeconds", tokenLifetimeSeconds);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@appId", appId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // ------------------------------------------------------------ versions

    private const string VersionColumns =
        "v.id, v.app_id, v.version_no, v.is_protected, v.definition::text, v.created_by, v.created_at, p.is_live";

    private const string VersionFrom =
        "FROM app_versions v LEFT JOIN LATERAL (SELECT is_live FROM app_publications WHERE tenant_id = v.tenant_id AND version_id = v.id ORDER BY published_at DESC LIMIT 1) p ON true";

    public async Task<StudioVersion?> GetVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, int versionNo, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {VersionColumns} {VersionFrom} WHERE v.tenant_id = @tenantId AND v.app_id = @appId AND v.version_no = @versionNo",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@appId", appId);
        command.Parameters.AddWithValue("@versionNo", versionNo);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadVersion(reader) : null;
    }

    public async Task<StudioVersion?> GetLatestVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {VersionColumns} {VersionFrom} WHERE v.tenant_id = @tenantId AND v.app_id = @appId ORDER BY v.version_no DESC LIMIT 1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@appId", appId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadVersion(reader) : null;
    }

    public async Task<IReadOnlyList<StudioVersion>> ListVersionsAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {VersionColumns} {VersionFrom} WHERE v.tenant_id = @tenantId AND v.app_id = @appId ORDER BY v.version_no",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@appId", appId);
        var result = new List<StudioVersion>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadVersion(reader));
        }
        return result;
    }

    public async Task<int> GetMaxVersionNoAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT COALESCE(MAX(version_no), -1) FROM app_versions WHERE tenant_id = @tenantId AND app_id = @appId",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@appId", appId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(value);
    }

    public async Task<int> CountNonProtectedVersionsAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT COUNT(*) FROM app_versions WHERE tenant_id = @tenantId AND app_id = @appId AND NOT is_protected",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@appId", appId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(value);
    }

    public async Task<StudioVersion?> GetLowestNonProtectedVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {VersionColumns} {VersionFrom} WHERE v.tenant_id = @tenantId AND v.app_id = @appId AND NOT v.is_protected ORDER BY v.version_no ASC LIMIT 1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@appId", appId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadVersion(reader) : null;
    }

    public async Task<Guid> CreateVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, int versionNo, bool isProtected, string designJson, Guid? createdBy, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO app_versions (tenant_id, id, app_id, version_no, is_protected, definition, created_by)
            VALUES (@tenantId, @id, @appId, @versionNo, @isProtected, @definition::jsonb, @createdBy)
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@appId", appId);
        command.Parameters.AddWithValue("@versionNo", versionNo);
        command.Parameters.AddWithValue("@isProtected", isProtected);
        command.Parameters.AddWithValue("@definition", designJson);
        command.Parameters.AddWithValue("@createdBy", createdBy ?? (object)DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return id;
    }

    public async Task DeleteVersionAsync(TenantConnection connection, Guid tenantId, Guid versionId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "DELETE FROM app_versions WHERE tenant_id = @tenantId AND id = @versionId",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@versionId", versionId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // ------------------------------------------------------------ publish jobs

    public async Task<PublishJob> CreatePublishJobAsync(TenantConnection connection, Guid tenantId, Guid appId, int versionNo, Guid versionId, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO studio_publish_jobs (tenant_id, id, app_id, version_no, version_id, status)
            VALUES (@tenantId, @id, @appId, @versionNo, @versionId, 'queued')
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@appId", appId);
        command.Parameters.AddWithValue("@versionNo", versionNo);
        command.Parameters.AddWithValue("@versionId", versionId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        var job = await GetPublishJobAsync(connection, tenantId, id, cancellationToken);
        return job!;
    }

    public async Task<PublishJob?> GetPublishJobAsync(TenantConnection connection, Guid tenantId, Guid jobId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, app_id, version_no, version_id, status, error, bundle_uri, created_at, started_at, finished_at FROM studio_publish_jobs WHERE tenant_id = @tenantId AND id = @id",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@id", jobId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadJob(reader) : null;
    }

    public async Task<IReadOnlyList<PublishJob>> ListPublishJobsAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, app_id, version_no, version_id, status, error, bundle_uri, created_at, started_at, finished_at FROM studio_publish_jobs WHERE tenant_id = @tenantId AND app_id = @appId ORDER BY created_at DESC",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@appId", appId);
        var result = new List<PublishJob>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadJob(reader));
        }
        return result;
    }

    public async Task<PublishJob?> ClaimQueuedPublishJobAsync(TenantConnection connection, Guid tenantId, CancellationToken cancellationToken = default)
    {
        // Two steps in one transaction: lock the oldest queued job
        // (SKIP LOCKED means a second worker claiming at the same
        // moment skips this row instead of waiting on it), then flip
        // it to running. The row stays locked until the caller
        // commits, so a job can never run twice.
        Guid? jobId;
        await using (var pick = new NpgsqlCommand(
            """
            SELECT id FROM studio_publish_jobs
            WHERE tenant_id = @tenantId AND status = 'queued'
            ORDER BY created_at ASC LIMIT 1 FOR UPDATE SKIP LOCKED
            """,
            connection.Connection, connection.Transaction))
        {
            pick.Parameters.AddWithValue("@tenantId", tenantId);
            var value = await pick.ExecuteScalarAsync(cancellationToken);
            jobId = value is Guid id ? id : null;
        }

        if (jobId is null)
        {
            return null;
        }

        await using var claim = new NpgsqlCommand(
            """
            UPDATE studio_publish_jobs SET status = 'running', started_at = now()
            WHERE tenant_id = @tenantId AND id = @id
            RETURNING id, app_id, version_no, version_id, status, error, bundle_uri, created_at, started_at, finished_at
            """,
            connection.Connection, connection.Transaction);
        claim.Parameters.AddWithValue("@tenantId", tenantId);
        claim.Parameters.AddWithValue("@id", jobId.Value);
        await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadJob(reader) : null;
    }

    public async Task UpdatePublishJobAsync(TenantConnection connection, Guid tenantId, Guid jobId, string status, string? error, string bundleUri, CancellationToken cancellationToken = default)
    {
        if (status is not ("succeeded" or "failed"))
        {
            throw new ArgumentException("A finished publish job is succeeded or failed.", nameof(status));
        }

        await using var command = new NpgsqlCommand(
            """
            UPDATE studio_publish_jobs
            SET status = @status, error = @error, bundle_uri = @bundleUri, finished_at = now()
            WHERE tenant_id = @tenantId AND id = @id
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@error", error ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@bundleUri", bundleUri);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@id", jobId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task PublishVersionLiveAsync(TenantConnection connection, Guid tenantId, Guid appId, Guid versionId, string bundleUri, CancellationToken cancellationToken = default)
    {
        // Same live flip as the App Switcher seam, but for a version
        // that already exists (Studio saved it): supersede the old live
        // publication, insert the new live one, mark the app live.
        // The partial unique index allows at most one live publication
        // per app, so this cannot leave two versions live.
        await using var supersede = new NpgsqlCommand(
            "UPDATE app_publications SET is_live = false, status = 'superseded' WHERE tenant_id = @tenantId AND app_id = @appId AND is_live",
            connection.Connection, connection.Transaction);
        supersede.Parameters.AddWithValue("@tenantId", tenantId);
        supersede.Parameters.AddWithValue("@appId", appId);
        await supersede.ExecuteNonQueryAsync(cancellationToken);

        await using var publication = new NpgsqlCommand(
            """
            INSERT INTO app_publications (tenant_id, id, app_id, version_id, bundle_uri, status, is_live)
            VALUES (@tenantId, @id, @appId, @versionId, @bundleUri, 'live', true)
            """,
            connection.Connection, connection.Transaction);
        publication.Parameters.AddWithValue("@tenantId", tenantId);
        publication.Parameters.AddWithValue("@id", Guid.NewGuid());
        publication.Parameters.AddWithValue("@appId", appId);
        publication.Parameters.AddWithValue("@versionId", versionId);
        publication.Parameters.AddWithValue("@bundleUri", bundleUri);
        await publication.ExecuteNonQueryAsync(cancellationToken);

        await using var markLive = new NpgsqlCommand(
            "UPDATE apps SET is_live = true, updated_at = now() WHERE tenant_id = @tenantId AND id = @appId",
            connection.Connection, connection.Transaction);
        markLive.Parameters.AddWithValue("@tenantId", tenantId);
        markLive.Parameters.AddWithValue("@appId", appId);
        await markLive.ExecuteNonQueryAsync(cancellationToken);
    }

    // ------------------------------------------------------------ custom permissions

    public async Task<IReadOnlyList<AppCustomPermission>> ListCustomPermissionsAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT app_id, name, description, created_at FROM studio_app_custom_permissions WHERE tenant_id = @tenantId AND app_id = @appId ORDER BY name",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@appId", appId);
        var result = new List<AppCustomPermission>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new AppCustomPermission(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetFieldValue<DateTimeOffset>(3)));
        }
        return result;
    }

    public async Task DefineCustomPermissionAsync(TenantConnection connection, Guid tenantId, Guid appId, string name, string description, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO studio_app_custom_permissions (tenant_id, app_id, name, description)
            VALUES (@tenantId, @appId, @name, @description)
            ON CONFLICT (tenant_id, app_id, name) DO UPDATE SET description = EXCLUDED.description
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@appId", appId);
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.AddWithValue("@description", description);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteCustomPermissionAsync(TenantConnection connection, Guid tenantId, Guid appId, string name, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "DELETE FROM studio_app_custom_permissions WHERE tenant_id = @tenantId AND app_id = @appId AND name = @name",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        command.Parameters.AddWithValue("@appId", appId);
        command.Parameters.AddWithValue("@name", name);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
