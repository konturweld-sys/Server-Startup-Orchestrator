using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>
/// Performs read-only component observation and durable reconciliation after OS
/// boot classification. This pipeline never invokes SCM; it only opens the
/// execution gate after all required facts and state transitions are committed.
/// </summary>
public sealed class StartupReconciliationPipeline(
    BootReconciliationCoordinator bootCoordinator,
    RecoveryStateCoordinator recoveryCoordinator,
    IComponentFactObserver observer,
    RecoveryAttemptPolicy attemptPolicy,
    IReadOnlyDictionary<string, IReadOnlyCollection<string>>? requiredDependencies = null)
{
    private readonly BootReconciliationCoordinator _boot =
        bootCoordinator ?? throw new ArgumentNullException(nameof(bootCoordinator));
    private readonly RecoveryStateCoordinator _recovery =
        recoveryCoordinator ?? throw new ArgumentNullException(nameof(recoveryCoordinator));
    private readonly IComponentFactObserver _observer =
        observer ?? throw new ArgumentNullException(nameof(observer));
    private readonly RecoveryAttemptPolicy _attemptPolicy =
        attemptPolicy ?? throw new ArgumentNullException(nameof(attemptPolicy));
    private readonly IReadOnlyDictionary<string, IReadOnlyCollection<string>> _requiredDependencies =
        requiredDependencies ?? new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.OrdinalIgnoreCase);

    public async Task<StartupGateState> RunAsync(
        SystemBootSnapshot systemBoot,
        CancellationToken cancellationToken)
    {
        var boot = await _boot.ReconcileAsync(systemBoot, cancellationToken).ConfigureAwait(false);
        if (!boot.IsBootStateCommitted || boot.RestartKind == RestartKind.Indeterminate ||
            boot.CommittedSnapshot is null)
        {
            return Gate(false, false, false, boot.RestartKind,
                boot.CommittedSnapshot?.PendingActions.Keys ?? Array.Empty<string>(), boot.DiagnosticReason);
        }

        if (!boot.RequiresIntentReconciliation)
        {
            return Gate(true, true, boot.AllowScmCommandsAfterReconcile,
                boot.RestartKind, [], boot.DiagnosticReason);
        }

        var initial = boot.CommittedSnapshot;
        var componentIds = initial.PendingActions.Keys
            .Concat(initial.Incidents.Where(pair => pair.Value.IsOpen).Select(pair => pair.Key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var unresolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var diagnostics = new List<string>();

        foreach (var componentId in componentIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ComponentObservedFact fact;
            try
            {
                fact = await _observer.ObserveAsync(componentId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                unresolved.Add(componentId);
                diagnostics.Add($"{componentId}: observation failed: {exception.Message}");
                continue;
            }

            if (!string.Equals(fact.ComponentId, componentId, StringComparison.OrdinalIgnoreCase) ||
                fact.ObservedAtUtc.Kind != DateTimeKind.Utc ||
                new DateTimeOffset(fact.ObservedAtUtc) < boot.CommittedSnapshot.SavedAtUtc)
            {
                unresolved.Add(componentId);
                diagnostics.Add($"{componentId}: observation identity or timestamp is invalid.");
                continue;
            }

            if (fact.ServiceStatus == ServiceStatus.Unknown ||
                fact.ServiceStatus == ServiceStatus.Running && fact.Readiness == ReadinessStatus.Unknown)
            {
                unresolved.Add(componentId);
                diagnostics.Add($"{componentId}: actual service/readiness state is unknown. {fact.Diagnostic}");
                continue;
            }

            try
            {
                var latest = await _recovery.LoadValidatedAsync(cancellationToken).ConfigureAwait(false);
                if (latest is null)
                    throw new RecoveryStateCorruptException("Recovery state disappeared during startup reconciliation.");

                latest.PendingActions.TryGetValue(componentId, out var intent);
                latest.Incidents.TryGetValue(componentId, out var incident);
                if (incident is null || !incident.IsOpen)
                    continue;

                var observedAt = new DateTimeOffset(fact.ObservedAtUtc);
                if (fact.ServiceStatus == ServiceStatus.Running && fact.Readiness == ReadinessStatus.Ready)
                {
                    await _recovery.CloseAfterHealthyAsync(componentId, observedAt, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                if (fact.ServiceStatus == ServiceStatus.Running && fact.Readiness == ReadinessStatus.NotReady)
                {
                    if (intent is not null)
                    {
                        await _recovery.MarkRunningAwaitingReadinessAsync(
                            componentId, intent.ActionId, observedAt, cancellationToken).ConfigureAwait(false);
                    }
                    unresolved.Add(componentId);
                    diagnostics.Add($"{componentId}: service is running but has not reached readiness. {fact.Diagnostic}");
                    continue;
                }

                if (fact.ServiceStatus == ServiceStatus.Stopped)
                {
                    if (intent is null)
                        continue; // A known stopped component is eligible for the normal scheduler.

                    if (intent.Phase == RecoveryActionPhase.Prepared ||
                        intent.Phase == RecoveryActionPhase.ConfirmedRunningAwaitingReadiness && intent.IssuedAtUtc is null)
                    {
                        await _recovery.AbortPreparedActionAsync(
                            componentId, intent.ActionId, observedAt, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await _recovery.CompleteIssuedActionAsync(
                            componentId, intent.ActionId, RecoveryAttemptOutcome.Unsuccessful,
                            _attemptPolicy, observedAt, cancellationToken).ConfigureAwait(false);
                    }
                    continue;
                }

                // Transitional or paused states are known but do not prove a safe
                // terminal outcome. Keep this node and its dependents gated.
                unresolved.Add(componentId);
                diagnostics.Add($"{componentId}: service state {fact.ServiceStatus} is not yet reconcilable. {fact.Diagnostic}");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                unresolved.Add(componentId);
                diagnostics.Add($"{componentId}: durable reconciliation failed: {exception.Message}");
                return Gate(true, false, false, boot.RestartKind, unresolved, string.Join(" ", diagnostics));
            }
        }

        // An unresolved prerequisite also gates every transitive dependent.
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (componentId, dependencies) in _requiredDependencies)
            {
                if (unresolved.Contains(componentId) || !dependencies.Any(unresolved.Contains))
                    continue;
                unresolved.Add(componentId);
                diagnostics.Add($"{componentId}: blocked by an unresolved required dependency.");
                changed = true;
            }
        }

        // Read-after-write: do not open the gate based solely on in-memory transitions.
        try
        {
            var persisted = await _recovery.LoadValidatedAsync(cancellationToken).ConfigureAwait(false);
            if (persisted is null)
                throw new RecoveryStateCorruptException("Recovery state is missing after reconciliation.");
            foreach (var id in persisted.PendingActions.Keys)
                unresolved.Add(id);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            diagnostics.Add("Final durable-state verification failed: " + exception.Message);
            return Gate(true, false, false, boot.RestartKind, unresolved, string.Join(" ", diagnostics));
        }

        var completed = unresolved.Count == 0;
        var canExecute = completed && boot.AllowScmCommandsAfterReconcile;
        var summary = diagnostics.Count == 0
            ? completed ? "All startup intents and active incidents were reconciled and verified on disk."
                        : "Startup reconciliation remains incomplete."
            : string.Join(" ", diagnostics);
        return Gate(true, completed, canExecute, boot.RestartKind, unresolved, summary);
    }

    private static StartupGateState Gate(
        bool bootReconciled,
        bool intentsCompleted,
        bool canExecute,
        RestartKind kind,
        IEnumerable<string> unresolved,
        string reason) =>
        new(bootReconciled, intentsCompleted, canExecute, kind,
            new HashSet<string>(unresolved, StringComparer.OrdinalIgnoreCase), reason);
}
