using ServerStartupOrchestrator.Core.Configuration;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Notifications;
using ServerStartupOrchestrator.Core.Persistence;
using ServerStartupOrchestrator.Core.Scheduling;

namespace ServerStartupOrchestrator.Core.Runtime;

/// <summary>
/// Owns the complete Core watchdog lifecycle. Host-specific code supplies boot facts,
/// component observations, load samples, command execution, and notification delivery.
/// </summary>
public sealed class OrchestratorRuntimeLoop(
    OrchestratorConfiguration configuration,
    StartupReconciliationPipeline startupReconciliation,
    ISystemBootSnapshotProvider bootSnapshotProvider,
    IComponentFactObserver componentObserver,
    RecoveryStateCoordinator recoveryCoordinator,
    DagLaunchScheduler launchScheduler,
    DiagnosticNotificationDispatcher notifications,
    IOrchestratorClock? clock = null,
    int maximumConcurrentObservations = 8,
    IRuntimeStatusPublisher? statusPublisher = null,
    IServerLoadProvider? statusLoadProvider = null)
{
    private readonly OrchestratorConfiguration _configuration =
        configuration ?? throw new ArgumentNullException(nameof(configuration));
    private readonly StartupReconciliationPipeline _startup =
        startupReconciliation ?? throw new ArgumentNullException(nameof(startupReconciliation));
    private readonly ISystemBootSnapshotProvider _boot =
        bootSnapshotProvider ?? throw new ArgumentNullException(nameof(bootSnapshotProvider));
    private readonly IComponentFactObserver _observer =
        componentObserver ?? throw new ArgumentNullException(nameof(componentObserver));
    private readonly RecoveryStateCoordinator _recovery =
        recoveryCoordinator ?? throw new ArgumentNullException(nameof(recoveryCoordinator));
    private readonly DagLaunchScheduler _scheduler =
        launchScheduler ?? throw new ArgumentNullException(nameof(launchScheduler));
    private readonly DiagnosticNotificationDispatcher _notifications =
        notifications ?? throw new ArgumentNullException(nameof(notifications));
    private readonly IOrchestratorClock _clock = clock ?? new SystemOrchestratorClock();
    private readonly int _maximumConcurrentObservations = maximumConcurrentObservations >= 1
        ? maximumConcurrentObservations
        : throw new ArgumentOutOfRangeException(nameof(maximumConcurrentObservations));
    private readonly IRuntimeStatusPublisher? _statusPublisher = statusPublisher;
    private readonly IServerLoadProvider? _statusLoadProvider = statusLoadProvider;
    private DateTimeOffset _startedAtUtc;
    private long _tickNumber;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _startedAtUtc = _clock.UtcNow.ToUniversalTime();
        var stabilization = TimeSpan.FromSeconds(_configuration.General.InitialStabilizationSeconds);
        if (stabilization > TimeSpan.Zero)
            await _clock.DelayAsync(stabilization, cancellationToken).ConfigureAwait(false);

        StartupGateState gate;
        try
        {
            var bootSnapshot = await _boot.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            gate = await _startup.RunAsync(bootSnapshot, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            gate = new StartupGateState(false, false, false, RestartKind.Indeterminate,
                new HashSet<string>(_configuration.Components.Where(component => component.Enabled)
                    .Select(component => component.Id), StringComparer.OrdinalIgnoreCase),
                "Initial startup reconciliation failed: " + exception.Message);
        }
        PublishGateEvent(gate);

        while (!cancellationToken.IsCancellationRequested)
        {
            var cycleStarted = _clock.GetTimestamp();
            RecoveryStateSnapshot? snapshot = null;
            SchedulingCycleResult? schedulingResult = null;
            IReadOnlyDictionary<string, ComponentObservedFact> observations =
                new Dictionary<string, ComponentObservedFact>(StringComparer.OrdinalIgnoreCase);

            try
            {
                observations = await ObserveAllAsync(cancellationToken).ConfigureAwait(false);

                if (!gate.IsBootReconciled)
                {
                    // A failed/indeterminate initial boot commit is retried until durable
                    // boot identity is established; successful boot reconciliation is never repeated.
                    var retryBootSnapshot = await _boot.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
                    gate = await _startup.RunAsync(retryBootSnapshot, cancellationToken).ConfigureAwait(false);
                    PublishGateEvent(gate);
                }

                snapshot = await _recovery.LoadValidatedAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new RecoveryStateCorruptException("Recovery state is missing during watchdog cycle.");

                // A scheduler-issued action is reconciled on the next tick even when the
                // original startup gate was already open. This resolves stopped-after-Issued
                // outcomes instead of leaving their durable intents pending indefinitely.
                if (gate.IsBootReconciled &&
                    (gate.UnresolvedComponentIds.Count > 0 || snapshot.PendingActions.Count > 0))
                {
                    gate = await _startup.ReconcileOutstandingAsync(gate, observations, cancellationToken).ConfigureAwait(false);
                    PublishGateEvent(gate);
                    snapshot = await _recovery.LoadValidatedAsync(cancellationToken).ConfigureAwait(false)
                        ?? throw new RecoveryStateCorruptException("Recovery state disappeared after outstanding reconciliation.");
                }

                schedulingResult = await _scheduler.ScheduleAsync(
                    new SchedulingCycleContext(GetExecutionGate(gate), _configuration.Components, observations,
                        snapshot, _clock.UtcNow.ToUniversalTime(),
                        _configuration.General.ServiceStartTimeoutSeconds, GetMaintenanceComponentIds()),
                    cancellationToken).ConfigureAwait(false);
                var committedAfterSchedule = await _recovery.LoadValidatedAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new RecoveryStateCorruptException("Recovery state disappeared after scheduler execution.");
                snapshot = committedAfterSchedule;
                PublishSchedulingEvents(schedulingResult, committedAfterSchedule);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                var eventCode = exception switch
                {
                    RecoveryStateCorruptException => "RecoveryStateLoadFailed",
                    IOException or UnauthorizedAccessException => "RecoveryStateStorageFailed",
                    _ => "WatchdogCycleFailed"
                };
                var failure = CloseGateForStorageFailure(gate, exception, eventCode);
                gate = failure.Gate;
                // Publish only after the local execution gate has been replaced by its
                // fail-closed state, so notification delivery cannot precede gate closure.
                _notifications.TryEnqueue(failure.Event);
            }

            await PublishRuntimeStatusAsync(snapshot, observations, gate, schedulingResult, cancellationToken).ConfigureAwait(false);

            var interval = TimeSpan.FromSeconds(_configuration.General.MonitoringIntervalSeconds);
            var elapsed = _clock.GetElapsedTime(cycleStarted);
            TimeSpan remaining;
            if (elapsed < interval)
            {
                remaining = interval - elapsed;
            }
            else
            {
                var remainderTicks = elapsed.Ticks % interval.Ticks;
                remaining = remainderTicks == 0
                    ? TimeSpan.Zero
                    : TimeSpan.FromTicks(interval.Ticks - remainderTicks);
            }

            if (remaining > TimeSpan.Zero)
                await _clock.DelayAsync(remaining, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PublishRuntimeStatusAsync(
        RecoveryStateSnapshot? state,
        IReadOnlyDictionary<string, ComponentObservedFact> observations,
        StartupGateState gate,
        SchedulingCycleResult? schedulingResult,
        CancellationToken cancellationToken)
    {
        if (_statusPublisher is null)
            return;

        ServerLoadSnapshot? load = null;
        if (_statusLoadProvider is not null)
        {
            try
            {
                var samples = await _statusLoadProvider.GetWindowAsync(TimeSpan.FromSeconds(1), cancellationToken)
                    .ConfigureAwait(false);
                load = samples.LastOrDefault(sample => sample.IsKnown);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Status publication must not interrupt the watchdog; load is explicitly Unknown.
            }
        }

        var components = new List<ComponentRuntimeStatusItem>();
        foreach (var component in _configuration.Components.Where(item => item.Enabled))
        {
            observations.TryGetValue(component.Id, out var fact);
            RecoveryIncidentState? incident = null;
            if (state is not null)
                state.Incidents.TryGetValue(component.Id, out incident);
            var service = fact?.ServiceStatus ?? ServiceStatus.Unknown;
            var readiness = fact?.Readiness ?? ReadinessStatus.Unknown;
            ScheduledComponentResult? scheduled = null;
            if (schedulingResult is not null)
                schedulingResult.Components.TryGetValue(component.Id, out scheduled);
            var orchestration = scheduled?.Status switch
            {
                ScheduledComponentStatus.Healthy => OrchestrationState.Healthy,
                ScheduledComponentStatus.ObserveOnly or ScheduledComponentStatus.Pending => OrchestrationState.Pending,
                ScheduledComponentStatus.AwaitingReadiness => OrchestrationState.ProbingReadiness,
                ScheduledComponentStatus.BlockedByDependency => OrchestrationState.BlockedByDependency,
                ScheduledComponentStatus.Critical => OrchestrationState.Critical,
                ScheduledComponentStatus.WaitingForRetry => OrchestrationState.RecoveryPending,
                ScheduledComponentStatus.DeferredByLoad => OrchestrationState.DeferredByLoad,
                ScheduledComponentStatus.StartIssued => OrchestrationState.StartingService,
                ScheduledComponentStatus.Unknown => OrchestrationState.ReadinessUnknown,
                ScheduledComponentStatus.MaintenancePaused => OrchestrationState.MaintenancePaused,
                _ => incident?.IsCritical == true
                    ? OrchestrationState.Critical
                    : service == ServiceStatus.Running && readiness == ReadinessStatus.Ready
                        ? OrchestrationState.Healthy
                        : readiness == ReadinessStatus.NotReady
                            ? OrchestrationState.Degraded
                            : readiness == ReadinessStatus.Unknown
                                ? OrchestrationState.ReadinessUnknown
                                : service == ServiceStatus.Stopped
                                    ? OrchestrationState.Pending
                                    : OrchestrationState.Degraded
            };

            components.Add(new ComponentRuntimeStatusItem(
                component.Id,
                component.ActionPolicy,
                service,
                readiness,
                orchestration,
                incident?.IsOpen == true ? incident.IncidentId : null,
                incident?.AttemptsIssued ?? 0,
                _configuration.General.MaxStartAttempts,
                scheduled?.Reason ?? fact?.Diagnostic ??
                    (fact is null ? "No observation is available for this tick." : string.Empty)));
        }

        var effectiveGate = GetExecutionGate(gate);
        var snapshot = new RuntimeStatusSnapshot(
            Interlocked.Increment(ref _tickNumber),
            _clock.UtcNow.ToUniversalTime(),
            _startedAtUtc,
            load,
            effectiveGate,
            _configuration.General.DryRun,
            _configuration.General.ActionsEnabled,
            state?.BootBaseline,
            state?.ActiveRebootMarker,
            components);
        _statusPublisher.Publish(snapshot);
    }

    private async Task<IReadOnlyDictionary<string, ComponentObservedFact>> ObserveAllAsync(
        CancellationToken cancellationToken)
    {
        using var concurrency = new SemaphoreSlim(_maximumConcurrentObservations, _maximumConcurrentObservations);
        var tasks = _configuration.Components
            .Where(component => component.Enabled)
            .Select(async component =>
            {
                await concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    return await ObserveOneAsync(component, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    concurrency.Release();
                }
            });
        var facts = await Task.WhenAll(tasks).ConfigureAwait(false);
        return facts.ToDictionary(fact => fact.ComponentId, StringComparer.OrdinalIgnoreCase);
    }

    private async Task<ComponentObservedFact> ObserveOneAsync(
        ComponentConfiguration component,
        CancellationToken cancellationToken)
    {
        var timeoutSeconds = component.ReadinessTimeoutSeconds ??
            _configuration.General.ReadinessTimeoutSeconds;
        var timeout = TimeSpan.FromSeconds(timeoutSeconds);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        try
        {
            var fact = await _observer.ObserveAsync(component.Id, timeoutSource.Token)
                .WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            if (fact is null ||
                !string.Equals(fact.ComponentId, component.Id, StringComparison.OrdinalIgnoreCase) ||
                fact.ObservedAtUtc.Kind != DateTimeKind.Utc)
            {
                return UnknownFact(component.Id, "Observer returned an invalid component identity or timestamp.");
            }

            var age = _clock.UtcNow - new DateTimeOffset(fact.ObservedAtUtc);
            if (age < TimeSpan.Zero || age > timeout)
                return UnknownFact(component.Id, "Observer returned a future-dated or stale readiness fact.");
            return fact;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            timeoutSource.Cancel();
            return UnknownFact(component.Id, $"Observation exceeded its {timeout.TotalSeconds:0}-second timeout.");
        }
        catch (OperationCanceledException)
        {
            return UnknownFact(component.Id, $"Observation was cancelled after its {timeout.TotalSeconds:0}-second timeout.");
        }
        catch (Exception exception)
        {
            return UnknownFact(component.Id, "Observation failed: " + exception.Message);
        }
    }

    private ComponentObservedFact UnknownFact(string componentId, string diagnostic) =>
        new(componentId, ServiceStatus.Unknown, ReadinessStatus.Unknown,
            _clock.UtcNow.UtcDateTime, diagnostic);

    private (StartupGateState Gate, OrchestratorEvent Event) CloseGateForStorageFailure(
        StartupGateState gate,
        Exception exception,
        string eventCode)
    {
        var unresolved = new HashSet<string>(gate.UnresolvedComponentIds, StringComparer.OrdinalIgnoreCase);
        foreach (var component in _configuration.Components.Where(component => component.Enabled))
            unresolved.Add(component.Id);

        var item = new OrchestratorEvent(Guid.NewGuid(), _clock.UtcNow.ToUniversalTime(),
            "orchestrator", null, eventCode, "Critical",
            "Watchdog has closed the SCM gate after a durable-state or cycle failure: " + exception.Message,
            OrchestratorEventSeverity.Critical);
        var closedGate = gate with
        {
            CanExecuteScmCommands = false,
            IsIntentReconciliationCompleted = false,
            UnresolvedComponentIds = unresolved,
            SummaryReason = item.Reason
        };
        return (closedGate, item);
    }

    private IReadOnlySet<string>? GetMaintenanceComponentIds()
    {
        if (!_configuration.Maintenance.Enabled)
            return null;
        if (_configuration.Maintenance.Scope.Equals("All", StringComparison.OrdinalIgnoreCase))
            return new HashSet<string>(_configuration.Components.Select(component => component.Id),
                StringComparer.OrdinalIgnoreCase);
        return new HashSet<string>(_configuration.Maintenance.ComponentIds, StringComparer.OrdinalIgnoreCase);
    }

    private StartupGateState GetExecutionGate(StartupGateState gate)
    {
        if (_configuration.Maintenance.Enabled &&
            _configuration.Maintenance.Scope.Equals("All", StringComparison.OrdinalIgnoreCase))
            return gate with
            {
                CanExecuteScmCommands = false,
                SummaryReason = "Maintenance mode is enabled for all components. " + gate.SummaryReason
            };
        if (!_configuration.General.Enabled)
            return gate with { CanExecuteScmCommands = false, SummaryReason = "Orchestrator is disabled by configuration. " + gate.SummaryReason };
        if (_configuration.General.DryRun || !_configuration.General.ActionsEnabled)
            return gate with
            {
                CanExecuteScmCommands = false,
                SummaryReason = "SCM commands are disabled by configuration (DryRun=true or ActionsEnabled=false). " + gate.SummaryReason
            };
        return gate;
    }

    private void PublishGateEvent(StartupGateState gate)
    {
        var effective = GetExecutionGate(gate);
        var state = effective.CanExecuteScmCommands ? "Open" :
            effective.RestartKind == RestartKind.Indeterminate ? "Indeterminate" : "Closed";
        var storageFailure = effective.SummaryReason.Contains("durable", StringComparison.OrdinalIgnoreCase) ||
            effective.SummaryReason.Contains("storage", StringComparison.OrdinalIgnoreCase) ||
            effective.SummaryReason.Contains("corrupt", StringComparison.OrdinalIgnoreCase) ||
            effective.SummaryReason.Contains("persistence", StringComparison.OrdinalIgnoreCase) ||
            effective.SummaryReason.Contains("not committed", StringComparison.OrdinalIgnoreCase);
        var severity = storageFailure || effective.RestartKind == RestartKind.Indeterminate
            ? OrchestratorEventSeverity.Critical
            : effective.CanExecuteScmCommands ? OrchestratorEventSeverity.Information
            : OrchestratorEventSeverity.Warning;
        var eventCode = storageFailure ? "StartupGateStorageFailure" : "StartupGateChanged";
        _notifications.TryEnqueue(new OrchestratorEvent(
            Guid.NewGuid(), _clock.UtcNow.ToUniversalTime(), "startup-gate", null,
            eventCode, state, effective.SummaryReason, severity));
    }

    private void PublishSchedulingEvents(SchedulingCycleResult result, RecoveryStateSnapshot snapshot)
    {
        foreach (var component in result.Components.Values)
        {
            snapshot.Incidents.TryGetValue(component.ComponentId, out var incident);
            var severity = component.Status switch
            {
                ScheduledComponentStatus.Critical => OrchestratorEventSeverity.Critical,
                ScheduledComponentStatus.Unknown or ScheduledComponentStatus.BlockedByDependency or
                    ScheduledComponentStatus.AwaitingReadiness or ScheduledComponentStatus.DeferredByLoad or
                    ScheduledComponentStatus.WaitingForRetry => OrchestratorEventSeverity.Warning,
                _ => OrchestratorEventSeverity.Information
            };
            _notifications.TryEnqueue(new OrchestratorEvent(
                Guid.NewGuid(), _clock.UtcNow.ToUniversalTime(), component.ComponentId,
                incident?.IncidentId, "ComponentState", component.Status.ToString(),
                component.Reason, severity));
        }

        foreach (var diagnostic in result.Diagnostics)
        {
            if (diagnostic.EventCode is "DeferredByLoad" or "ObserveOnlyStopped")
                continue;
            snapshot.Incidents.TryGetValue(diagnostic.ComponentId, out var incident);
            _notifications.TryEnqueue(new OrchestratorEvent(
                Guid.NewGuid(), _clock.UtcNow.ToUniversalTime(), diagnostic.ComponentId,
                incident?.IncidentId, diagnostic.EventCode, diagnostic.EventCode,
                diagnostic.Reason, OrchestratorEventSeverity.Warning));
        }
    }

}
