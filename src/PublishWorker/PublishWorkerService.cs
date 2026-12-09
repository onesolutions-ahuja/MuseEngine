using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PublishWorker;

/// <summary>
/// Background service placeholder for the publish queue.
/// Phase 9 will dequeue a saved app version, run the converter's ten
/// publish steps, and flip the live pointer. Until then it does nothing
/// but stay alive, so the service can be started and monitored.
/// </summary>
public sealed class PublishWorkerService(ILogger<PublishWorkerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Publish Worker started. Publish queue: not implemented yet (Phase 9).");

        // Keep the host alive until it is stopped. The queue loop goes here.
        await Task.Delay(Timeout.Infinite, stoppingToken);
    }
}
