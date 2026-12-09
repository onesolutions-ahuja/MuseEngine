using System.Text.Json;
using Platform.Infrastructure;
using Platform.Modules.Metadata;
using Platform.Modules.Security;

namespace Platform.Modules.Store;

/// <summary>
/// Module 5 — App Store.
/// <para/>
/// Publish Global: a platform developer lists an app on the Store.
/// Installing does two things and never deletes anything:
/// <list type="number">
/// <item>The published version: required objects and fields are
/// upserted into the tenant (reuse if they exist, add if not) and
/// required data is upserted the same way (match on an indexed field:
/// update if found, insert if not).</item>
/// <item>An editable copy: the tenant gets their own app row plus
/// version 0 of the definition. Version 0 is protected and never
/// deleted. Editing saves versions 1 to 10; saving the 11th deletes
/// version 1 first.</item>
/// </list>
/// No global updates: when the publisher releases a new package
/// version, a tenant's edited copy is NOT touched. Installing the
/// newer version only upserts the data and adds the new definition
/// as a new, not-live version the tenant can adopt or ignore.
/// <para/>
/// Permissions: publishing needs manage_store, installing and editing
/// need manage_apps. Both use the Module 4 first-admin bootstrap:
/// until anyone in the tenant holds the permission, only the tenant
/// superadmin may do it, so the first admin can be set up. Data upsert
/// also needs object permissions on the required objects; on a tenant
/// with no permission sets at all, install creates a "Tenant Admin"
/// base profile for the installer and grants it full access to the
/// required objects, so the first install works out of the box — but
/// only when the installer is the tenant superadmin.
/// </summary>
public interface IStoreService
{
    Task<IReadOnlyList<StorePackage>> ListPackagesAsync(TenantContext tenant, CancellationToken cancellationToken = default);
    Task<StorePackageDetail> GetPackageAsync(TenantContext tenant, Guid packageId, CancellationToken cancellationToken = default);
    Task<(Guid PackageId, int VersionNo)> PublishGlobalAsync(TenantContext tenant, string name, string label, string description, JsonElement definition, CancellationToken cancellationToken = default);
    Task UnlistPackageAsync(TenantContext tenant, Guid packageId, CancellationToken cancellationToken = default);

    Task<InstallResult> InstallAsync(TenantContext tenant, Guid packageId, int? versionNo, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TenantApp>> ListTenantAppsAsync(TenantContext tenant, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AppVersion>> GetAppVersionsAsync(TenantContext tenant, Guid appId, CancellationToken cancellationToken = default);
    Task<AppVersion> SaveEditedVersionAsync(TenantContext tenant, Guid appId, JsonElement definition, CancellationToken cancellationToken = default);
    Task DeleteAppVersionAsync(TenantContext tenant, Guid appId, int versionNo, CancellationToken cancellationToken = default);
}

public sealed class StoreService : IStoreService
{
    private readonly ITenantConnectionFactory connectionFactory;
    private readonly IStoreStore store;
    private readonly IMetadataService metadata;
    private readonly IPermissionService permissions;
    private readonly IAuditLogWriter auditLog;

    public StoreService(
        ITenantConnectionFactory connectionFactory,
        IStoreStore store,
        IMetadataService metadata,
        IPermissionService permissions,
        IAuditLogWriter auditLog)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(auditLog);
        this.connectionFactory = connectionFactory;
        this.store = store;
        this.metadata = metadata;
        this.permissions = permissions;
        this.auditLog = auditLog;
    }

    // ------------------------------------------------------------ packages

    public async Task<IReadOnlyList<StorePackage>> ListPackagesAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var packages = await store.ListPackagesAsync(connection, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return packages;
    }

    public async Task<StorePackageDetail> GetPackageAsync(TenantContext tenant, Guid packageId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var package = await store.GetPackageByIdAsync(connection, packageId, cancellationToken)
            ?? throw new InvalidOperationException($"Store package '{packageId}' was not found.");
        var versions = await store.ListPackageVersionsAsync(connection, packageId, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return new StorePackageDetail(package, versions);
    }

    public async Task<(Guid PackageId, int VersionNo)> PublishGlobalAsync(TenantContext tenant, string name, string label, string description, JsonElement definition, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        name = name.Trim().ToLowerInvariant();
        ValidatePackageName(name);
        // The definition must parse before anything is written, so a
        // broken package can never be listed.
        _ = PackageDefinitionParser.Parse(definition);

        await RequireStoreAdminAsync(tenant, cancellationToken);

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var existing = await store.GetPackageByNameAsync(connection, name, cancellationToken);
        Guid packageId;
        int versionNo;
        if (existing is null)
        {
            packageId = await store.CreatePackageAsync(connection, name, label.Trim(), description ?? "", tenant.TenantId, "", cancellationToken);
            versionNo = 1;
        }
        else
        {
            if (existing.PublisherTenantId != tenant.TenantId)
            {
                throw new StoreConflictException($"A package called '{name}' already exists, published by another tenant.");
            }
            packageId = existing.Id;
            var latest = await store.GetLatestPackageVersionAsync(connection, packageId, cancellationToken);
            versionNo = (latest?.VersionNo ?? 0) + 1;
        }

        await store.CreatePackageVersionAsync(connection, packageId, versionNo, definition.GetRawText(), tenant.UserId, cancellationToken);
        await AuditAsync(connection, tenant, "store.publish", "store_package", packageId.ToString(), new { name, versionNo }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return (packageId, versionNo);
    }

    public async Task UnlistPackageAsync(TenantContext tenant, Guid packageId, CancellationToken cancellationToken = default)
    {
        await RequireStoreAdminAsync(tenant, cancellationToken);

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var package = await store.GetPackageByIdAsync(connection, packageId, cancellationToken)
            ?? throw new InvalidOperationException($"Store package '{packageId}' was not found.");
        if (package.PublisherTenantId != tenant.TenantId)
        {
            throw new InvalidOperationException("Only the publisher can unlist this package.");
        }
        await store.SetPackageListedAsync(connection, packageId, isListed: false, cancellationToken);
        await AuditAsync(connection, tenant, "store.unlist", "store_package", packageId.ToString(), new { }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    // ------------------------------------------------------------- install

    public async Task<InstallResult> InstallAsync(TenantContext tenant, Guid packageId, int? versionNo, CancellationToken cancellationToken = default)
    {
        await RequireAppAdminAsync(tenant, cancellationToken);

        // The package version is loaded first: a missing package or
        // version fails before any data is touched.
        PackageDefinition definition;
        StorePackage package;
        StorePackageVersion packageVersion;
        await using (var loadConnection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken))
        {
            package = await store.GetPackageByIdAsync(loadConnection, packageId, cancellationToken)
                ?? throw new InvalidOperationException($"Store package '{packageId}' was not found.");
            if (!package.IsListed)
            {
                throw new InvalidOperationException($"Store package '{package.Name}' is no longer listed.");
            }
            packageVersion = versionNo.HasValue
                ? await store.GetPackageVersionAsync(loadConnection, packageId, versionNo.Value, cancellationToken)
                    ?? throw new InvalidOperationException($"Store package '{package.Name}' has no version {versionNo.Value}.")
                : await store.GetLatestPackageVersionAsync(loadConnection, packageId, cancellationToken)
                    ?? throw new InvalidOperationException($"Store package '{package.Name}' has no versions yet.");
            definition = PackageDefinitionParser.Parse(packageVersion.Definition);
            await loadConnection.CommitAsync(cancellationToken);
        }

        // Installing the same package version twice is a no-op: the
        // tenant already has that version, so return it instead of
        // making a duplicate app.
        await using (var checkConnection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken))
        {
            var alreadyInstalled = await store.GetAppBySourceAsync(checkConnection, tenant.TenantId, packageId, packageVersion.VersionNo, cancellationToken);
            if (alreadyInstalled is not null)
            {
                var existingVersion = await store.GetAppVersionAsync(checkConnection, tenant.TenantId, alreadyInstalled.Id, 0, cancellationToken);
                await checkConnection.CommitAsync(cancellationToken);
                return new InstallResult(
                    alreadyInstalled,
                    existingVersion ?? throw new InvalidOperationException("Installed app has no version 0."),
                    IsNewApp: false, ObjectsUpserted: 0, FieldsUpserted: 0, RecordsUpserted: 0, RecordsUpdated: 0);
            }
            await checkConnection.CommitAsync(cancellationToken);
        }

        // 1. Metadata upsert: reuse objects and fields that already
        // exist, add the ones that do not. Nothing is ever deleted.
        var (objectsUpserted, fieldsUpserted) = await UpsertMetadataAsync(tenant, definition, cancellationToken);

        // 2. Data upsert needs object permissions on the required
        // objects. On a tenant with no permission sets at all, give
        // the installer a base profile with full access to those
        // objects, so the first install works out of the box.
        await EnsureInstallPermissionsAsync(tenant, definition, cancellationToken);

        // 3. Data upsert: update if a record matches, insert if not.
        var (recordsUpserted, recordsUpdated) = await UpsertDataAsync(tenant, definition, cancellationToken);

        // 4. App row + version 0 (protected, live) in one transaction.
        // A newer package version on an already-installed app only
        // adds the new definition as a new, not-live version: the
        // tenant's edited copy is never touched (no global updates).
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var existingApp = await store.GetAppByNameAsync(connection, tenant.TenantId, package.Name, cancellationToken);
        TenantApp app;
        AppVersion installedVersion;
        bool isNewApp;
        if (existingApp is null)
        {
            var appId = await store.CreateAppAsync(connection, tenant.TenantId, package.Name, definition.Label, package.PublisherTenantId,
                packageId, packageVersion.VersionNo, definition.LandingPage, definition.TokenLifetimeSeconds, cancellationToken);
            var versionId = await store.CreateAppVersionAsync(connection, tenant.TenantId, appId, versionNo: 0, isProtected: true,
                definition.Raw.GetRawText(), tenant.UserId, cancellationToken);
            await store.CreatePublicationAsync(connection, tenant.TenantId, appId, versionId, "live", isLive: true, cancellationToken);
            app = (await store.GetAppByIdAsync(connection, tenant.TenantId, appId, cancellationToken))!;
            installedVersion = (await store.GetAppVersionAsync(connection, tenant.TenantId, appId, 0, cancellationToken))!;
            isNewApp = true;
            await AuditAsync(connection, tenant, "store.install", "app", appId.ToString(),
                new { package = package.Name, version = packageVersion.VersionNo }, cancellationToken);
        }
        else
        {
            if (existingApp.SourcePackageId != packageId)
            {
                throw new StoreConflictException(
                    $"An app called '{package.Name}' already exists in this tenant, and it did not come from this package.");
            }
            installedVersion = await AddVersionAsync(connection, tenant, existingApp.Id, definition.Raw.GetRawText(), cancellationToken);
            await store.UpdateAppSourceVersionAsync(connection, tenant.TenantId, existingApp.Id, packageVersion.VersionNo, cancellationToken);
            app = (await store.GetAppByIdAsync(connection, tenant.TenantId, existingApp.Id, cancellationToken))!;
            isNewApp = false;
            await AuditAsync(connection, tenant, "store.install.update", "app", existingApp.Id.ToString(),
                new { package = package.Name, version = packageVersion.VersionNo, newVersionNo = installedVersion.VersionNo }, cancellationToken);
        }
        await connection.CommitAsync(cancellationToken);

        return new InstallResult(app, installedVersion, isNewApp, objectsUpserted, fieldsUpserted, recordsUpserted, recordsUpdated);
    }

    // ---------------------------------------------------------- app versions

    public async Task<IReadOnlyList<TenantApp>> ListTenantAppsAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var apps = await store.ListAppsAsync(connection, tenant.TenantId, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return apps;
    }

    public async Task<IReadOnlyList<AppVersion>> GetAppVersionsAsync(TenantContext tenant, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        _ = await store.GetAppByIdAsync(connection, tenant.TenantId, appId, cancellationToken)
            ?? throw new InvalidOperationException($"App '{appId}' was not found in this tenant.");
        var versions = await store.ListAppVersionsAsync(connection, tenant.TenantId, appId, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return versions;
    }

    public async Task<AppVersion> SaveEditedVersionAsync(TenantContext tenant, Guid appId, JsonElement definition, CancellationToken cancellationToken = default)
    {
        await RequireAppAdminAsync(tenant, cancellationToken);
        _ = PackageDefinitionParser.Parse(definition);

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        _ = await store.GetAppByIdAsync(connection, tenant.TenantId, appId, cancellationToken)
            ?? throw new InvalidOperationException($"App '{appId}' was not found in this tenant.");
        var version = await AddVersionAsync(connection, tenant, appId, definition.GetRawText(), cancellationToken);
        await AuditAsync(connection, tenant, "app.version.save", "app", appId.ToString(), new { versionNo = version.VersionNo }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return version;
    }

    public async Task DeleteAppVersionAsync(TenantContext tenant, Guid appId, int versionNo, CancellationToken cancellationToken = default)
    {
        await RequireAppAdminAsync(tenant, cancellationToken);

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        _ = await store.GetAppByIdAsync(connection, tenant.TenantId, appId, cancellationToken)
            ?? throw new InvalidOperationException($"App '{appId}' was not found in this tenant.");
        var version = await store.GetAppVersionAsync(connection, tenant.TenantId, appId, versionNo, cancellationToken)
            ?? throw new InvalidOperationException($"App has no version {versionNo}.");
        if (version.IsProtected)
        {
            throw new StoreConflictException(
                $"Version {versionNo} is protected and can never be deleted. It is the installed version.");
        }
        await store.DeleteAppVersionAsync(connection, tenant.TenantId, version.Id, cancellationToken);
        await AuditAsync(connection, tenant, "app.version.delete", "app", appId.ToString(), new { versionNo }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    // ------------------------------------------------------------- helpers

    /// <summary>
    /// Adds a new non-protected version with the next version number.
    /// At most 10 non-protected versions are kept: adding the 11th
    /// deletes the lowest one first (version 1). Version 0 is never
    /// touched by this rotation.
    /// </summary>
    private async Task<AppVersion> AddVersionAsync(TenantConnection connection, TenantContext tenant, Guid appId, string definitionJson, CancellationToken cancellationToken)
    {
        var maxNo = await store.GetMaxVersionNoAsync(connection, tenant.TenantId, appId, cancellationToken);
        var nextNo = maxNo + 1;
        if (await store.CountNonProtectedVersionsAsync(connection, tenant.TenantId, appId, cancellationToken) >= PackageDefinitionParser.MaxEditedVersions)
        {
            var oldest = await store.GetLowestNonProtectedVersionAsync(connection, tenant.TenantId, appId, cancellationToken);
            if (oldest is not null)
            {
                await store.DeleteAppVersionAsync(connection, tenant.TenantId, oldest.Id, cancellationToken);
            }
        }
        var versionId = await store.CreateAppVersionAsync(connection, tenant.TenantId, appId, nextNo, isProtected: false, definitionJson, tenant.UserId, cancellationToken);
        return (await store.GetAppVersionAsync(connection, tenant.TenantId, appId, nextNo, cancellationToken))!;
    }

    private async Task<(int ObjectsUpserted, int FieldsUpserted)> UpsertMetadataAsync(TenantContext tenant, PackageDefinition definition, CancellationToken cancellationToken)
    {
        var objectsUpserted = 0;
        var fieldsUpserted = 0;
        var matchFields = definition.RequiredData.Select(d => (d.ObjectApiName, d.MatchField)).ToHashSet();

        // Objects first: lookup fields in the second pass need their
        // target objects to exist already.
        var objectApiNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var requiredObject in definition.RequiredObjects)
        {
            var apiName = Metadata.ApiNames.FromLabel(requiredObject.Label);
            var existing = await FindObjectAsync(tenant, apiName, cancellationToken);
            if (existing is null)
            {
                await metadata.CreateObjectAsync(tenant, requiredObject.Label, cancellationToken);
                objectsUpserted++;
            }
            objectApiNames[requiredObject.Label] = apiName;
        }

        foreach (var requiredObject in definition.RequiredObjects)
        {
            var apiName = objectApiNames[requiredObject.Label];
            var existingFields = await metadata.ListFieldsAsync(tenant, apiName, cancellationToken);
            var byApiName = existingFields.ToDictionary(f => f.ApiName, StringComparer.Ordinal);
            foreach (var requiredField in requiredObject.Fields)
            {
                var fieldApiName = Metadata.ApiNames.FromLabel(requiredField.Label);
                var isMatchField = matchFields.Contains((apiName, fieldApiName));
                if (byApiName.TryGetValue(fieldApiName, out var field))
                {
                    if (isMatchField && !field.Indexed && !field.IsUnique)
                    {
                        throw new InvalidOperationException(
                            $"Field '{apiName}.{fieldApiName}' is a match field for install data, but it is not indexed. Mark it indexed in the package.");
                    }
                    continue;
                }
                await metadata.CreateFieldAsync(tenant, apiName, requiredField.Label, requiredField.Type,
                    requiredField.Required, requiredField.Unique,
                    requiredField.Indexed || isMatchField,
                    requiredField.LookupObject, requiredField.PicklistValues, requiredField.Secret, cancellationToken);
                fieldsUpserted++;
            }
        }

        return (objectsUpserted, fieldsUpserted);
    }

    private async Task<Metadata.ObjectDefinition?> FindObjectAsync(TenantContext tenant, string apiName, CancellationToken cancellationToken)
    {
        try
        {
            return await metadata.GetObjectAsync(tenant, apiName, cancellationToken);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("was not found", StringComparison.Ordinal))
        {
            return null;
        }
    }

    private async Task EnsureInstallPermissionsAsync(TenantContext tenant, PackageDefinition definition, CancellationToken cancellationToken)
    {
        if (await permissions.HasAnyPermissionSetsAsync(tenant, cancellationToken))
        {
            return;
        }

        // No permission sets at all: this is first setup. Only the
        // tenant superadmin may create the first base profile for the
        // installer — an ordinary signed-in user must never be able
        // to grant themself full access to the installed app's
        // objects. (Install already passed RequireAppAdminAsync, so
        // this is defence in depth.)
        if (!await permissions.IsTenantSuperadminAsync(tenant, cancellationToken))
        {
            throw new PermissionDeniedException("Only the tenant superadmin can set up the first permissions for an install.");
        }

        // Create a base profile for the installer with full access to
        // the required objects, so the data upsert below can run. As
        // soon as sets exist, this path never runs again.
        var setId = await permissions.CreatePermissionSetAsync(tenant, "Tenant Admin",
            "Created on the first Store install so the installer can use the installed app's objects.",
            isBaseProfile: true, cancellationToken);
        await permissions.AssignPermissionSetAsync(tenant, tenant.UserId, setId, cancellationToken);

        foreach (var requiredObject in definition.RequiredObjects)
        {
            var apiName = Metadata.ApiNames.FromLabel(requiredObject.Label);
            await permissions.SetObjectPermissionsAsync(tenant, setId, apiName,
                new ObjectPermissions(CanRead: true, CanCreate: true, CanEdit: true, CanDelete: true, ViewAll: false, ModifyAll: false), cancellationToken);
            var fields = await metadata.ListFieldsAsync(tenant, apiName, cancellationToken);
            foreach (var field in fields)
            {
                await permissions.SetFieldPermissionsAsync(tenant, setId, apiName, field.ApiName,
                    new FieldPermissions(CanRead: true, CanEdit: true), cancellationToken);
            }
        }
    }

    private async Task<(int Upserted, int Updated)> UpsertDataAsync(TenantContext tenant, PackageDefinition definition, CancellationToken cancellationToken)
    {
        var upserted = 0;
        var updated = 0;
        foreach (var row in definition.RequiredData)
        {
            if (!row.Values.TryGetValue(row.MatchField, out var matchValue)
                || matchValue.ValueKind != JsonValueKind.String)
            {
                throw new InvalidOperationException(
                    $"Install data for '{row.ObjectApiName}' needs a text value for match field '{row.MatchField}'.");
            }
            var matchText = matchValue.GetString()!;
            var page = await metadata.ListRecordsAsync(tenant, row.ObjectApiName,
                new Dictionary<string, string> { [row.MatchField] = matchText },
                sortField: null, sortDescending: false, page: 1, pageSize: 2, cancellationToken);
            if (page.TotalCount > 1)
            {
                throw new InvalidOperationException(
                    $"Install data for '{row.ObjectApiName}' matches more than one record on '{row.MatchField}' = '{matchText}'. The match field must identify one record.");
            }
            if (page.TotalCount == 1)
            {
                await metadata.UpdateRecordAsync(tenant, row.ObjectApiName, page.Records[0].Id, row.Values, cancellationToken);
                updated++;
            }
            else
            {
                await metadata.CreateRecordAsync(tenant, row.ObjectApiName, row.Values, cancellationToken);
                upserted++;
            }
        }
        return (upserted, updated);
    }

    private async Task RequireStoreAdminAsync(TenantContext tenant, CancellationToken cancellationToken)
    {
        var effective = await permissions.GetEffectivePermissionsAsync(tenant, cancellationToken);
        if (effective.HasSystemPermission("manage_store"))
        {
            return;
        }
        if (!await permissions.HasAnySystemPermissionHolderAsync(tenant, "manage_store", cancellationToken)
            && await permissions.IsTenantSuperadminAsync(tenant, cancellationToken))
        {
            return;
        }
        throw new PermissionDeniedException("You do not have permission to manage the App Store.");
    }

    private async Task RequireAppAdminAsync(TenantContext tenant, CancellationToken cancellationToken)
    {
        var effective = await permissions.GetEffectivePermissionsAsync(tenant, cancellationToken);
        if (effective.HasSystemPermission("manage_apps"))
        {
            return;
        }
        if (!await permissions.HasAnySystemPermissionHolderAsync(tenant, "manage_apps", cancellationToken)
            && await permissions.IsTenantSuperadminAsync(tenant, cancellationToken))
        {
            return;
        }
        throw new PermissionDeniedException("You do not have permission to manage apps.");
    }

    private async Task AuditAsync(TenantConnection connection, TenantContext tenant, string action, string entityType, string entityId, object details, CancellationToken cancellationToken)
    {
        await auditLog.WriteAsync(connection, tenant.UserId, action, entityType, entityId, details, cancellationToken);
    }

    private static void ValidatePackageName(string name)
    {
        if (name.Length < 2 || name.Length > 64
            || !char.IsLetter(name[0])
            || name.Any(c => !char.IsLetterOrDigit(c) && c != '_'))
        {
            throw new InvalidOperationException(
                "A package name must be 2-64 characters, start with a letter, and use only letters, digits and underscore.");
        }
    }
}
