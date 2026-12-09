using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AppRunner;

/// <summary>
/// Host for published apps. On start it loads every live app bundle from
/// the bundles root, each into its own isolated load context, and then
/// stays alive serving them. A switch loads the new version first and
/// unloads the old version after.
/// </summary>
public sealed class AppRunnerService(
    AppBundleRegistry registry,
    AppBundleStore store,
    IConfiguration configuration,
    ILogger<AppRunnerService> logger) : BackgroundService
{
    private readonly string _bundlesRoot = configuration["AppRunner:BundlesRoot"]
        ?? Path.Combine(AppContext.BaseDirectory, "published-apps");

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var bundles = store.LoadAllLive(_bundlesRoot);
        foreach (var bundle in bundles)
        {
            try
            {
                registry.Load(bundle);
                logger.LogInformation(
                    "App Runner loaded {Slug} v{Version} (landing page {LandingPage}, token lifetime {Lifetime}).",
                    bundle.Slug, bundle.Version, bundle.LandingPage, bundle.TokenLifetime);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "App Runner could not load {Slug} v{Version}.", bundle.Slug, bundle.Version);
            }
        }

        logger.LogInformation("App Runner started. {Count} published app(s) loaded.", registry.Loaded.Count);

        return Task.Delay(Timeout.Infinite, stoppingToken);
    }
}
