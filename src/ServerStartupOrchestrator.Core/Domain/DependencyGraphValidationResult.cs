namespace ServerStartupOrchestrator.Core.Domain;

/// <summary>
/// Result of validating the configured component dependency graph.
/// TopologicalOrder is populated only when the complete graph is valid.
/// </summary>
public sealed record DependencyGraphValidationResult(
    bool IsValid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> TopologicalOrder);
