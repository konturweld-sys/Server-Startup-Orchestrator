using ServerStartupOrchestrator.Core.Configuration;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;
using ServerStartupOrchestrator.Core.Scheduling;
using ServerStartupOrchestrator.Worker.Probes;

namespace ServerStartupOrchestrator.Worker.Services;

/// <summary>
/// Creates a short-lived SCM handle per operation. Only explicitly configured
/// WindowsService + StartIfStopped components are eligible for Start.
/// </summary>
public sealed class WindowsServiceExecutorAndObserver : IComponentFactObserver, IComponentCommandExecutor
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private readonly IReadOnlyDictionary<string, ComponentConfiguration> _components;
    private readonly IServiceControllerClientFactory _controllers;
    private readonly ReadinessProbeFactory _probeFactory;
    private readonly TimeProvider _timeProvider;

    public WindowsServiceExecutorAndObserver(
        IEnumerable<ComponentConfiguration> components,
        IServiceControllerClientFactory controllers,
        ReadinessProbeFactory probeFactory,
        TimeProvider? timeProvider = null)
    {
        _components = components.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        _controllers = controllers ?? throw new ArgumentNullException(nameof(controllers));
        _probeFactory = probeFactory ?? throw new ArgumentNullException(nameof(probeFactory));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ComponentObservedFact> ObserveAsync(string componentId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_components.TryGetValue(componentId, out var component))
            return Unknown(componentId, "Component is not present in the validated registry.");

        var serviceStatus = component.ServiceName is not null
            ? ReadServiceStatus(component.ServiceName)
            : component.Kind == ComponentKind.ManagedProcess
                ? (ProcessExistsProbe.Exists(component.ProcessName!) ? ServiceStatus.Running : ServiceStatus.Stopped)
                : ServiceStatus.Unknown;

        var timeout = TimeSpan.FromSeconds(component.ReadinessTimeoutSeconds ?? 120);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var started = _timeProvider.GetTimestamp();
        var results = new List<string>();
        var readiness = ReadinessStatus.Ready;

        foreach (var probe in _probeFactory.Create(component))
        {
            var remaining = timeout - _timeProvider.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                readiness = ReadinessStatus.Unknown;
                results.Add("Readiness timeout exhausted.");
                break;
            }

            try
            {
                var result = await probe.ExecuteAsync(
                    new ServerStartupOrchestrator.Core.Probes.ProbeContext(
                        probe.ProbeId, component.Id, remaining), timeoutCts.Token).ConfigureAwait(false);
                results.Add(result.Summary);
                if (result.Status == ReadinessStatus.NotReady)
                    readiness = ReadinessStatus.NotReady;
                else if (result.Status == ReadinessStatus.Unknown && readiness != ReadinessStatus.NotReady)
                    readiness = ReadinessStatus.Unknown;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                readiness = ReadinessStatus.Unknown;
                results.Add("Probe exception: " + ex.Message);
            }
        }

        if (serviceStatus == ServiceStatus.Unknown && component.ServiceName is not null)
            readiness = ReadinessStatus.Unknown;

        return new ComponentObservedFact(component.Id, serviceStatus, readiness,
            _timeProvider.GetUtcNow().UtcDateTime, string.Join(" | ", results));
    }

    public Task StartServiceAsync(string serviceName, CancellationToken cancellationToken) =>
        StartServiceAsync(serviceName, TimeSpan.FromSeconds(120), cancellationToken);

    public async Task StartServiceAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(timeout));

        var authorized = _components.Values.Any(component =>
            component.Kind == ComponentKind.WindowsService &&
            component.ActionPolicy == ManagementPolicy.StartIfStopped &&
            string.Equals(component.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase));
        if (!authorized)
            throw new InvalidOperationException(
                $"SCM Start is not authorized for service '{serviceName}' by the validated component policy.");

        cancellationToken.ThrowIfCancellationRequested();
        var startWasInvoked = false;

        using var controller = _controllers.Create(serviceName);
        try
        {
            var status = controller.Status;
            if (status == ServiceStatus.Running)
                return;
            if (status != ServiceStatus.Stopped)
                throw new TimeoutException(
                    $"Service '{serviceName}' is in transitional or unknown state '{status}'; command outcome is ambiguous.");

            controller.Start();
            startWasInvoked = true;

            var waitStarted = _timeProvider.GetTimestamp();
            while (_timeProvider.GetElapsedTime(waitStarted) < timeout)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (controller.Status == ServiceStatus.Running)
                    return;
                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            }

            throw new TimeoutException(
                $"Service '{serviceName}' did not reach Running within {timeout.TotalSeconds:0} seconds.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && startWasInvoked)
        {
            throw new TimeoutException(
                $"Start outcome for '{serviceName}' is ambiguous because cancellation occurred after Start was invoked.");
        }
        catch (Exception ex) when (startWasInvoked &&
                                   ex is not TimeoutException &&
                                   ex is not OperationCanceledException)
        {
            throw new TimeoutException(
                $"Start outcome for '{serviceName}' is ambiguous after Start was invoked: {ex.Message}", ex);
        }
    }

    private ServiceStatus ReadServiceStatus(string serviceName)
    {
        try
        {
            using var controller = _controllers.Create(serviceName);
            return controller.Status;
        }
        catch (InvalidOperationException)
        {
            return ServiceStatus.Unknown;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return ServiceStatus.Unknown;
        }
        catch (UnauthorizedAccessException)
        {
            return ServiceStatus.Unknown;
        }
    }

    private ComponentObservedFact Unknown(string id, string reason) =>
        new(id, ServiceStatus.Unknown, ReadinessStatus.Unknown,
            _timeProvider.GetUtcNow().UtcDateTime, reason);
}
