using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Probes;
using ServerStartupOrchestrator.Worker.Services;

namespace ServerStartupOrchestrator.Worker.Probes;

public sealed class ServiceRunningOnlyProbe(
    IServiceControllerClientFactory controllers,
    string serviceName,
    string probeId = "service-running") : TimedReadinessProbe(probeId)
{
    protected override Task<(ReadinessStatus, ProbeFailureKind, bool, string)> ExecuteCoreAsync(
        ProbeContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var controller = controllers.Create(serviceName);
        var status = controller.Status;
        return Task.FromResult(status == ServiceStatus.Running
            ? (ReadinessStatus.Ready, ProbeFailureKind.None, false, $"Windows service '{serviceName}' is Running.")
            : (ReadinessStatus.NotReady, status == ServiceStatus.Unknown ? ProbeFailureKind.ProbeError : ProbeFailureKind.ServicePending,
                true, $"Windows service '{serviceName}' is '{status}', not Running."));
    }
}
