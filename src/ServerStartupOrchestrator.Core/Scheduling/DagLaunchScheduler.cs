using ServerStartupOrchestrator.Core.Configuration;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;

namespace ServerStartupOrchestrator.Core.Scheduling;

/// <summary>
/// Deterministic, prerequisite-first scheduler. It issues at most one start request
/// per cycle and never executes SCM commands before a durable Prepared intent exists.
/// </summary>
public sealed class DagLaunchScheduler(
    RecoveryStateCoordinator recoveryCoordinator,
    IServerLoadProvider loadProvider,
    IComponentCommandExecutor commandExecutor,
    RecoveryAttemptPolicy attemptPolicy,
    LoadStabilityPolicy loadPolicy)
{
    private readonly RecoveryStateCoordinator _recoveryCoordinator =
        recoveryCoordinator ?? throw new ArgumentNullException(nameof(recoveryCoordinator));
    private readonly IServerLoadProvider _loadProvider =
        loadProvider ?? throw new ArgumentNullException(nameof(loadProvider));
    private readonly IComponentCommandExecutor _commandExecutor =
        commandExecutor ?? throw new ArgumentNullException(nameof(commandExecutor));
    private readonly RecoveryAttemptPolicy _attemptPolicy =
        attemptPolicy ?? throw new ArgumentNullException(nameof(attemptPolicy));
    private readonly LoadStabilityPolicy _loadPolicy =
        loadPolicy ?? throw new ArgumentNullException(nameof(loadPolicy));
    private readonly SemaphoreSlim _cycleLock = new(1, 1);

    public async Task<SchedulingCycleResult> ScheduleAsync(
        SchedulingCycleContext context,
        CancellationToken cancellationToken)
    {
        await _cycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ScheduleCoreAsync(context, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _cycleLock.Release();
        }
    }

    private async Task<SchedulingCycleResult> ScheduleCoreAsync(
        SchedulingCycleContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.NowUtc.Offset != TimeSpan.Zero)
            throw new ArgumentException("Scheduling timestamp must be UTC.", nameof(context));
        _loadPolicy.Validate();

        var definitions = context.Components
            .Select(component => component.ToDependencyDefinition())
            .ToArray();
        var graph = DependencyGraphValidator.Validate(definitions);
        if (!graph.IsValid)
            throw new InvalidOperationException("Cannot schedule an invalid dependency graph: " + string.Join(" ", graph.Errors));

        var components = context.Components.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var results = new Dictionary<string, ScheduledComponentResult>(StringComparer.OrdinalIgnoreCase);
        var diagnostics = new List<SchedulingDiagnosticEvent>();
        var facts = new Dictionary<string, ComponentObservedFact>(context.Observations, StringComparer.OrdinalIgnoreCase);
        var recovery = context.RecoveryState;

        // Confirm manual recovery only when this node and its full required
        // prerequisite chain are healthy in the same cycle.
        var healthyObservedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in graph.TopologicalOrder)
        {
            if (context.StartupGate.UnresolvedComponentIds.Contains(id) ||
                !facts.TryGetValue(id, out var fact) ||
                fact.ServiceStatus != ServiceStatus.Running ||
                fact.Readiness != ReadinessStatus.Ready ||
                components[id].RequiredDependencies.Any(parent => !healthyObservedIds.Contains(parent)))
                continue;

            if (recovery.Incidents.TryGetValue(id, out var incident) && incident.IsOpen)
            {
                recovery = await _recoveryCoordinator.CloseAfterHealthyAsync(
                    id, context.NowUtc, cancellationToken, recovery.Generation).ConfigureAwait(false);
            }
            healthyObservedIds.Add(id);
        }

        foreach (var id in graph.TopologicalOrder)
        {
            var component = components[id];
            if (!component.Enabled)
            {
                results[id] = Result(id, ScheduledComponentStatus.Pending, "Component is disabled in configuration.");
                continue;
            }

            if (!facts.TryGetValue(id, out var fact))
            {
                results[id] = Result(id, ScheduledComponentStatus.Unknown, "No observation was supplied for this cycle.");
                continue;
            }

            if (context.StartupGate.UnresolvedComponentIds.Contains(id))
            {
                results[id] = Result(id, ScheduledComponentStatus.Unknown, "Component remains unresolved by startup reconciliation.");
                continue;
            }

            var blockingParent = component.RequiredDependencies.FirstOrDefault(parent =>
                !results.TryGetValue(parent, out var parentResult) ||
                parentResult.Status != ScheduledComponentStatus.Healthy);

            if (blockingParent is not null)
            {
                results[id] = Result(id, ScheduledComponentStatus.BlockedByDependency,
                    $"Required dependency '{blockingParent}' is not Running and Ready.", blockingParent);
                continue;
            }

            if (fact.ServiceStatus == ServiceStatus.Running && fact.Readiness == ReadinessStatus.Ready)
            {
                results[id] = Result(id, ScheduledComponentStatus.Healthy, "Service is Running and readiness is Ready.");
                continue;
            }

            if (fact.ServiceStatus == ServiceStatus.Running)
            {
                results[id] = Result(id, ScheduledComponentStatus.AwaitingReadiness,
                    fact.Readiness == ReadinessStatus.Unknown
                        ? "Service is running; readiness is unknown. A duplicate Start is prohibited."
                        : "Service is running but not ready. A duplicate Start is prohibited.");
                continue;
            }

            if (context.MaintenanceComponentIds?.Contains(id) == true)
            {
                results[id] = Result(id, ScheduledComponentStatus.MaintenancePaused,
                    "Automated actions are paused for this component by maintenance mode.");
                continue;
            }

            if (component.ActionPolicy == ManagementPolicy.ObserveOnly)
            {
                const string reason = "ActionPolicy is ObserveOnly; status is observed but SCM start is never requested.";
                results[id] = Result(id, ScheduledComponentStatus.ObserveOnly, reason);
                diagnostics.Add(new SchedulingDiagnosticEvent(id, "ObserveOnlyStopped", reason));
                continue;
            }

            if (recovery.Incidents.TryGetValue(id, out var currentIncident) &&
                currentIncident.IsOpen && currentIncident.IsCritical)
            {
                results[id] = Result(id, ScheduledComponentStatus.Critical,
                    "Automatic launch is latched off after the configured attempt limit.");
                continue;
            }

            if (fact.ServiceStatus != ServiceStatus.Stopped)
            {
                results[id] = Result(id, ScheduledComponentStatus.Unknown,
                    $"Service status '{fact.ServiceStatus}' is not a confirmed Stopped state.");
                continue;
            }

            if (!context.StartupGate.CanExecuteScmCommands)
            {
                results[id] = Result(id, ScheduledComponentStatus.Pending,
                    "Global startup gate is closed; observation continues without SCM commands.");
                continue;
            }

            if (recovery.PendingActions.ContainsKey(id))
            {
                results[id] = Result(id, ScheduledComponentStatus.Pending,
                    "A durable action intent already exists; reconciliation/observation must resolve it first.");
                continue;
            }

            if (recovery.Incidents.TryGetValue(id, out currentIncident) && currentIncident.IsOpen)
            {
                var retryDecision = RecoveryAttemptEvaluator.Evaluate(currentIncident, _attemptPolicy, context.NowUtc);
                if (retryDecision is RecoveryAttemptDecision.Critical or RecoveryAttemptDecision.AttemptLimitReached)
                {
                    results[id] = Result(id, ScheduledComponentStatus.Critical,
                        "Automatic launch is suppressed by the persisted retry limit.");
                    continue;
                }
                if (retryDecision == RecoveryAttemptDecision.Cooldown)
                {
                    var nextRetry = currentIncident.LastAttemptUtc!.Value + _attemptPolicy.Cooldown;
                    results[id] = Result(id, ScheduledComponentStatus.WaitingForRetry,
                        $"Retry cooldown expires at {nextRetry:O}.");
                    continue;
                }
                if (retryDecision is RecoveryAttemptDecision.InvalidState or RecoveryAttemptDecision.AttemptInProgress)
                {
                    results[id] = Result(id, ScheduledComponentStatus.Unknown,
                        $"Persisted recovery state is not launch-eligible: {retryDecision}.");
                    continue;
                }
            }

            var samples = await _loadProvider.GetWindowAsync(_loadPolicy.Window, cancellationToken)
                .ConfigureAwait(false);
            var loadDecision = LoadStabilityGate.Evaluate(samples, _loadPolicy, context.NowUtc);

            if (!loadDecision.AllowsStart)
            {
                var reason = "Launch deferred: " + loadDecision.Reason;
                results[id] = Result(id, ScheduledComponentStatus.DeferredByLoad, reason);
                diagnostics.Add(new SchedulingDiagnosticEvent(id, "DeferredByLoad", reason));
                CompleteObservationProjection(graph.TopologicalOrder, components, facts, recovery, context.StartupGate, context.MaintenanceComponentIds, results);
                return new SchedulingCycleResult(results, null, loadDecision, context.StartupGate.CanExecuteScmCommands)
                {
                    Diagnostics = diagnostics.AsReadOnly()
                };
            }

            var serviceName = component.ServiceName;
            if (string.IsNullOrWhiteSpace(serviceName))
                throw new InvalidOperationException($"StartIfStopped component '{id}' has no Windows service name.");

            // Serialize the durable intent and SCM side effect against Telegram
            // maintenance activation. A command accepted first suppresses this start;
            // an already-running start attempt completes before maintenance is accepted.
            Func<CancellationToken, ValueTask> startAction = async token =>
            {
                var actionId = Guid.NewGuid();
                var prepared = await _recoveryCoordinator.PrepareStartAsync(
                    id, actionId, _attemptPolicy, context.NowUtc, token, recovery.Generation)
                    .ConfigureAwait(false);

                // If shutdown was requested after Prepared was durably committed,
                // preserve the intent for reconciliation but do not begin a new SCM side effect.
                token.ThrowIfCancellationRequested();

                var startTimeout = TimeSpan.FromSeconds(
                    component.ServiceStartTimeoutSeconds ?? context.DefaultServiceStartTimeoutSeconds);
                await _commandExecutor.StartServiceAsync(
                    serviceName, startTimeout, token).ConfigureAwait(false);

                // If this write fails, the durable Prepared intent remains for startup reconciliation.
                await _recoveryCoordinator.MarkStartIssuedAsync(
                    id, actionId, _attemptPolicy, context.NowUtc, token, prepared.Generation)
                    .ConfigureAwait(false);
            };

            var startAllowed = true;
            if (context.MaintenanceManager is null)
            {
                await startAction(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                startAllowed = await context.MaintenanceManager.ExecuteIfNotActiveAsync(
                    id, startAction, cancellationToken).ConfigureAwait(false);
            }

            if (!startAllowed)
            {
                results[id] = Result(id, ScheduledComponentStatus.MaintenancePaused,
                    "Automated actions are paused for this component by maintenance mode.");
                continue;
            }

            results[id] = Result(id, ScheduledComponentStatus.StartIssued,
                "Start request accepted; durable Issued state was confirmed.");
            CompleteObservationProjection(graph.TopologicalOrder, components, facts, recovery, context.StartupGate, context.MaintenanceComponentIds, results);
            return new SchedulingCycleResult(results, id, loadDecision, true)
            {
                Diagnostics = diagnostics.AsReadOnly()
            };
        }

        return new SchedulingCycleResult(results, null, null, context.StartupGate.CanExecuteScmCommands)
        {
            Diagnostics = diagnostics.AsReadOnly()
        };
    }

    private static void CompleteObservationProjection(
        IReadOnlyList<string> order,
        IReadOnlyDictionary<string, ComponentConfiguration> components,
        IReadOnlyDictionary<string, ComponentObservedFact> facts,
        RecoveryStateSnapshot recovery,
        StartupGateState gate,
        IReadOnlySet<string>? maintenanceComponentIds,
        IDictionary<string, ScheduledComponentResult> results)
    {
        foreach (var id in order)
        {
            if (results.ContainsKey(id))
                continue;

            if (!components[id].Enabled)
            {
                results[id] = Result(id, ScheduledComponentStatus.Pending, "Component is disabled in configuration.");
                continue;
            }

            if (!facts.TryGetValue(id, out var fact))
            {
                results[id] = Result(id, ScheduledComponentStatus.Unknown, "No observation was supplied for this cycle.");
                continue;
            }

            if (gate.UnresolvedComponentIds.Contains(id))
            {
                results[id] = Result(id, ScheduledComponentStatus.Unknown, "Component remains unresolved by startup reconciliation.");
                continue;
            }

            var parent = components[id].RequiredDependencies.FirstOrDefault(parentId =>
                !results.TryGetValue(parentId, out var parentResult) ||
                parentResult.Status != ScheduledComponentStatus.Healthy);

            if (parent is not null)
            {
                results[id] = Result(id, ScheduledComponentStatus.BlockedByDependency,
                    $"Required dependency '{parent}' is not Running and Ready.", parent);
                continue;
            }

            if (fact.ServiceStatus == ServiceStatus.Running && fact.Readiness == ReadinessStatus.Ready)
            {
                results[id] = Result(id, ScheduledComponentStatus.Healthy, "Service is Running and readiness is Ready.");
                continue;
            }

            if (fact.ServiceStatus == ServiceStatus.Running)
            {
                results[id] = Result(id, ScheduledComponentStatus.AwaitingReadiness,
                    "Service is running; readiness is not yet confirmed. No duplicate Start is issued.");
                continue;
            }

            if (maintenanceComponentIds?.Contains(id) == true)
            {
                results[id] = Result(id, ScheduledComponentStatus.MaintenancePaused,
                    "Automated actions are paused for this component by maintenance mode.");
                continue;
            }

            if (components[id].ActionPolicy == ManagementPolicy.ObserveOnly)
            {
                results[id] = Result(id, ScheduledComponentStatus.ObserveOnly,
                    "ActionPolicy is ObserveOnly; component remains observation-only.");
                continue;
            }

            if (recovery.Incidents.TryGetValue(id, out var incident) && incident.IsOpen && incident.IsCritical)
            {
                results[id] = Result(id, ScheduledComponentStatus.Critical,
                    "Automatic launch is latched off after the configured attempt limit.");
                continue;
            }

            results[id] = Result(id, ScheduledComponentStatus.Pending,
                "Observation completed; the single launch slot for this cycle has already been consumed or deferred.");
        }
    }

    private static ScheduledComponentResult Result(
        string id, ScheduledComponentStatus status, string reason, string? dependency = null) =>
        new(id, status, reason, dependency);
}
