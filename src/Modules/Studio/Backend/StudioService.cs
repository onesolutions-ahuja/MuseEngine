using System.Text.Json;
using Platform.DataResolver;
using Platform.Infrastructure;
using Platform.Modules.Metadata;
using Platform.Modules.Security;

namespace Platform.Modules.Studio;

/// <summary>
/// App Studio backend: apps, versions, publish jobs, landing page and
/// per-app token lifetime, and app custom permissions.
///
/// Rules, from the frozen contract and the plan:
/// - Save saves a version: version 0 is protected (never deleted)
///   and 10 edited versions are kept after it (v1 to v10); when the
///   11th edited version comes, version 1 is deleted. That is the
///   Store's rule too. Save never blocks: diagnostics are returned
///   with the version, not refused.
/// - Publish blocks broken links, incomplete formulas and code errors:
///   the design is validated and every @ binding is checked against
///   this tenant's objects and permissions first. Publish only starts
///   a job row for the Publish Worker; it never marks a version live
///   itself — the worker flips the live publication when the build
///   succeeds, so a version can never go live before the build
///   finishes. The first publish of an app publishes version 0 and
///   makes it live, like the Store's install; later publishes are
///   v1 to v10.
/// - The app default landing page can be changed; the converter reads
///   it from app_settings (landing_page), the canonical home from
///   migration 006. The design JSON is left as the user saved it and
///   is updated on the next Save.
/// - The main token lasts 4 hours; a per-app token lifetime can be set
///   in App Manager, e.g. 1 day (stored as seconds in app_settings).
/// - Permissions are the Security module's, loaded once per user:
///   platform permissions AND app permissions together, no duplicates.
///   An app's custom permissions are names defined here and granted
///   through the same permission sets — there is no second permission
///   system.
/// - Images are references only (assets-library URL or an @ field like
///   user.photo). Studio itself never stores image bytes — uploads go
///   to the Assets library, and the design holds /api/assets/{id}.
/// - Every @ binding a version uses is recorded in
///   metadata_dependencies, so the Object Manager's unsafe-delete lock
///   (including old saved versions) sees Studio apps too.
/// </summary>
public interface IStudioService
{
    Task<(StudioApp App, StudioVersion Version, IReadOnlyList<DesignDiagnostic> Diagnostics)> CreateAppAsync(TenantContext tenant, string name, string? label, JsonElement design, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StudioApp>> ListAppsAsync(TenantContext tenant, CancellationToken cancellationToken = default);
    Task<StudioApp> GetAppAsync(TenantContext tenant, Guid appId, CancellationToken cancellationToken = default);

    Task<(StudioVersion Version, IReadOnlyList<DesignDiagnostic> Diagnostics)> SaveVersionAsync(TenantContext tenant, Guid appId, JsonElement design, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<StudioVersion>> ListVersionsAsync(TenantContext tenant, Guid appId, CancellationToken cancellationToken = default);
    Task<StudioVersion> GetVersionAsync(TenantContext tenant, Guid appId, int versionNo, CancellationToken cancellationToken = default);
    Task DeleteVersionAsync(TenantContext tenant, Guid appId, int versionNo, CancellationToken cancellationToken = default);

    /// <summary>Validates the version and, when it is clean, starts a publish job. Throws <see cref="StudioPublishBlockedException"/> with the diagnostics when it is not.</summary>
    Task<PublishJob> PublishAsync(TenantContext tenant, Guid appId, int versionNo, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PublishJob>> ListPublishJobsAsync(TenantContext tenant, Guid appId, CancellationToken cancellationToken = default);
    Task<PublishJob> GetPublishJobAsync(TenantContext tenant, Guid jobId, CancellationToken cancellationToken = default);

    Task<StudioApp> SetLandingPageAsync(TenantContext tenant, Guid appId, string pageId, CancellationToken cancellationToken = default);
    Task<StudioApp> SetTokenLifetimeAsync(TenantContext tenant, Guid appId, int hours, CancellationToken cancellationToken = default);

    Task DefineCustomPermissionAsync(TenantContext tenant, Guid appId, string name, string description, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AppCustomPermission>> ListCustomPermissionsAsync(TenantContext tenant, Guid appId, CancellationToken cancellationToken = default);
    Task DeleteCustomPermissionAsync(TenantContext tenant, Guid appId, string name, CancellationToken cancellationToken = default);
    Task GrantCustomPermissionAsync(TenantContext tenant, Guid permissionSetId, Guid appId, string name, bool granted, CancellationToken cancellationToken = default);

    /// <summary>The user's platform AND app permissions in one call, no duplicates — the Security module's effective permissions.</summary>
    Task<EffectivePermissions> GetEffectivePermissionsAsync(TenantContext tenant, CancellationToken cancellationToken = default);
}

public sealed class StudioService : IStudioService
{
    private readonly ITenantConnectionFactory connectionFactory;
    private readonly IStudioStore store;
    private readonly IMetadataStore metadataStore;
    private readonly IDataResolver dataResolver;
    private readonly IPermissionService permissions;
    private readonly StudioDesignValidator validator;
    private readonly IAuditLogWriter auditLog;

    public StudioService(
        ITenantConnectionFactory connectionFactory,
        IStudioStore store,
        IMetadataStore metadataStore,
        IDataResolver dataResolver,
        IPermissionService permissions,
        StudioDesignValidator validator,
        IAuditLogWriter auditLog)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(metadataStore);
        ArgumentNullException.ThrowIfNull(dataResolver);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(auditLog);
        this.connectionFactory = connectionFactory;
        this.store = store;
        this.metadataStore = metadataStore;
        this.dataResolver = dataResolver;
        this.permissions = permissions;
        this.validator = validator;
        this.auditLog = auditLog;
    }

    // ------------------------------------------------------------ apps

    public async Task<(StudioApp App, StudioVersion Version, IReadOnlyList<DesignDiagnostic> Diagnostics)> CreateAppAsync(TenantContext tenant, string name, string? label, JsonElement design, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await RequireManageAppsAsync(tenant, cancellationToken);
        var diagnostics = validator.ValidateDesign(design);

        var slug = StudioVersioning.Slugify(name);
        if (slug.Length == 0)
        {
            throw new InvalidOperationException("The app name must contain at least one letter or digit, so an address can be made from it.");
        }
        var tokenHours = ReadTokenLifetimeHours(design);
        var landingPageId = ReadLandingPageId(design);

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);

        // The slug and the machine name are both unique per tenant
        // (migration 006): a second app with the same name gets -2, -3.
        var uniqueSlug = slug;
        var suffix = 2;
        while (await store.GetAppBySlugAsync(connection, tenant.TenantId, uniqueSlug, cancellationToken) is not null)
        {
            uniqueSlug = $"{slug}-{suffix++}";
        }

        var appId = await store.CreateAppAsync(connection, tenant.TenantId, uniqueSlug, uniqueSlug, string.IsNullOrWhiteSpace(label) ? name.Trim() : label.Trim(), tenant.UserId, cancellationToken);
        await store.SetAppSettingsAsync(connection, tenant.TenantId, appId, landingPageId, tokenHours * 3600, cancellationToken);
        await store.CreateVersionAsync(connection, tenant.TenantId, appId, StudioVersioning.ProtectedVersion, isProtected: true, design.GetRawText(), tenant.UserId, cancellationToken);
        await RecordDependenciesAsync(connection, appId, StudioVersioning.ProtectedVersion, name.Trim(), design, cancellationToken);
        await AuditAsync(connection, tenant, "studio.app.create", "app", appId.ToString(), new { name, slug = uniqueSlug }, cancellationToken);
        await connection.CommitAsync(cancellationToken);

        var app = await GetAppAsync(tenant, appId, cancellationToken);
        var version = await GetVersionAsync(tenant, appId, StudioVersioning.ProtectedVersion, cancellationToken);
        return (app, version, diagnostics);
    }

    public async Task<IReadOnlyList<StudioApp>> ListAppsAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var apps = await store.ListAppsAsync(connection, tenant.TenantId, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return apps;
    }

    public async Task<StudioApp> GetAppAsync(TenantContext tenant, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var app = await RequireAppAsync(connection, tenant, appId, cancellationToken);
        if (string.IsNullOrEmpty(app.LandingPageId))
        {
            // No landing page set yet: fall back to the design's own
            // landing page, so an app created before settings existed
            // still opens on the right page.
            var latest = await store.GetLatestVersionAsync(connection, tenant.TenantId, appId, cancellationToken);
            if (latest is not null)
            {
                var fromDesign = ReadLandingPageId(latest.Design);
                if (!string.IsNullOrEmpty(fromDesign))
                {
                    app = app with { LandingPageId = fromDesign };
                }
            }
        }
        await connection.CommitAsync(cancellationToken);
        return app;
    }

    // ------------------------------------------------------------ versions

    public async Task<(StudioVersion Version, IReadOnlyList<DesignDiagnostic> Diagnostics)> SaveVersionAsync(TenantContext tenant, Guid appId, JsonElement design, CancellationToken cancellationToken = default)
    {
        await RequireManageAppsAsync(tenant, cancellationToken);

        // Save never blocks: structural problems are returned as
        // diagnostics with the version, for the canvas to show in red.
        var diagnostics = validator.ValidateDesign(design);

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var app = await RequireAppAsync(connection, tenant, appId, cancellationToken);

        var maxNo = await store.GetMaxVersionNoAsync(connection, tenant.TenantId, appId, cancellationToken);
        if (StudioVersioning.NeedsRotation(await store.CountNonProtectedVersionsAsync(connection, tenant.TenantId, appId, cancellationToken)))
        {
            // Version 0 protected plus 10 edited versions: the 11th
            // edited version deletes version 1 first. Version 0 is
            // protected and is never touched by rotation.
            var oldest = await store.GetLowestNonProtectedVersionAsync(connection, tenant.TenantId, appId, cancellationToken);
            if (oldest is not null)
            {
                await store.DeleteVersionAsync(connection, tenant.TenantId, oldest.Id, cancellationToken);
            }
        }

        var nextNo = StudioVersioning.NextVersionNo(maxNo);
        await store.CreateVersionAsync(connection, tenant.TenantId, appId, nextNo, isProtected: false, design.GetRawText(), tenant.UserId, cancellationToken);
        await RecordDependenciesAsync(connection, appId, nextNo, app.Name, design, cancellationToken);
        await AuditAsync(connection, tenant, "studio.app.version.save", "app", appId.ToString(), new { versionNo = nextNo }, cancellationToken);
        await connection.CommitAsync(cancellationToken);

        var version = await GetVersionAsync(tenant, appId, nextNo, cancellationToken);
        return (version, diagnostics);
    }

    public async Task<IReadOnlyList<StudioVersion>> ListVersionsAsync(TenantContext tenant, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        _ = await RequireAppAsync(connection, tenant, appId, cancellationToken);
        var versions = await store.ListVersionsAsync(connection, tenant.TenantId, appId, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return versions;
    }

    public async Task<StudioVersion> GetVersionAsync(TenantContext tenant, Guid appId, int versionNo, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        _ = await RequireAppAsync(connection, tenant, appId, cancellationToken);
        var version = await store.GetVersionAsync(connection, tenant.TenantId, appId, versionNo, cancellationToken)
            ?? throw new InvalidOperationException($"App has no version {versionNo}.");
        await connection.CommitAsync(cancellationToken);
        return version;
    }

    public async Task DeleteVersionAsync(TenantContext tenant, Guid appId, int versionNo, CancellationToken cancellationToken = default)
    {
        await RequireManageAppsAsync(tenant, cancellationToken);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        _ = await RequireAppAsync(connection, tenant, appId, cancellationToken);
        var version = await store.GetVersionAsync(connection, tenant.TenantId, appId, versionNo, cancellationToken)
            ?? throw new InvalidOperationException($"App has no version {versionNo}.");
        if (version.IsProtected)
        {
            throw new StudioConflictException(
                $"Version {versionNo} is protected and can never be deleted. It is the first version of the app.");
        }
        await store.DeleteVersionAsync(connection, tenant.TenantId, version.Id, cancellationToken);
        await AuditAsync(connection, tenant, "studio.app.version.delete", "app", appId.ToString(), new { versionNo }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    // ------------------------------------------------------------ publish

    public async Task<PublishJob> PublishAsync(TenantContext tenant, Guid appId, int versionNo, CancellationToken cancellationToken = default)
    {
        await RequirePublishAppsAsync(tenant, cancellationToken);

        // The Studio side polices version numbers itself, so it never
        // depends on the publisher to do it: version 0 (the first
        // publish, which makes it live) through version 10 may
        // publish; anything else is not a version this app has.
        if (!StudioVersioning.IsPublishableVersion(versionNo))
        {
            throw new InvalidOperationException(
                $"Version {versionNo} cannot be published. Only version 0 (the first publish) through version {StudioVersioning.MaxEditedVersions} can be published.");
        }

        StudioVersion version;
        await using (var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken))
        {
            _ = await RequireAppAsync(connection, tenant, appId, cancellationToken);
            version = await store.GetVersionAsync(connection, tenant.TenantId, appId, versionNo, cancellationToken)
                ?? throw new InvalidOperationException($"App has no version {versionNo}.");
            await connection.CommitAsync(cancellationToken);
        }

        var diagnostics = await CheckPublishableAsync(tenant, version.Design, cancellationToken);
        if (diagnostics.Count > 0)
        {
            throw new StudioPublishBlockedException(diagnostics);
        }

        // Renamed to jobConnection: the method already uses the name
        // 'connection' inside the block above, and C# (CS0136) does not
        // allow a second 'connection' in the method scope.
        await using var jobConnection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var job = await store.CreatePublishJobAsync(jobConnection, tenant.TenantId, appId, versionNo, version.Id, cancellationToken);
        await AuditAsync(jobConnection, tenant, "studio.app.publish", "app", appId.ToString(), new { versionNo, jobId = job.Id }, cancellationToken);
        await jobConnection.CommitAsync(cancellationToken);
        return job;
    }

    /// <summary>
    /// Everything Publish blocks on: the structural checks, plus
    /// every @ binding resolved against this tenant's objects and
    /// permissions. A binding that does not resolve is a broken link.
    /// </summary>
    private async Task<IReadOnlyList<DesignDiagnostic>> CheckPublishableAsync(TenantContext tenant, JsonElement design, CancellationToken cancellationToken)
    {
        var diagnostics = validator.ValidateDesign(design).ToList();

        foreach (var (pageId, componentId, path) in CollectBindings(design))
        {
            try
            {
                _ = await dataResolver.CheckPathAsync(tenant, path, cancellationToken);
            }
            catch (AtPathException ex)
            {
                diagnostics.Add(new DesignDiagnostic(pageId, componentId, "binding-bad-path",
                    $"Binding '{path}' is not a valid @ path: {ex.Message}", "incomplete-formula"));
            }
            catch (DataResolverException ex)
            {
                diagnostics.Add(new DesignDiagnostic(pageId, componentId, "binding-broken-link",
                    $"Binding '{path}' is broken: {ex.Message}", "broken-link"));
            }
            catch (PermissionDeniedException ex)
            {
                diagnostics.Add(new DesignDiagnostic(pageId, componentId, "binding-no-permission",
                    $"Binding '{path}' is broken: {ex.Message}", "broken-link"));
            }
        }

        foreach (var (pageId, componentId, path) in CollectImageBindings(design))
        {
            try
            {
                _ = await dataResolver.CheckPathAsync(tenant, path, cancellationToken);
            }
            catch (Exception ex) when (ex is AtPathException or DataResolverException or PermissionDeniedException)
            {
                diagnostics.Add(new DesignDiagnostic(pageId, componentId, "image-broken-link",
                    $"Image refers to '{path}', which is broken: {ex.Message}", "broken-link"));
            }
        }

        return diagnostics;
    }

    public async Task<IReadOnlyList<PublishJob>> ListPublishJobsAsync(TenantContext tenant, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        _ = await RequireAppAsync(connection, tenant, appId, cancellationToken);
        var jobs = await store.ListPublishJobsAsync(connection, tenant.TenantId, appId, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return jobs;
    }

    public async Task<PublishJob> GetPublishJobAsync(TenantContext tenant, Guid jobId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var job = await store.GetPublishJobAsync(connection, tenant.TenantId, jobId, cancellationToken)
            ?? throw new InvalidOperationException($"Publish job '{jobId}' was not found in this tenant.");
        await connection.CommitAsync(cancellationToken);
        return job;
    }

    // ------------------------------------------------------------ settings

    public async Task<StudioApp> SetLandingPageAsync(TenantContext tenant, Guid appId, string pageId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pageId);
        await RequireManageAppsAsync(tenant, cancellationToken);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var app = await RequireAppAsync(connection, tenant, appId, cancellationToken);
        var latest = await store.GetLatestVersionAsync(connection, tenant.TenantId, appId, cancellationToken);
        if (latest is null || !PageExists(latest.Design, pageId.Trim()))
        {
            throw new InvalidOperationException($"Page '{pageId}' does not exist in this app. Pick one of its pages as the landing page.");
        }
        await store.SetAppLandingPageAsync(connection, tenant.TenantId, appId, pageId.Trim(), cancellationToken);
        await AuditAsync(connection, tenant, "studio.app.landing_page.set", "app", appId.ToString(), new { pageId }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return await GetAppAsync(tenant, appId, cancellationToken);
    }

    public async Task<StudioApp> SetTokenLifetimeAsync(TenantContext tenant, Guid appId, int hours, CancellationToken cancellationToken = default)
    {
        await RequireManageAppsAsync(tenant, cancellationToken);
        var checkedHours = StudioVersioning.TokenLifetimeHoursOrDefault(hours);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        _ = await RequireAppAsync(connection, tenant, appId, cancellationToken);
        await store.SetAppTokenLifetimeAsync(connection, tenant.TenantId, appId, checkedHours * 3600, cancellationToken);
        await AuditAsync(connection, tenant, "studio.app.token_lifetime.set", "app", appId.ToString(), new { hours = checkedHours }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return await GetAppAsync(tenant, appId, cancellationToken);
    }

    // ------------------------------------------------------------ custom permissions

    public async Task DefineCustomPermissionAsync(TenantContext tenant, Guid appId, string name, string description, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await RequireManageAppsAsync(tenant, cancellationToken);
        var clean = name.Trim();
        if (!IsValidPermissionName(clean))
        {
            throw new InvalidOperationException(
                "A custom permission name starts with a letter and contains only letters, digits and _ — for example can_refund.");
        }
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        _ = await RequireAppAsync(connection, tenant, appId, cancellationToken);
        await store.DefineCustomPermissionAsync(connection, tenant.TenantId, appId, clean, description ?? "", cancellationToken);
        await AuditAsync(connection, tenant, "studio.app.permission.define", "app", appId.ToString(), new { name = clean }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AppCustomPermission>> ListCustomPermissionsAsync(TenantContext tenant, Guid appId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        _ = await RequireAppAsync(connection, tenant, appId, cancellationToken);
        var result = await store.ListCustomPermissionsAsync(connection, tenant.TenantId, appId, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return result;
    }

    public async Task DeleteCustomPermissionAsync(TenantContext tenant, Guid appId, string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await RequireManageAppsAsync(tenant, cancellationToken);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        _ = await RequireAppAsync(connection, tenant, appId, cancellationToken);
        await store.DeleteCustomPermissionAsync(connection, tenant.TenantId, appId, name.Trim(), cancellationToken);
        await AuditAsync(connection, tenant, "studio.app.permission.delete", "app", appId.ToString(), new { name }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    /// <summary>Grants (or removes) a custom permission for a permission set, through the Security module — the same call the platform permissions use.</summary>
    public async Task GrantCustomPermissionAsync(TenantContext tenant, Guid permissionSetId, Guid appId, string name, bool granted, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await RequireManageAppsAsync(tenant, cancellationToken);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        _ = await RequireAppAsync(connection, tenant, appId, cancellationToken);
        var defined = await store.ListCustomPermissionsAsync(connection, tenant.TenantId, appId, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        if (defined.All(p => p.Name != name.Trim()))
        {
            throw new InvalidOperationException($"App has no custom permission '{name}'. Define it first.");
        }
        await permissions.SetAppPermissionAsync(tenant, permissionSetId, appId, name.Trim(), granted, cancellationToken);
    }

    public async Task<EffectivePermissions> GetEffectivePermissionsAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        // One call: platform AND app permissions together, no
        // duplicates. App Studio and App Runner both use this.
        return await permissions.GetEffectivePermissionsAsync(tenant, cancellationToken);
    }

    // ------------------------------------------------------------ helpers

    private async Task<StudioApp> RequireAppAsync(TenantConnection connection, TenantContext tenant, Guid appId, CancellationToken cancellationToken) =>
        await store.GetAppByIdAsync(connection, tenant.TenantId, appId, cancellationToken)
            ?? throw new InvalidOperationException($"App '{appId}' was not found in this tenant.");

    /// <summary>Editing apps needs manage_apps — unless nobody in the tenant holds it yet and the caller is the tenant superadmin (first-admin bootstrap). Any other signed-in user is refused even while nobody holds it.</summary>
    private async Task RequireManageAppsAsync(TenantContext tenant, CancellationToken cancellationToken)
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

    /// <summary>Publishing needs publish_apps — unless nobody in the tenant holds it yet and the caller is the tenant superadmin (first-admin bootstrap). Any other signed-in user is refused even while nobody holds it.</summary>
    private async Task RequirePublishAppsAsync(TenantContext tenant, CancellationToken cancellationToken)
    {
        var effective = await permissions.GetEffectivePermissionsAsync(tenant, cancellationToken);
        if (effective.HasSystemPermission("publish_apps"))
        {
            return;
        }
        if (!await permissions.HasAnySystemPermissionHolderAsync(tenant, "publish_apps", cancellationToken)
            && await permissions.IsTenantSuperadminAsync(tenant, cancellationToken))
        {
            return;
        }
        throw new PermissionDeniedException("You do not have permission to publish apps.");
    }

    private static bool IsValidPermissionName(string name)
    {
        if (name.Length == 0 || (!char.IsLetter(name[0]) && name[0] != '_'))
        {
            return false;
        }
        return name.All(c => char.IsLetterOrDigit(c) || c == '_');
    }

    private static int ReadTokenLifetimeHours(JsonElement design)
    {
        if (design.TryGetProperty("tokenLifetimeHours", out var hours)
            && hours.ValueKind == JsonValueKind.Number
            && hours.TryGetInt32(out var value))
        {
            return StudioVersioning.TokenLifetimeHoursOrDefault(value);
        }
        return StudioVersioning.MainTokenHours;
    }

    private static string ReadLandingPageId(JsonElement design)
    {
        if (design.TryGetProperty("landingPageId", out var landing)
            && landing.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(landing.GetString()))
        {
            return landing.GetString()!;
        }
        // Fall back to the page marked as the landing page.
        if (design.TryGetProperty("pages", out var pages) && pages.ValueKind == JsonValueKind.Array)
        {
            foreach (var page in pages.EnumerateArray())
            {
                if (page.TryGetProperty("isLandingPage", out var isLanding)
                    && isLanding.ValueKind == JsonValueKind.True
                    && page.TryGetProperty("id", out var id)
                    && id.ValueKind == JsonValueKind.String)
                {
                    return id.GetString()!;
                }
            }
        }
        return "";
    }

    private static bool PageExists(JsonElement design, string pageId)
    {
        if (!design.TryGetProperty("pages", out var pages) || pages.ValueKind != JsonValueKind.Array)
        {
            return false;
        }
        return pages.EnumerateArray().Any(page =>
            page.TryGetProperty("id", out var id)
            && id.ValueKind == JsonValueKind.String
            && id.GetString() == pageId);
    }

    /// <summary>Every @ binding in a design, with its page and component, for the publish check.</summary>
    private static IReadOnlyList<(string? PageId, string? ComponentId, string Path)> CollectBindings(JsonElement design)
    {
        var result = new List<(string?, string?, string)>();
        if (!design.TryGetProperty("pages", out var pages) || pages.ValueKind != JsonValueKind.Array)
        {
            return result;
        }
        foreach (var page in pages.EnumerateArray())
        {
            var pageId = page.TryGetProperty("id", out var pid) && pid.ValueKind == JsonValueKind.String ? pid.GetString() : null;
            if (!page.TryGetProperty("components", out var components) || components.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (var component in components.EnumerateArray())
            {
                var componentId = component.TryGetProperty("id", out var cid) && cid.ValueKind == JsonValueKind.String ? cid.GetString() : null;
                if (!component.TryGetProperty("bindings", out var bindings) || bindings.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                foreach (var binding in bindings.EnumerateObject())
                {
                    if (binding.Value.ValueKind == JsonValueKind.String
                        && binding.Value.GetString() is { } value
                        && value.StartsWith("@", StringComparison.Ordinal))
                    {
                        result.Add((pageId, componentId, value));
                    }
                }
            }
        }
        return result;
    }

    /// <summary>Image sources that are @ paths (the others are assets-library URLs, checked structurally by the validator).</summary>
    private static IReadOnlyList<(string? PageId, string? ComponentId, string Path)> CollectImageBindings(JsonElement design)
    {
        var result = new List<(string?, string?, string)>();
        if (!design.TryGetProperty("pages", out var pages) || pages.ValueKind != JsonValueKind.Array)
        {
            return result;
        }
        foreach (var page in pages.EnumerateArray())
        {
            var pageId = page.TryGetProperty("id", out var pid) && pid.ValueKind == JsonValueKind.String ? pid.GetString() : null;
            if (!page.TryGetProperty("components", out var components) || components.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (var component in components.EnumerateArray())
            {
                var componentId = component.TryGetProperty("id", out var cid) && cid.ValueKind == JsonValueKind.String ? cid.GetString() : null;
                if (!component.TryGetProperty("props", out var props) || props.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                if (props.TryGetProperty("src", out var src)
                    && src.ValueKind == JsonValueKind.String
                    && src.GetString() is { } value
                    && value.StartsWith("@", StringComparison.Ordinal))
                {
                    result.Add((pageId, componentId, value));
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Records what a version uses in metadata_dependencies, so the
    /// Object Manager's unsafe-delete lock sees Studio apps too: a
    /// field cannot be deleted or renamed while any app version —
    /// including an old saved one — uses it. One row per hop, with the
    /// object that actually owns the field (a lookup hop moves to its
    /// target object first). A binding that does not walk is skipped
    /// here — the publish check flags it — so Save never fails on a
    /// broken binding. No permission check: recording use is not
    /// reading data.
    /// </summary>
    private async Task RecordDependenciesAsync(TenantConnection connection, Guid appId, int versionNo, string appName, JsonElement design, CancellationToken cancellationToken)
    {
        foreach (var (_, _, path) in CollectBindings(design).Concat(CollectImageBindings(design)))
        {
            AtPath parsed;
            try
            {
                parsed = AtPathParser.Parse(path);
            }
            catch (AtPathException)
            {
                continue;
            }

            if (parsed.IsReservedRoot && string.Equals(parsed.Root, "credential", StringComparison.OrdinalIgnoreCase))
            {
                if (parsed.Hops.Count > 0)
                {
                    await metadataStore.RecordDependencyAsync(connection, "app_version", appId, versionNo, appName, "credential", parsed.Hops[0], cancellationToken);
                }
                continue;
            }

            var current = await metadataStore.GetObjectByApiNameAsync(connection, parsed.Root, cancellationToken);
            if (current is null)
            {
                continue;
            }
            if (parsed.Hops.Count == 0)
            {
                await metadataStore.RecordDependencyAsync(connection, "app_version", appId, versionNo, appName, current.ApiName, null, cancellationToken);
                continue;
            }
            foreach (var hop in parsed.Hops)
            {
                var field = await metadataStore.GetFieldByApiNameAsync(connection, current.Id, hop, cancellationToken);
                if (field is null)
                {
                    break;
                }
                await metadataStore.RecordDependencyAsync(connection, "app_version", appId, versionNo, appName, current.ApiName, field.ApiName, cancellationToken);
                if (field is { Type: "lookup", LookupObjectId: not null })
                {
                    current = await metadataStore.GetObjectByIdAsync(connection, field.LookupObjectId.Value, cancellationToken);
                    if (current is null)
                    {
                        break;
                    }
                }
            }
        }
    }

    private async Task AuditAsync(TenantConnection connection, TenantContext tenant, string action, string entityType, string entityId, object details, CancellationToken cancellationToken)
    {
        await auditLog.WriteAsync(connection, tenant.UserId, action, entityType, entityId, details, cancellationToken);
    }
}
