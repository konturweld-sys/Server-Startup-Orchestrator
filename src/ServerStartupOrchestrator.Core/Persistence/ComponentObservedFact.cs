using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>Read-only, timestamped observation of one managed component.</summary>
public sealed record ComponentObservedFact(
    string ComponentId,
    ServiceStatus ServiceStatus,
    ReadinessStatus Readiness,
    DateTime ObservedAtUtc,
    string? Diagnostic = null);

public interface IComponentFactObserver
{
    Task<ComponentObservedFact> ObserveAsync(string componentId, CancellationToken ct);
}
