namespace ServerStartupOrchestrator.Core.Configuration;

public sealed record ComponentRegistryLoadResult(
    bool IsValid,
    IReadOnlyList<ComponentConfiguration> Components,
    IReadOnlyList<string> TopologicalOrder,
    IReadOnlyList<string> Errors);
