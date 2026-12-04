using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Configuration;

/// <summary>
/// Validated configuration for one monitored component.
/// Probe identifiers are logical code-owned IDs, never executable commands.
/// </summary>
public sealed record ComponentConfiguration(
    string Id,
    bool Enabled,
    ComponentKind Kind,
    string? ServiceName,
    string? ProcessName,
    IReadOnlyList<string> RequiredDependencies,
    IReadOnlyList<string> OptionalDependencies,
    IReadOnlyList<string> ProbeSet,
    ManagementPolicy ActionPolicy,
    int? ServiceStartTimeoutSeconds,
    int? ReadinessTimeoutSeconds,
    string? SqlServer,
    string? SqlInstance,
    string? SqlDatabase,
    string? HttpUrl,
    int? ExpectedHttpStatusCode,
    string? TcpHost,
    int? TcpPort,
    int? StableRunningSeconds)
{
    public string? SqlConnectionString { get; init; }

    public ComponentDependencyDefinition ToDependencyDefinition() =>
        new(Id, RequiredDependencies, OptionalDependencies);
}
