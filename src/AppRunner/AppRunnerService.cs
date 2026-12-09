using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AppRunner;

/// <summary>
/// Host placeholder for published apps. Phase 9 will load a published
/// app bundle into its own isolated load context, serve it, apply the
/// app's token lifetime, and unload the old version after a switch.
/// Until then it does nothing but stay alive.
/// </summary>
public sealed class AppRunnerService(ILogger<AppRunnerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("App Runner started. No published apps loaded yet (Phase 9).");

        await Task.Delay(Timeout.Infinite, stoppingToken);
    }
}
