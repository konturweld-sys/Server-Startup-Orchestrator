using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Scheduling;

/// <summary>Supplies read-only load samples covering the requested recent window.</summary>
public interface IServerLoadProvider
{
    ValueTask<IReadOnlyList<ServerLoadSnapshot>> GetWindowAsync(
        TimeSpan window,
        CancellationToken cancellationToken);
}
