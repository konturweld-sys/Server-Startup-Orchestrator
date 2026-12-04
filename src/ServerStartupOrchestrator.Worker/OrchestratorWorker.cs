using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ServerStartupOrchestrator.Worker;

/// <summary>
/// Windows Service host placeholder. Core runtime and Windows infrastructure
/// adapters are composed in the subsequent Stage 5 implementation steps.
/// </summary>
public sealed class OrchestratorWorker(ILogger<OrchestratorWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Server Startup Orchestrator Worker host is running.");

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal Windows Service shutdown.
        }

        logger.LogInformation("Server Startup Orchestrator Worker host is stopping.");
    }
}
