using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Platform.Infrastructure;
using Platform.Modules.Studio;

namespace Platform.Api;

/// <summary>
/// The in-process publisher — the only publisher. App Studio's Publish
/// only inserts a queued row in studio_publish_jobs — this service does
/// the work, inside the Platform API, so a publish finishes with only
/// the API and the client running (the setup Vishal already uses; no
/// separate worker process needed).
///
/// Every 5 seconds it looks for queued jobs, claims one per tenant
/// (queued -&gt; running, in one statement, so a job can never run
/// twice), converts the saved design with the same converters and
/// pipeline, builds the generated app (a real `dotnet build` when
/// dotnet is installed, otherwise a structural check — see
/// DotNetAppBuilder.IsAvailableAsync), and only then flips the live
/// pointer: the file live.json AND the database app_publications row.
/// A failed conversion or a failed build leaves the job failed and
/// the live version exactly as it was — nothing ever goes live
/// before the build finishes.
/// </summary>
public sealed class StudioPublishService : BackgroundService
{
    private readonly ITenantConnectionFactory connectionFactory;
    private readonly IStudioStore studioStore;
    private readonly StudioPublishBuilder publishBuilder;
    private readonly IConfiguration configuration;
    private readonly ILogger<StudioPublishService> logger;
    private readonly TimeSpan pollInterval = TimeSpan.FromSeconds(5);

    public StudioPublishService(
        ITenantConnectionFactory connectionFactory,
        IStudioStore studioStore,
        StudioPublishBuilder publishBuilder,
        IConfiguration configuration,
        ILogger<StudioPublishService> logger)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(studioStore);
        ArgumentNullException.ThrowIfNull(publishBuilder);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(logger);
        this.connectionFactory = connectionFactory;
        this.studioStore = studioStore;
        this.publishBuilder = publishBuilder;
        this.configuration = configuration;
        this.logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var rootPath = PublishedAppEndpoints.ResolveRootPath(configuration);
        logger.LogInformation("Studio publisher started. Published apps live in {RootPath}.", rootPath);

        // A minute between polls would leave Vishal staring at
        // "Publishing…" — 5 seconds is quick enough without hammering
        // the database when nothing is queued.
        using var timer = new PeriodicTimer(pollInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await ProcessQueuedJobsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One bad poll must never kill the publisher.
                logger.LogError(ex, "Studio publisher poll failed.");
            }
        }
    }

    private async Task ProcessQueuedJobsAsync(CancellationToken cancellationToken)
    {
        var tenantIds = await ListTenantIdsAsync(cancellationToken);
        foreach (var tenantId in tenantIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ProcessTenantAsync(tenantId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Studio publisher failed for tenant {TenantId}.", tenantId);
            }
        }
    }

    /// <summary>tenants is a global table (no RLS), so the admin connection can list it.</summary>
    private async Task<IReadOnlyList<Guid>> ListTenantIdsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.CreateAdminConnectionAsync(cancellationToken);
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT id FROM tenants WHERE status = 'active' ORDER BY created_at",
            connection);
        var result = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.GetGuid(0));
        }

        return result;
    }

    private async Task ProcessTenantAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var tenant = new TenantContext(tenantId, Guid.Empty, TenantContext.PlatformAudience);

        // Claim one queued job. The claim commits here, so a second
        // publisher (or a restart) can never pick the same job up.
        Platform.Modules.Studio.PublishJob? job;
        await using (var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken))
        {
            job = await studioStore.ClaimQueuedPublishJobAsync(connection, tenantId, cancellationToken);
            await connection.CommitAsync(cancellationToken);
        }

        if (job is null)
        {
            return;
        }

        logger.LogInformation("Publishing app {AppId} v{Version} (job {JobId}).", job.AppId, job.VersionNo, job.Id);

        var rootPath = PublishedAppEndpoints.ResolveRootPath(configuration);
        try
        {
            await RunJobAsync(tenant, job, rootPath, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The job itself failed: record it, leave live untouched.
            logger.LogError(ex, "Publish job {JobId} failed unexpectedly.", job.Id);
            await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
            await studioStore.UpdatePublishJobAsync(connection, tenantId, job.Id, "failed", ex.Message, string.Empty, cancellationToken);
            await connection.CommitAsync(cancellationToken);
        }
    }

    private async Task RunJobAsync(TenantContext tenant, Platform.Modules.Studio.PublishJob job, string rootPath, CancellationToken cancellationToken)
    {
        // Load the app and the saved version.
        StudioApp app;
        StudioVersion version;
        await using (var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken))
        {
            app = await studioStore.GetAppByIdAsync(connection, tenant.TenantId, job.AppId, cancellationToken)
                ?? throw new InvalidOperationException($"App '{job.AppId}' was not found in this tenant.");
            version = await studioStore.GetVersionAsync(connection, tenant.TenantId, job.AppId, job.VersionNo, cancellationToken)
                ?? throw new InvalidOperationException($"App has no version {job.VersionNo}.");
            await connection.CommitAsync(cancellationToken);
        }

        var landingPageName = StudioDesignParser.Parse(version.Design).LandingPageName;

        // Convert the design to the published app's files. Any
        // converter problem fails the job here — nothing is written
        // and nothing goes live.
        var built = publishBuilder.Build(version.Design, app.Label, app.Slug, version.VersionNo);
        if (!built.Success)
        {
            var first = built.Diagnostics.FirstOrDefault();
            var error = first is null
                ? "The design could not be converted for publishing."
                : $"{first.Message} (page: {first.PageName ?? "—"}, component: {first.ComponentName ?? "—"})";
            await FailJobAsync(tenant, job, error, cancellationToken);
            return;
        }

        var bundleJob = new PublishBundleJob(
            AppId: app.Id.ToString(),
            Slug: app.Slug,
            AppName: app.Label,
            Version: version.VersionNo,
            LandingPage: landingPageName,
            TokenLifetimeHours: app.TokenLifetimeHours,
            Files: built.Files.Select(f => new PublishFile(f.RelativePath, f.Content)).ToList(),
            Diagnostics: built.Diagnostics.Select(d => new PublishDiagnostic(
                d.Code, d.Message, d.PageName, d.ComponentName, d.Kind)).ToList());

        // Write files -> build -> flip the file live pointer. Only
        // after the build passes does anything go live. The build is a
        // real `dotnet build` when dotnet is installed on this machine
        // (it is on a developer PC); where it is not, only the
        // structural check runs, and that is logged loudly — a
        // structural pass is not proof the generated C# compiles.
        IAppBuilder appBuilder;
        if (await DotNetAppBuilder.IsAvailableAsync(cancellationToken))
        {
            appBuilder = new DotNetAppBuilder();
        }
        else
        {
            logger.LogWarning(
                "dotnet is not installed on this machine, so publish of {Slug} v{Version} " +
                "runs only the structural check (balanced brackets, no empty files). " +
                "The generated C# is NOT compiled. Install the .NET SDK for a real build.",
                app.Slug, version.VersionNo);
            appBuilder = new StructuralAppBuilder();
        }

        var pipeline = new PublishPipeline(
            new FileLivePointerStore(rootPath),
            appBuilder);
        var result = await pipeline.PublishAsync(bundleJob, rootPath, cancellationToken);
        if (!result.Success)
        {
            await FailJobAsync(tenant, job, result.Error ?? "The published app failed to build.", cancellationToken);
            return;
        }

        // The build passed and the file pointer flipped. Now flip the
        // database live pointer too, so the App Switcher lists the app.
        // Renamed to liveConnection: this method already uses the name
        // 'connection' inside the block above, and C# (CS0136) does not
        // allow a second 'connection' in the method scope.
        var bundleUri = "/apps/" + app.Slug;
        await using var liveConnection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        await studioStore.PublishVersionLiveAsync(liveConnection, tenant.TenantId, app.Id, version.Id, bundleUri, cancellationToken);
        await studioStore.UpdatePublishJobAsync(liveConnection, tenant.TenantId, job.Id, "succeeded", null, bundleUri, cancellationToken);
        await liveConnection.CommitAsync(cancellationToken);

        logger.LogInformation(
            "Published {Slug} v{Version}. Live version is now v{LiveVersion}.",
            app.Slug, version.VersionNo, version.VersionNo);
    }

    private async Task FailJobAsync(TenantContext tenant, Platform.Modules.Studio.PublishJob job, string error, CancellationToken cancellationToken)
    {
        logger.LogWarning("Publish job {JobId} failed: {Error}", job.Id, error);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        await studioStore.UpdatePublishJobAsync(connection, tenant.TenantId, job.Id, "failed", error, string.Empty, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }
}
