using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Probes;

public sealed record ProbeResult(
    string ProbeId,
    string ComponentId,
    ReadinessStatus Status,
    DateTimeOffset ObservedAtUtc,
    TimeSpan Duration,
    ProbeFailureKind FailureKind,
    bool Retryable,
    string Summary);
