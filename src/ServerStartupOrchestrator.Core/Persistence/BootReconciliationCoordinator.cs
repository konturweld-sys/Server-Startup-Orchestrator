using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>
/// Commits OS boot identity and one-time reboot-marker consumption in the same
/// generation as component incidents and pending action intents.
/// </summary>
public sealed class BootReconciliationCoordinator(
    IRecoveryStateStore store,
    RestartClassifier? classifier = null)
{
    private readonly IRecoveryStateStore _store =
        store ?? throw new ArgumentNullException(nameof(store));
    private readonly RestartClassifier _classifier = classifier ?? new RestartClassifier();

    public async ValueTask<BootReconciliationOutcome> ReconcileAsync(
        SystemBootSnapshot currentBoot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(currentBoot);

        var loaded = await _store.LoadStateAsync(cancellationToken).ConfigureAwait(false);
        if (loaded.Status is StateLoadStatus.Corrupted or StateLoadStatus.StorageError)
        {
            return Failure(
                RestartKind.Indeterminate,
                loaded.ErrorDiagnostic ?? "Recovery state could not be loaded.",
                null);
        }

        var isInitialStore = loaded.Status == StateLoadStatus.NotFound;
        var current = loaded.Snapshot;
        if (!isInitialStore && (current is null ||
            !RecoveryStateSnapshotValidator.Validate(current).IsValid))
        {
            return Failure(RestartKind.Indeterminate,
                "Loaded recovery state is missing or failed invariant validation.", null);
        }

        var classification = _classifier.Classify(
            currentBoot,
            current?.BootBaseline,
            current?.ActiveRebootMarker);

        if (classification.Kind == RestartKind.Indeterminate)
        {
            return Failure(RestartKind.Indeterminate, classification.DiagnosticReason, current);
        }

        var isBaselineMigration = !isInitialStore && current!.BootBaseline is null;
        var restartKind = isBaselineMigration
            ? RestartKind.BaselineEstablishedAfterMigration
            : classification.Kind;

        var expectedGeneration = current?.Generation ?? 0;
        var nextGeneration = checked(expectedGeneration + 1);
        var baseline = restartKind switch
        {
            RestartKind.OrchestratorRestartOnly when current?.BootBaseline is not null =>
                current.BootBaseline,
            _ => new BootBaselineState(
                currentBoot.CurrentBootId!.Trim(),
                currentBoot.CurrentBootTimeUtc!.Value,
                currentBoot.CurrentUtcNow,
                nextGeneration)
        };

        var marker = classification.ShouldConsumeMarker
            ? null
            : current?.ActiveRebootMarker;

        var bootSession = new OsBootSessionState(
            restartKind,
            currentBoot.CurrentUtcNow,
            classification.DiagnosticReason);

        var next = new RecoveryStateSnapshot(
            RecoveryStateSnapshot.CurrentSchemaVersion,
            nextGeneration,
            currentBoot.CurrentUtcNow,
            current?.Incidents ?? new Dictionary<string, RecoveryIncidentState>(StringComparer.OrdinalIgnoreCase),
            current?.PendingActions ?? new Dictionary<string, RecoveryActionIntent>(StringComparer.OrdinalIgnoreCase),
            baseline,
            marker,
            bootSession);

        var validation = RecoveryStateSnapshotValidator.Validate(next);
        if (!validation.IsValid)
        {
            return Failure(RestartKind.Indeterminate,
                "Proposed boot-state snapshot failed validation: " + string.Join(" ", validation.Errors),
                current);
        }

        try
        {
            await _store.SaveAsync(next, expectedGeneration, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Failure(restartKind,
                "Boot-state snapshot was not committed: " + exception.Message,
                current);
        }

        var requiresIntentReconciliation =
            next.PendingActions.Count > 0 || next.Incidents.Values.Any(incident => incident.IsOpen);

        // Bootstrap permits observation only. Existing state, including migrated
        // v1 state, requires intent/incident reconciliation before SCM commands.
        var allowScmAfterReconcile = !isInitialStore &&
            (isBaselineMigration || classification.AllowAutomaticRecoveryActions);

        return new BootReconciliationOutcome(
            IsBootStateCommitted: true,
            RestartKind: restartKind,
            RequiresIntentReconciliation: requiresIntentReconciliation,
            AllowScmCommandsAfterReconcile: allowScmAfterReconcile,
            CommittedSnapshot: next,
            DiagnosticReason: classification.DiagnosticReason);
    }

    private static BootReconciliationOutcome Failure(
        RestartKind kind,
        string reason,
        RecoveryStateSnapshot? snapshot) =>
        new(
            IsBootStateCommitted: false,
            RestartKind: kind,
            RequiresIntentReconciliation: true,
            AllowScmCommandsAfterReconcile: false,
            CommittedSnapshot: snapshot,
            DiagnosticReason: reason);
}
