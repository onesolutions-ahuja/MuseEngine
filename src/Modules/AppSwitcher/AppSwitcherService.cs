using Platform.Infrastructure;
using Platform.Modules.Security;

namespace Platform.Modules.AppSwitcher;

/// <summary>
/// Module 7 — App Switcher. Lists the tenant's live published
/// apps, resolves the per-user landing app, and hands the browser
/// the address of the app to open. Every check happens here, in
/// the data layer, never in UI code: only live apps are listed,
/// only apps the user may open are listed, and the landing app
/// falls back to the setup page when it is missing, not live, or
/// not openable — it never errors on login.
/// </summary>
public interface IAppSwitcherService
{
    /// <summary>Live published apps this user may open, ordered by label.</summary>
    Task<IReadOnlyList<PublishedApp>> ListAppsAsync(TenantContext tenant, CancellationToken cancellationToken = default);

    /// <summary>The address to open an app at, or null when the app is missing, not live, or not openable.</summary>
    Task<LaunchTarget?> GetLaunchTargetAsync(TenantContext tenant, Guid appId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The app this user lands on after login, or null when no
    /// landing app is set or it cannot be opened — the caller then
    /// shows the setup page.
    /// </summary>
    Task<LaunchTarget?> GetLandingAppAsync(TenantContext tenant, CancellationToken cancellationToken = default);

    /// <summary>True when the app exists in this tenant and is not deleted.</summary>
    Task<bool> AppExistsAsync(TenantContext tenant, Guid appId, CancellationToken cancellationToken = default);

    /// <summary>
    /// User Management sets another user's landing app. A null app
    /// id clears it (back to the setup page). Throws
    /// <see cref="InvalidOperationException"/> when the app does
    /// not exist in this tenant or the user does not exist.
    /// </summary>
    Task SetLandingAppForUserAsync(TenantContext tenant, Guid targetUserId, Guid? appId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Registry seam for the Module 3 Publisher and the Module 5
    /// Store installer: insert the app row and its settings. The
    /// optional Store fields (name, publisher, source package)
    /// default to the slug / this tenant / no package; the Store
    /// installer passes them all, so the installed app keeps its
    /// package name and origin in the unified registry.
    /// </summary>
    Task<Guid> RegisterPublishedAppAsync(
        TenantContext tenant,
        string slug,
        string label,
        string description,
        string source,
        string landingPage,
        int tokenLifetimeSeconds,
        string? name = null,
        Guid? publisherTenantId = null,
        Guid? sourcePackageId = null,
        int? sourcePackageVersion = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Registry seam for the Module 3 Publisher: insert the version
    /// and flip the live pointer to it.
    /// </summary>
    Task<(Guid VersionId, Guid PublicationId)> PublishAppVersionAsync(
        TenantContext tenant,
        Guid appId,
        int versionNo,
        bool isProtected,
        string definitionJson,
        string bundleUri,
        CancellationToken cancellationToken = default);
}

public sealed class AppSwitcherService : IAppSwitcherService
{
    private readonly ITenantConnectionFactory connectionFactory;
    private readonly IAppSwitcherStore store;
    private readonly IPermissionService permissions;
    private readonly IPermissionStore permissionStore;
    private readonly IAuditLogWriter auditLog;

    public AppSwitcherService(
        ITenantConnectionFactory connectionFactory,
        IAppSwitcherStore store,
        IPermissionService permissions,
        IPermissionStore permissionStore,
        IAuditLogWriter auditLog)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(permissionStore);
        ArgumentNullException.ThrowIfNull(auditLog);
        this.connectionFactory = connectionFactory;
        this.store = store;
        this.permissions = permissions;
        this.permissionStore = permissionStore;
        this.auditLog = auditLog;
    }

    public async Task<IReadOnlyList<PublishedApp>> ListAppsAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        var effective = await permissions.GetEffectivePermissionsAsync(tenant, cancellationToken);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var rows = await store.ListLiveAppsAsync(connection, cancellationToken);
        var restricted = await store.GetAppIdsWithPermissionRowsAsync(connection, cancellationToken);
        var landingAppId = await permissionStore.GetLandingAppIdAsync(connection, tenant.UserId, cancellationToken);
        await connection.CommitAsync(cancellationToken);

        return rows
            .Where(row => AppVisibility.CanOpen(row.Id, effective, restricted.Contains(row.Id)))
            .Select(row => ToPublishedApp(row, row.Id == landingAppId))
            .ToList();
    }

    public async Task<LaunchTarget?> GetLaunchTargetAsync(TenantContext tenant, Guid appId, CancellationToken cancellationToken = default)
    {
        var effective = await permissions.GetEffectivePermissionsAsync(tenant, cancellationToken);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var row = await store.GetLiveAppAsync(connection, appId, cancellationToken);
        if (row is null)
        {
            await connection.CommitAsync(cancellationToken);
            return null;
        }

        var restricted = await store.GetAppIdsWithPermissionRowsAsync(connection, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return AppVisibility.CanOpen(row.Id, effective, restricted.Contains(row.Id))
            ? new LaunchTarget(row.Id, row.Slug, row.Label, AppVisibility.BuildUrl(row.Slug), row.LandingPage)
            : null;
    }

    public async Task<LaunchTarget?> GetLandingAppAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        // The landing app is a per-user setting; a missing, deleted,
        // unpublished or not-openable landing app is not an error —
        // the user simply lands on the setup page instead.
        var landingAppId = await permissions.GetLandingAppIdAsync(tenant, cancellationToken);
        if (landingAppId is null)
        {
            return null;
        }

        return await GetLaunchTargetAsync(tenant, landingAppId.Value, cancellationToken);
    }

    public async Task<bool> AppExistsAsync(TenantContext tenant, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var exists = await store.AppExistsAsync(connection, appId, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return exists;
    }

    public async Task SetLandingAppForUserAsync(TenantContext tenant, Guid targetUserId, Guid? appId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        if (appId.HasValue && !await store.AppExistsAsync(connection, appId.Value, cancellationToken))
        {
            throw new InvalidOperationException("App not found in this tenant.");
        }

        await permissionStore.SetLandingAppIdAsync(connection, targetUserId, appId, cancellationToken);
        await auditLog.WriteAsync(connection, tenant.UserId, "user.landing_app.set", "user", targetUserId.ToString(), new { appId }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    public async Task<Guid> RegisterPublishedAppAsync(
        TenantContext tenant,
        string slug,
        string label,
        string description,
        string source,
        string landingPage,
        int tokenLifetimeSeconds,
        string? name = null,
        Guid? publisherTenantId = null,
        Guid? sourcePackageId = null,
        int? sourcePackageVersion = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        if (!AppVisibility.IsValidSlug(slug))
        {
            throw new InvalidOperationException("Slug must be lowercase letters, digits and hyphens, starting with a letter or digit, at most 64 characters.");
        }
        if (source is not ("own" or "store"))
        {
            throw new InvalidOperationException("Source must be 'own' or 'store'.");
        }
        if (tokenLifetimeSeconds <= 0)
        {
            throw new InvalidOperationException("Token lifetime must be more than 0 seconds.");
        }
        if (sourcePackageVersion.HasValue && sourcePackageVersion.Value < 1)
        {
            throw new InvalidOperationException("Source package version must be 1 or more.");
        }
        if (source == "store" && sourcePackageId is null)
        {
            throw new InvalidOperationException("A store app must say which package it came from.");
        }

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var appId = await store.RegisterAppAsync(
            connection, slug, label.Trim(), description ?? "", source, landingPage ?? "",
            tokenLifetimeSeconds, tenant.UserId,
            name, publisherTenantId ?? tenant.TenantId, sourcePackageId, sourcePackageVersion,
            cancellationToken);
        await auditLog.WriteAsync(connection, tenant.UserId, "app.register", "app", appId.ToString(), new { slug }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return appId;
    }

    public async Task<(Guid VersionId, Guid PublicationId)> PublishAppVersionAsync(
        TenantContext tenant,
        Guid appId,
        int versionNo,
        bool isProtected,
        string definitionJson,
        string bundleUri,
        CancellationToken cancellationToken = default)
    {
        if (versionNo < 0)
        {
            throw new InvalidOperationException("Version number must be 0 or more.");
        }

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        if (!await store.AppExistsAsync(connection, appId, cancellationToken))
        {
            throw new InvalidOperationException("App not found in this tenant.");
        }

        var ids = await store.PublishVersionAsync(
            connection, appId, versionNo, isProtected, definitionJson ?? "{}", bundleUri ?? "",
            tenant.UserId, cancellationToken);
        await auditLog.WriteAsync(connection, tenant.UserId, "app.publish", "app", appId.ToString(), new { versionNo }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return ids;
    }

    private static PublishedApp ToPublishedApp(AppRow row, bool isLandingApp) => new(
        row.Id,
        row.Slug,
        row.Name,
        row.Label,
        row.Description,
        row.Source,
        row.PublisherTenantId,
        row.SourcePackageId,
        row.SourcePackageVersion,
        row.IsLive,
        row.LandingPage,
        row.TokenLifetimeSeconds,
        AppVisibility.BuildUrl(row.Slug),
        isLandingApp);
}
