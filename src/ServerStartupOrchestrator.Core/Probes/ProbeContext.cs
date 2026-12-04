namespace ServerStartupOrchestrator.Core.Probes;

public sealed record ProbeContext(
    string ProbeId,
    string ComponentId,
    TimeSpan Timeout);
