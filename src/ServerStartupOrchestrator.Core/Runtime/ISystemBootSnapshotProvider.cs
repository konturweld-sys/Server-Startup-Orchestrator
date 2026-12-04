using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Runtime;

/// <summary>Provides reliable OS boot identity without relying on wrapping uptime counters.</summary>
public interface ISystemBootSnapshotProvider
{
    ValueTask<SystemBootSnapshot> GetSnapshotAsync(CancellationToken cancellationToken);
}
