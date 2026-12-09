using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;

namespace PublishWorker;

/// <summary>
/// Background service for the publish queue. It dequeues a saved app
/// version, runs the converter's publish steps (validate -> write files
/// -> build -> flip live), and logs the result. One bad job never stops
/// the worker: the error is logged and the next job runs.
/// </summary>
public sealed class PublishWorkerService(
    PublishQueue queue,
    PublishPipeline pipeline,
    IConfiguration configuration,
    ILogger<PublishWorkerService> logger) : BackgroundService
{
    private readonly string _rootPath = configuration["Publish:RootPath"]
        ?? Path.Combine(AppContext.BaseDirectory, "published-apps");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Publish Worker started. Publishing to {RootPath}.", _rootPath);

        await foreach (var job in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                var result = await pipeline.PublishAsync(job, _rootPath, stoppingToken);
                if (result.Success)
                {
                    logger.LogInformation(
                        "Published {Slug} v{Version}. Live version is now v{LiveVersion}.",
                        job.Slug, job.Version, result.LiveVersion);
                }
                else
                {
                    logger.LogWarning(
                        "Publish of {Slug} v{Version} failed: {Error}",
                        job.Slug, job.Version, result.Error);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Publish of {Slug} v{Version} failed unexpectedly.", job.Slug, job.Version);
            }
        }
    }
}
