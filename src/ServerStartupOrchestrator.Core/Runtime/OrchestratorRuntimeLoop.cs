using System.Security.Cryptography;
using System.Text;
using ServerStartupOrchestrator.Core.Commands;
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
    RuntimeStatusSnapshotProvider? statusPublisher = null,
    Func<ServerLoadSnapshot?>? latestLoadSnapshot = null,
    MaintenanceManager? maintenanceManager = null)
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
    private readonly RuntimeStatusSnapshotProvider? _statusPublisher = statusPublisher;
    private readonly Func<ServerLoadSnapshot?>? _latestLoadSnapshot = latestLoadSnapshot;
    private readonly MaintenanceManager? _maintenanceManager = maintenanceManager;
    private long _tickNumber;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startedAtUtc = _clock.UtcNow.ToUniversalTime();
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
        var startupSummaryPublished = false;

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
                var snapshotBeforeCycle = snapshot;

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

                var result = await _scheduler.ScheduleAsync(
                    new SchedulingCycleContext(GetExecutionGate(gate), _configuration.Components, observations,
                        snapshot, _clock.UtcNow.ToUniversalTime(),
                        _configuration.General.ServiceStartTimeoutSeconds, GetMaintenanceComponentIds(),
                        _maintenanceManager),
                    cancellationToken).ConfigureAwait(false);
                var committedAfterSchedule = await _recovery.LoadValidatedAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new RecoveryStateCorruptException("Recovery state disappeared after scheduler execution.");
                snapshot = committedAfterSchedule;
                schedulingResult = result;
                PublishSchedulingEvents(result, snapshotBeforeCycle, committedAfterSchedule);
                if (!startupSummaryPublished && gate.IsBootReconciled &&
                    snapshot.BootBaseline is { } bootBaseline)
                {
                    startupSummaryPublished = await TryPublishOsBootSummaryAsync(
                        result, bootBaseline.LastKnownBootId, cancellationToken).ConfigureAwait(false);
                }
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

            if (_statusPublisher is not null)
                _statusPublisher.Publish(CreateRuntimeStatusSnapshot(
                    startedAtUtc, gate, observations, snapshot, schedulingResult));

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

    private RuntimeStatusSnapshot CreateRuntimeStatusSnapshot(
        DateTimeOffset startedAtUtc,
        StartupGateState gate,
        IReadOnlyDictionary<string, ComponentObservedFact> observations,
        RecoveryStateSnapshot? recoveryState,
        SchedulingCycleResult? schedulingResult)
    {
        ServerLoadSnapshot load;
        try
        {
            load = _latestLoadSnapshot?.Invoke() ??
                new ServerLoadSnapshot(null, null, _clock.UtcNow.ToUniversalTime());
        }
        catch
        {
            load = new ServerLoadSnapshot(null, null, _clock.UtcNow.ToUniversalTime());
        }

        var effectiveGate = GetExecutionGate(gate);
        var components = _configuration.Components.Select(component =>
        {
            observations.TryGetValue(component.Id, out var fact);
            ScheduledComponentResult? scheduled = null;
            if (schedulingResult is not null)
                schedulingResult.Components.TryGetValue(component.Id, out scheduled);
            RecoveryIncidentState? incident = null;
            if (recoveryState is not null)
                recoveryState.Incidents.TryGetValue(component.Id, out incident);

            var state = scheduled?.Status ??
                (fact?.ServiceStatus == ServiceStatus.Running && fact.Readiness == ReadinessStatus.Ready
                    ? ScheduledComponentStatus.Healthy
                    : ScheduledComponentStatus.Unknown);
            var diagnostic = scheduled?.Reason ?? fact?.Diagnostic ??
                (component.Enabled ? "No completed orchestration result is available." : "Component is disabled.");

            return new ComponentRuntimeStatusItem(
                component.Id,
                component.ActionPolicy,
                fact?.ServiceStatus ?? ServiceStatus.Unknown,
                fact?.Readiness ?? ReadinessStatus.Unknown,
                state,
                incident is { IsOpen: true } ? incident.IncidentId : null,
                incident?.AttemptsIssued ?? 0,
                _configuration.General.MaxStartAttempts,
                diagnostic);
        }).ToArray();

        return new RuntimeStatusSnapshot(
            Interlocked.Increment(ref _tickNumber),
            _clock.UtcNow.ToUniversalTime(),
            startedAtUtc,
            load,
            new RuntimeGateStatus(
                effectiveGate.CanExecuteScmCommands,
                effectiveGate.RestartKind,
                effectiveGate.SummaryReason,
                effectiveGate.UnresolvedComponentIds.ToArray()),
            _configuration.General.DryRun,
            _configuration.General.ActionsEnabled,
            recoveryState?.BootBaseline,
            recoveryState?.ActiveRebootMarker,
            components);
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
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_configuration.Maintenance.Enabled)
        {
            if (_configuration.Maintenance.Scope.Equals("All", StringComparison.OrdinalIgnoreCase))
                ids.UnionWith(_configuration.Components.Select(component => component.Id));
            else
                ids.UnionWith(_configuration.Maintenance.ComponentIds);
        }

        if (_maintenanceManager is not null)
            ids.UnionWith(_maintenanceManager.GetActiveComponentIds());

        return ids.Count == 0 ? null : ids;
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
        // Expected gate states (for example ObserveOnly/DryRun) are not Telegram alerts.
        // The first completed watchdog cycle emits one OS-boot summary instead.
        if (!storageFailure && effective.RestartKind != RestartKind.Indeterminate)
            return;

        _notifications.TryEnqueue(new OrchestratorEvent(
            Guid.NewGuid(), _clock.UtcNow.ToUniversalTime(), "startup-gate", null,
            eventCode, state, effective.SummaryReason, severity));
    }

    private async Task<bool> TryPublishOsBootSummaryAsync(
        SchedulingCycleResult result,
        string bootId,
        CancellationToken cancellationToken)
    {
        var total = result.Components.Count;
        var issues = result.Components.Values
            .Where(component => component.Status != ScheduledComponentStatus.Healthy)
            .OrderBy(component => component.ComponentId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var healthy = total - issues.Length;
        var severity = issues.Any(component => component.Status == ScheduledComponentStatus.Critical)
            ? OrchestratorEventSeverity.Critical
            : issues.Length == 0 ? OrchestratorEventSeverity.Information : OrchestratorEventSeverity.Warning;
        var issueDetails = string.Join("; ", issues.Select(component =>
        {
            var reasonText = component.Reason ?? string.Empty;
            if (reasonText.Length > 160)
                reasonText = reasonText[..157] + "...";
            return component.ComponentId + ": " + component.Status + " (" + reasonText + ")";
        }));
        var reason = issues.Length == 0
            ? $"Windows OS boot detected. Initial watchdog check completed: {healthy}/{total} components healthy."
            : $"Windows OS boot detected. Initial watchdog check completed: {healthy}/{total} components healthy; {issues.Length} require attention: {issueDetails}.";

        var summaryState = severity == OrchestratorEventSeverity.Critical
            ? "Critical"
            : issues.Length == 0 ? "Healthy" : "AttentionRequired";
        var item = new OrchestratorEvent(
            CreateBootSummaryEventId(bootId), _clock.UtcNow.ToUniversalTime(), "os-startup", null,
            "OsBootSummary", summaryState, reason, severity);
        try
        {
            // Bypass the volatile in-memory channel: the host sink commits this event
            // to the durable outbox before the runtime considers this boot summarized.
            await _notifications.DeliverDurablyAsync(item, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Retry on the next watchdog cycle. A stable event ID plus outbox receipt
            // prevents duplicate Telegram messages after an orchestrator-only restart.
            return false;
        }
    }

    private static Guid CreateBootSummaryEventId(string bootId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bootId);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("ServerStartupOrchestrator:OsBootSummary:" +
            bootId.Trim().ToUpperInvariant()));
        return new Guid(bytes.AsSpan(0, 16));
    }

    private static Guid CreateIncidentTransitionEventId(Guid incidentId, string eventCode)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"ServerStartupOrchestrator:{eventCode}:{incidentId:N}"));
        return new Guid(bytes.AsSpan(0, 16));
    }

    private void PublishSchedulingEvents(
        SchedulingCycleResult result,
        RecoveryStateSnapshot previousSnapshot,
        RecoveryStateSnapshot snapshot)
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
            // Healthy component states are intentionally not notification events.
            // Warning/Critical states continue through the shared sink to Event Log and Telegram.
            if (severity == OrchestratorEventSeverity.Information)
                continue;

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

        // A closed incident is a state transition, not a periodic Healthy heartbeat.
        // Its deterministic ID prevents duplicate queue entries if the transition
        // is observed again before the notification consumer commits it.
        foreach (var previous in previousSnapshot.Incidents)
        {
            if (!previous.Value.IsOpen ||
                !snapshot.Incidents.TryGetValue(previous.Key, out var current) ||
                current.IsOpen)
                continue;

            _notifications.TryEnqueue(new OrchestratorEvent(
                CreateIncidentTransitionEventId(previous.Value.IncidentId, "Recovered"),
                _clock.UtcNow.ToUniversalTime(),
                previous.Key,
                previous.Value.IncidentId,
                "Recovered",
                "Healthy",
                $"Component '{previous.Key}' returned to Healthy; incident {previous.Value.IncidentId} is closed.",
                OrchestratorEventSeverity.Information));
        }
    }

}
