namespace ServerStartupOrchestrator.Core.Configuration;

public sealed record ConfigurationLoadResult(
    bool IsValid,
    OrchestratorConfiguration? Configuration,
    IReadOnlyList<string> Errors);
