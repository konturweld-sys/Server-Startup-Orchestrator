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
        var bootUnresolved = boot.CommittedSnapshot is null
            ? Array.Empty<string>()
            : boot.CommittedSnapshot.PendingActions.Keys
                .Concat(boot.CommittedSnapshot.Incidents.Where(pair => pair.Value.IsOpen).Select(pair => pair.Key))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        if (!boot.IsBootStateCommitted || boot.RestartKind == RestartKind.Indeterminate ||
            boot.CommittedSnapshot is null)
        {
            return Gate(false, false, false, boot.RestartKind, bootUnresolved, boot.DiagnosticReason);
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
        var expectedGeneration = initial.Generation;
        var persistenceFailed = false;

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

            if (fact is null ||
                !string.Equals(fact.ComponentId, componentId, StringComparison.OrdinalIgnoreCase) ||
                fact.ObservedAtUtc.Kind != DateTimeKind.Utc ||
                new DateTimeOffset(fact.ObservedAtUtc) < boot.CommittedSnapshot.SavedAtUtc)
            {
                unresolved.Add(componentId);
                diagnostics.Add($"{componentId}: observation identity or timestamp is invalid.");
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
                var decision = IntentReconciliationRule.Evaluate(intent, fact);
                switch (decision)
                {
                    case IntentReconciliationDecision.ConfirmedExecuted:
                    case IntentReconciliationDecision.HealthyWithoutPendingIntent:
                        var healthySnapshot = await _recovery.CloseAfterHealthyAsync(componentId, observedAt, cancellationToken, expectedGeneration)
                            .ConfigureAwait(false);
                        expectedGeneration = healthySnapshot.Generation;
                        break;

                    case IntentReconciliationDecision.ConfirmedRunningAwaitingReadiness:
                        var runningSnapshot = await _recovery.MarkRunningAwaitingReadinessAsync(
                            componentId, intent!.ActionId, observedAt, cancellationToken, expectedGeneration).ConfigureAwait(false);
                        expectedGeneration = runningSnapshot.Generation;
                        unresolved.Add(componentId);
                        diagnostics.Add($"{componentId}: service is running but has not reached readiness. {fact.Diagnostic}");
                        break;

                    case IntentReconciliationDecision.UnconfirmedAborted:
                        var abortedSnapshot = await _recovery.AbortPreparedActionAsync(
                            componentId, intent!.ActionId, observedAt, cancellationToken, expectedGeneration).ConfigureAwait(false);
                        expectedGeneration = abortedSnapshot.Generation;
                        break;

                    case IntentReconciliationDecision.FailedAfterIssue:
                        var failedSnapshot = await _recovery.CompleteIssuedActionAsync(
                            componentId, intent!.ActionId, RecoveryAttemptOutcome.Unsuccessful,
                            _attemptPolicy, observedAt, cancellationToken, expectedGeneration).ConfigureAwait(false);
                        expectedGeneration = failedSnapshot.Generation;
                        break;

                    case IntentReconciliationDecision.KnownStoppedWithoutPendingIntent:
                        break; // Eligible for the ordinary scheduler after the gate opens.

                    default:
                        unresolved.Add(componentId);
                        diagnostics.Add($"{componentId}: component fact is incomplete or transitional. {fact.Diagnostic}");
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                unresolved.Add(componentId);
                diagnostics.Add($"{componentId}: durable reconciliation failed: {exception.Message}");
                persistenceFailed = true;
                break;
            }
        }

        if (persistenceFailed)
        {
            foreach (var id in componentIds)
                unresolved.Add(id);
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

        if (persistenceFailed)
            return Gate(true, false, false, boot.RestartKind, unresolved, string.Join(" ", diagnostics));

        // Read-after-write: do not open the gate based solely on in-memory transitions.
        try
        {
            var persisted = await _recovery.LoadValidatedAsync(cancellationToken).ConfigureAwait(false);
            if (persisted is null)
                throw new RecoveryStateCorruptException("Recovery state is missing after reconciliation.");
            if (persisted.Generation != expectedGeneration)
                throw new RecoveryStateConcurrencyException(expectedGeneration, persisted.Generation);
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
