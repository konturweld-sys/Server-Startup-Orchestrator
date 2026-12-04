namespace ServerStartupOrchestrator.Core.Scheduling;

/// <summary>The only scheduler-facing boundary allowed to issue a service start request.</summary>
public interface IComponentCommandExecutor
{
    Task StartServiceAsync(string serviceName, CancellationToken cancellationToken);
}
