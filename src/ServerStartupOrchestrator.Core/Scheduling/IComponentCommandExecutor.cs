namespace ServerStartupOrchestrator.Core.Scheduling;

/// <summary>The only scheduler-facing boundary allowed to issue a service start request.</summary>
public interface IComponentCommandExecutor
{
    Task StartServiceAsync(string serviceName, CancellationToken cancellationToken);

    /// <summary>Timeout-aware command boundary; legacy/test adapters may delegate to the basic overload.</summary>
    Task StartServiceAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken) =>
        StartServiceAsync(serviceName, cancellationToken);
}
