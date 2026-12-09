using System.Text.Json;
using Npgsql;
using Platform.Infrastructure;

namespace Platform.Modules.Store;

/// <summary>
/// Raw SQL for the Store. Tenant tables (apps, app_versions,
/// app_publications) take the tenant id as an explicit parameter on
/// every read and write: RLS on the tenant-scoped connection is the
/// second line of defence, but local dev runs the API as the postgres
/// superuser, which bypasses RLS — an unfiltered query would then see
/// another tenant's apps. app_settings holds landing_page and
/// token_lifetime_seconds (006 registry); the package tables are global (no RLS), so
/// any tenant connection can read them; a tenant still only ever
/// writes packages they publish themselves.
/// </summary>
public interface IStoreStore
{
    // ------------------------------------------------------------ packages (global)
    Task<StorePackage?> GetPackageByIdAsync(TenantConnection connection, Guid packageId, CancellationToken cancellationToken = default);
    Task<StorePackage?> GetPackageByNameAsync(TenantConnection connection, string name, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StorePackage>> ListPackagesAsync(TenantConnection connection, CancellationToken cancellationToken = default);
    Task<Guid> CreatePackageAsync(TenantConnection connection, string name, string label, string description, Guid publisherTenantId, string publisherName, CancellationToken cancellationToken = default);
    Task SetPackageListedAsync(TenantConnection connection, Guid packageId, bool isListed, CancellationToken cancellationToken = default);

    Task<StorePackageVersion?> GetPackageVersionAsync(TenantConnection connection, Guid packageId, int versionNo, CancellationToken cancellationToken = default);
    Task<StorePackageVersion?> GetLatestPackageVersionAsync(TenantConnection connection, Guid packageId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StorePackageVersion>> ListPackageVersionsAsync(TenantConnection connection, Guid packageId, CancellationToken cancellationToken = default);
    Task<Guid> CreatePackageVersionAsync(TenantConnection connection, Guid packageId, int versionNo, string definitionJson, Guid? createdBy, CancellationToken cancellationToken = default);

    // ------------------------------------------------------------ tenant apps
    Task<TenantApp?> GetAppByIdAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default);
    Task<TenantApp?> GetAppBySourceAsync(TenantConnection connection, Guid tenantId, Guid packageId, int packageVersionNo, CancellationToken cancellationToken = default);
    Task<TenantApp?> GetAppByNameAsync(TenantConnection connection, Guid tenantId, string name, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TenantApp>> ListAppsAsync(TenantConnection connection, Guid tenantId, CancellationToken cancellationToken = default);
    Task<Guid> CreateAppAsync(TenantConnection connection, Guid tenantId, string name, string label, Guid? publisherTenantId, Guid? sourcePackageId, int? sourcePackageVersion, string landingPage, int tokenLifetimeSeconds, CancellationToken cancellationToken = default);
    Task UpdateAppSourceVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, int sourcePackageVersion, CancellationToken cancellationToken = default);

    Task<AppVersion?> GetAppVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, int versionNo, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AppVersion>> ListAppVersionsAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default);
    Task<int> GetMaxVersionNoAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default);
    Task<int> CountNonProtectedVersionsAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default);
    Task<AppVersion?> GetLowestNonProtectedVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default);
    Task<Guid> CreateAppVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, int versionNo, bool isProtected, string definitionJson, Guid? createdBy, CancellationToken cancellationToken = default);
    Task DeleteAppVersionAsync(TenantConnection connection, Guid tenantId, Guid versionId, CancellationToken cancellationToken = default);

    Task<Guid> CreatePublicationAsync(TenantConnection connection, Guid tenantId, Guid appId, Guid versionId, string status, bool isLive, CancellationToken cancellationToken = default);
    Task<AppPublication?> GetLivePublicationAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default);
}

public sealed class DbStoreStore : IStoreStore
{
    // ------------------------------------------------------------ packages

    public async Task<StorePackage?> GetPackageByIdAsync(TenantConnection connection, Guid packageId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, name, label, description, publisher_tenant_id, publisher_name, is_listed, created_at FROM store_packages WHERE id = @id",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@id", packageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadPackage(reader) : null;
    }

    public async Task<StorePackage?> GetPackageByNameAsync(TenantConnection connection, string name, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, name, label, description, publisher_tenant_id, publisher_name, is_listed, created_at FROM store_packages WHERE name = @name",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@name", name);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadPackage(reader) : null;
    }

    public async Task<IReadOnlyList<StorePackage>> ListPackagesAsync(TenantConnection connection, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, name, label, description, publisher_tenant_id, publisher_name, is_listed, created_at FROM store_packages WHERE is_listed ORDER BY label",
            connection.Connection, connection.Transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<StorePackage>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadPackage(reader));
        }
        return result;
    }

    public async Task<Guid> CreatePackageAsync(TenantConnection connection, string name, string label, string description, Guid publisherTenantId, string publisherName, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        await using var command = new NpgsqlCommand(
            "INSERT INTO store_packages (id, name, label, description, publisher_tenant_id, publisher_name) VALUES (@id, @name, @label, @description, @publisherTenantId, @publisherName)",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.AddWithValue("@label", label);
        command.Parameters.AddWithValue("@description", description);
        command.Parameters.AddWithValue("@publisherTenantId", publisherTenantId);
        command.Parameters.AddWithValue("@publisherName", publisherName);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return id;
    }

    public async Task SetPackageListedAsync(TenantConnection connection, Guid packageId, bool isListed, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE store_packages SET is_listed = @isListed, updated_at = now() WHERE id = @id",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@isListed", isListed);
        command.Parameters.AddWithValue("@id", packageId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<StorePackageVersion?> GetPackageVersionAsync(TenantConnection connection, Guid packageId, int versionNo, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, package_id, version_no, definition, created_by, created_at FROM store_package_versions WHERE package_id = @packageId AND version_no = @versionNo",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@packageId", packageId);
        command.Parameters.AddWithValue("@versionNo", versionNo);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadPackageVersion(reader) : null;
    }

    public async Task<StorePackageVersion?> GetLatestPackageVersionAsync(TenantConnection connection, Guid packageId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, package_id, version_no, definition, created_by, created_at FROM store_package_versions WHERE package_id = @packageId ORDER BY version_no DESC LIMIT 1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@packageId", packageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadPackageVersion(reader) : null;
    }

    public async Task<IReadOnlyList<StorePackageVersion>> ListPackageVersionsAsync(TenantConnection connection, Guid packageId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, package_id, version_no, definition, created_by, created_at FROM store_package_versions WHERE package_id = @packageId ORDER BY version_no",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@packageId", packageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<StorePackageVersion>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadPackageVersion(reader));
        }
        return result;
    }

    public async Task<Guid> CreatePackageVersionAsync(TenantConnection connection, Guid packageId, int versionNo, string definitionJson, Guid? createdBy, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        await using var command = new NpgsqlCommand(
            "INSERT INTO store_package_versions (id, package_id, version_no, definition, created_by) VALUES (@id, @packageId, @versionNo, @definition::jsonb, @createdBy)",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@packageId", packageId);
        command.Parameters.AddWithValue("@versionNo", versionNo);
        command.Parameters.AddWithValue("@definition", definitionJson);
        command.Parameters.AddWithValue("@createdBy", createdBy ?? (object)DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return id;
    }

    // ------------------------------------------------------------ tenant apps

    public async Task<TenantApp?> GetAppByIdAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT a.id, a.name, a.label, a.publisher_tenant_id, a.source_package_id, a.source_package_version, a.is_live, COALESCE(s.landing_page, ''), COALESCE(s.token_lifetime_seconds, 14400), a.created_at FROM apps a LEFT JOIN app_settings s ON s.tenant_id = a.tenant_id AND s.app_id = a.id WHERE a.id = @id AND a.tenant_id = @tenantId",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@id", appId);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadApp(reader) : null;
    }

    public async Task<TenantApp?> GetAppBySourceAsync(TenantConnection connection, Guid tenantId, Guid packageId, int packageVersionNo, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT a.id, a.name, a.label, a.publisher_tenant_id, a.source_package_id, a.source_package_version, a.is_live, COALESCE(s.landing_page, ''), COALESCE(s.token_lifetime_seconds, 14400), a.created_at FROM apps a LEFT JOIN app_settings s ON s.tenant_id = a.tenant_id AND s.app_id = a.id WHERE a.source_package_id = @packageId AND a.source_package_version = @versionNo AND a.tenant_id = @tenantId",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@packageId", packageId);
        command.Parameters.AddWithValue("@versionNo", packageVersionNo);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadApp(reader) : null;
    }

    public async Task<TenantApp?> GetAppByNameAsync(TenantConnection connection, Guid tenantId, string name, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT a.id, a.name, a.label, a.publisher_tenant_id, a.source_package_id, a.source_package_version, a.is_live, COALESCE(s.landing_page, ''), COALESCE(s.token_lifetime_seconds, 14400), a.created_at FROM apps a LEFT JOIN app_settings s ON s.tenant_id = a.tenant_id AND s.app_id = a.id WHERE a.name = @name AND a.tenant_id = @tenantId",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadApp(reader) : null;
    }

    public async Task<IReadOnlyList<TenantApp>> ListAppsAsync(TenantConnection connection, Guid tenantId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT a.id, a.name, a.label, a.publisher_tenant_id, a.source_package_id, a.source_package_version, a.is_live, COALESCE(s.landing_page, ''), COALESCE(s.token_lifetime_seconds, 14400), a.created_at FROM apps a LEFT JOIN app_settings s ON s.tenant_id = a.tenant_id AND s.app_id = a.id WHERE a.tenant_id = @tenantId ORDER BY a.label",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<TenantApp>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadApp(reader));
        }
        return result;
    }

    public async Task<Guid> CreateAppAsync(TenantConnection connection, Guid tenantId, string name, string label, Guid? publisherTenantId, Guid? sourcePackageId, int? sourcePackageVersion, string landingPage, int tokenLifetimeSeconds, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        // Unified registry (006): slug is the launch address and is
        // NOT NULL, so derive it from the package name the same way
        // 006 backfills it; landing_page / token_lifetime_seconds
        // live in app_settings, not on apps.
        var slug = Slugify(name);
        await using var command = new NpgsqlCommand(
            "INSERT INTO apps (tenant_id, id, slug, name, label, description, source, publisher_tenant_id, source_package_id, source_package_version) VALUES (@tenantId, @id, @slug, @name, @label, '', 'store', @publisherTenantId, @sourcePackageId, @sourcePackageVersion)",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@slug", slug);
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.AddWithValue("@label", label);
        command.Parameters.AddWithValue("@publisherTenantId", publisherTenantId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@sourcePackageId", sourcePackageId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@sourcePackageVersion", sourcePackageVersion ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await using var settings = new NpgsqlCommand(
            "INSERT INTO app_settings (tenant_id, app_id, landing_page, token_lifetime_seconds) VALUES (@tenantId, @id, @landingPage, @tokenLifetimeSeconds)",
            connection.Connection, connection.Transaction);
        settings.Parameters.AddWithValue("@tenantId", tenantId);
        settings.Parameters.AddWithValue("@id", id);
        settings.Parameters.AddWithValue("@landingPage", landingPage);
        settings.Parameters.AddWithValue("@tokenLifetimeSeconds", tokenLifetimeSeconds);
        await settings.ExecuteNonQueryAsync(cancellationToken);
        return id;
    }

    public async Task UpdateAppSourceVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, int sourcePackageVersion, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE apps SET source_package_version = @versionNo, updated_at = now() WHERE a.id = @id AND a.tenant_id = @tenantId",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@versionNo", sourcePackageVersion);
        command.Parameters.AddWithValue("@id", appId);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<AppVersion?> GetAppVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, int versionNo, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, app_id, version_no, is_protected, definition, created_by, created_at FROM app_versions WHERE app_id = @appId AND version_no = @versionNo AND tenant_id = @tenantId",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@appId", appId);
        command.Parameters.AddWithValue("@versionNo", versionNo);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAppVersion(reader) : null;
    }

    public async Task<IReadOnlyList<AppVersion>> ListAppVersionsAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, app_id, version_no, is_protected, definition, created_by, created_at FROM app_versions WHERE app_id = @appId AND tenant_id = @tenantId ORDER BY version_no",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@appId", appId);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<AppVersion>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadAppVersion(reader));
        }
        return result;
    }

    public async Task<int> GetMaxVersionNoAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT COALESCE(MAX(version_no), -1) FROM app_versions WHERE app_id = @appId AND tenant_id = @tenantId",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@appId", appId);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is int max ? max : -1;
    }

    public async Task<int> CountNonProtectedVersionsAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT COUNT(*) FROM app_versions WHERE app_id = @appId AND NOT is_protected AND tenant_id = @tenantId",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@appId", appId);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is long count ? (int)count : 0;
    }

    public async Task<AppVersion?> GetLowestNonProtectedVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, app_id, version_no, is_protected, definition, created_by, created_at FROM app_versions WHERE app_id = @appId AND NOT is_protected AND tenant_id = @tenantId ORDER BY version_no LIMIT 1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@appId", appId);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAppVersion(reader) : null;
    }

    public async Task<Guid> CreateAppVersionAsync(TenantConnection connection, Guid tenantId, Guid appId, int versionNo, bool isProtected, string definitionJson, Guid? createdBy, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        await using var command = new NpgsqlCommand(
            "INSERT INTO app_versions (tenant_id, id, app_id, version_no, is_protected, definition, created_by) VALUES (@tenantId, @id, @appId, @versionNo, @isProtected, @definition::jsonb, @createdBy)",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@appId", appId);
        command.Parameters.AddWithValue("@versionNo", versionNo);
        command.Parameters.AddWithValue("@isProtected", isProtected);
        command.Parameters.AddWithValue("@definition", definitionJson);
        command.Parameters.AddWithValue("@createdBy", createdBy ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return id;
    }

    public async Task DeleteAppVersionAsync(TenantConnection connection, Guid tenantId, Guid versionId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "DELETE FROM app_versions WHERE a.id = @id AND a.tenant_id = @tenantId",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@id", versionId);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<Guid> CreatePublicationAsync(TenantConnection connection, Guid tenantId, Guid appId, Guid versionId, string status, bool isLive, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        await using var command = new NpgsqlCommand(
            "INSERT INTO app_publications (tenant_id, id, app_id, version_id, status, is_live) VALUES (@tenantId, @id, @appId, @versionId, @status, @isLive)",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@appId", appId);
        command.Parameters.AddWithValue("@versionId", versionId);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@isLive", isLive);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (isLive)
        {
            await using var live = new NpgsqlCommand(
                "UPDATE apps SET is_live = true, updated_at = now() WHERE id = @appId AND tenant_id = @tenantId",
                connection.Connection, connection.Transaction);
            live.Parameters.AddWithValue("@appId", appId);
            live.Parameters.AddWithValue("@tenantId", tenantId);
            await live.ExecuteNonQueryAsync(cancellationToken);
        }
        return id;
    }

    public async Task<AppPublication?> GetLivePublicationAsync(TenantConnection connection, Guid tenantId, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, app_id, version_id, status, is_live, published_at FROM app_publications WHERE app_id = @appId AND is_live AND tenant_id = @tenantId ORDER BY published_at DESC LIMIT 1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("@appId", appId);
        command.Parameters.AddWithValue("@tenantId", tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }
        return new AppPublication(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
            reader.GetString(3), reader.GetBoolean(4), reader.GetFieldValue<DateTimeOffset>(5));
    }

    private static StorePackage ReadPackage(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
        reader.GetGuid(4), reader.GetString(5), reader.GetBoolean(6), reader.GetFieldValue<DateTimeOffset>(7));

    private static StorePackageVersion ReadPackageVersion(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2),
        JsonDocument.Parse(reader.GetString(3)).RootElement.Clone(),
        reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetFieldValue<DateTimeOffset>(5));

    private static TenantApp ReadApp(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetGuid(3),
        reader.IsDBNull(4) ? null : reader.GetGuid(4),
        reader.IsDBNull(5) ? null : reader.GetInt32(5),
        reader.GetBoolean(6), reader.GetString(7), reader.GetInt32(8), reader.GetFieldValue<DateTimeOffset>(9));

    private static AppVersion ReadAppVersion(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2), reader.GetBoolean(3),
        JsonDocument.Parse(reader.GetString(4)).RootElement.Clone(),
        reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.GetFieldValue<DateTimeOffset>(6));

    // Slugify a package name the way 006_app_registry.sql backfills
    // slugs: lowercase first, then non-alphanumerics become hyphens.
    private static string Slugify(string name)
    {
        var slug = System.Text.RegularExpressions.Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug.Length == 0 ? "app" : slug;
    }
}
