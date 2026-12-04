namespace ServerStartupOrchestrator.Core.Domain;

/// <summary>
/// Dependency declarations for one component. Required and optional edges both
/// participate in cycle detection; only required edges block readiness/start eligibility.
/// </summary>
public sealed record ComponentDependencyDefinition(
    string Id,
    IReadOnlyList<string> RequiredDependencies,
    IReadOnlyList<string> OptionalDependencies);
