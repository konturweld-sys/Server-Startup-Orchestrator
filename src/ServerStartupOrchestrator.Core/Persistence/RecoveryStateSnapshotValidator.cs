using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>
/// Validates persisted state before it is allowed to influence recovery actions.
/// Invalid or incompatible state must fail closed.
/// </summary>
public static class RecoveryStateSnapshotValidator
{
    public static RecoveryStateSnapshotValidationResult Validate(RecoveryStateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var errors = new List<string>();

        if (snapshot.SchemaVersion != RecoveryStateSnapshot.CurrentSchemaVersion)
            errors.Add($"Unsupported recovery-state schema version '{snapshot.SchemaVersion}'.");

        if (snapshot.Generation < 0)
            errors.Add("Recovery-state generation cannot be negative.");

        if (snapshot.Generation == 0 && (snapshot.Incidents.Count > 0 || snapshot.PendingActions.Count > 0))
            errors.Add("A non-empty recovery-state snapshot must have a positive generation.");

        if (snapshot.SavedAtUtc.Offset != TimeSpan.Zero)
            errors.Add("Recovery-state saved timestamp must be UTC.");

        var incidentIds = new HashSet<Guid>();
        foreach (var (componentId, incident) in snapshot.Incidents)
        {
            if (!IsValidComponentId(componentId))
                errors.Add($"Recovery-state incident key '{componentId}' is not a valid component ID.");

            if (incident is null)
            {
                errors.Add($"Recovery-state incident '{componentId}' is null.");
                continue;
            }

            if (incident.AttemptsIssued < 0)
                errors.Add($"Recovery-state incident '{componentId}' has a negative attempt count.");
            if ((incident.LastReconciledActionId is null) != (incident.LastActionResolution is null) ||
                incident.LastReconciledActionId == Guid.Empty ||
                incident.LastActionResolution is { } resolution && !Enum.IsDefined(resolution))
                errors.Add($"Recovery-state incident '{componentId}' has an invalid last reconciliation outcome.");

            if ((incident.AttemptsIssued == 0) != (incident.LastAttemptUtc is null))
                errors.Add($"Recovery-state incident '{componentId}' has an inconsistent last-attempt timestamp.");

            if (incident.LastAttemptUtc is { Offset: var offset } && offset != TimeSpan.Zero)
                errors.Add($"Recovery-state incident '{componentId}' last-attempt timestamp must be UTC.");

            if (incident.LastAttemptUtc is { } lastAttempt && lastAttempt > snapshot.SavedAtUtc)
                errors.Add($"Recovery-state incident '{componentId}' has a last-attempt timestamp after the snapshot time.");

            if (incident.IsOpen)
            {
                if (incident.IncidentId == Guid.Empty || !incidentIds.Add(incident.IncidentId))
                    errors.Add($"Open recovery-state incident '{componentId}' has an empty or duplicate incident ID.");

                if (incident.StartedAtUtc is null || incident.StartedAtUtc.Value.Offset != TimeSpan.Zero)
                    errors.Add($"Open recovery-state incident '{componentId}' has no valid UTC start timestamp.");

                if (incident.StartedAtUtc is { } startedAt && startedAt > snapshot.SavedAtUtc)
                    errors.Add($"Open recovery-state incident '{componentId}' starts after the snapshot time.");

                if (incident.StartedAtUtc is { } incidentStartedAt &&
                    incident.LastAttemptUtc is { } attemptAt &&
                    attemptAt < incidentStartedAt)
                {
                    errors.Add($"Recovery-state incident '{componentId}' has an attempt before its start time.");
                }
            }

            if (!incident.IsOpen &&
                (incident.AttemptsIssued != 0 || incident.IsCritical ||
                 incident.AttemptInProgress || incident.LastAttemptUtc is not null ||
                 incident.IncidentId != Guid.Empty || incident.StartedAtUtc is not null))
            {
                errors.Add($"Closed recovery-state incident '{componentId}' contains active recovery data.");
            }

            if (incident.IsCritical &&
                (!incident.IsOpen || incident.AttemptInProgress || incident.AttemptsIssued == 0))
            {
                errors.Add($"Critical recovery-state incident '{componentId}' is inconsistent.");
            }

            if (incident.AttemptInProgress &&
                (!incident.IsOpen || incident.AttemptsIssued == 0 || incident.LastAttemptUtc is null))
            {
                errors.Add($"Recovery-state incident '{componentId}' has an invalid in-progress attempt.");
            }
        }

        if (snapshot.BootBaseline is { } baseline)
        {
            if (string.IsNullOrWhiteSpace(baseline.LastKnownBootId) ||
                baseline.LastKnownBootTimeUtc.Offset != TimeSpan.Zero ||
                baseline.RecordedAtUtc.Offset != TimeSpan.Zero ||
                baseline.LastKnownBootTimeUtc > baseline.RecordedAtUtc ||
                baseline.RecordedAtUtc > snapshot.SavedAtUtc ||
                baseline.Generation < 0 ||
                baseline.Generation > snapshot.Generation)
                errors.Add("Boot baseline contains invalid or inconsistent values.");
        }

        if (snapshot.ActiveRebootMarker is { } marker)
        {
            if (marker.MarkerId == Guid.Empty ||
                string.IsNullOrWhiteSpace(marker.ExpectedPreviousBootId) ||
                marker.CreatedAtUtc.Offset != TimeSpan.Zero ||
                marker.ExpiresAtUtc.Offset != TimeSpan.Zero ||
                marker.ExpiresAtUtc <= marker.CreatedAtUtc ||
                marker.CreatedAtUtc > snapshot.SavedAtUtc ||
                snapshot.BootBaseline is not null &&
                    !string.Equals(marker.ExpectedPreviousBootId.Trim(),
                        snapshot.BootBaseline.LastKnownBootId.Trim(), StringComparison.OrdinalIgnoreCase))
                errors.Add("Planned reboot marker contains invalid or inconsistent values.");
        }

        if (snapshot.LastBootSession is { } bootSession &&
            (bootSession.RecordedAtUtc.Offset != TimeSpan.Zero ||
             bootSession.RecordedAtUtc > snapshot.SavedAtUtc ||
             string.IsNullOrWhiteSpace(bootSession.DiagnosticReason) ||
             !Enum.IsDefined(bootSession.RestartKind)))
            errors.Add("Last boot session contains invalid or inconsistent values.");

        var actionIds = new HashSet<Guid>();
        foreach (var (componentId, intent) in snapshot.PendingActions)
        {
            if (!IsValidComponentId(componentId))
                errors.Add($"Pending action key '{componentId}' is not a valid component ID.");

            if (intent is null)
            {
                errors.Add($"Pending action '{componentId}' is null.");
                continue;
            }

            if (!string.Equals(componentId, intent.ComponentId, StringComparison.OrdinalIgnoreCase))
                errors.Add($"Pending action key '{componentId}' does not match its component ID.");

            if (intent.ActionId == Guid.Empty || !actionIds.Add(intent.ActionId))
                errors.Add($"Pending action for '{componentId}' has an empty or duplicate action ID.");

            if (intent.PreparedAtUtc.Offset != TimeSpan.Zero)
                errors.Add($"Pending action for '{componentId}' has a non-UTC preparation timestamp.");

            if (intent.PreparedAtUtc > snapshot.SavedAtUtc)
                errors.Add($"Pending action for '{componentId}' was prepared after the snapshot time.");

            if (!snapshot.Incidents.TryGetValue(componentId, out var incident) || incident is null || !incident.IsOpen)
                errors.Add($"Pending action for '{componentId}' has no open incident.");

            switch (intent.Phase)
            {
                case RecoveryActionPhase.Prepared:
                    if (intent.IssuedAtUtc is not null)
                        errors.Add($"Prepared action for '{componentId}' must not have an issued timestamp.");
                    if (incident is not null && incident.AttemptInProgress)
                        errors.Add($"Prepared action for '{componentId}' cannot have a counted attempt in progress.");
                    if (incident is not null && incident.IsCritical)
                        errors.Add($"Prepared action for '{componentId}' cannot belong to a Critical incident.");
                    break;

                case RecoveryActionPhase.Issued:
                    if (intent.IssuedAtUtc is null)
                    {
                        errors.Add($"Issued action for '{componentId}' must have an issued timestamp.");
                    }
                    else if (intent.IssuedAtUtc.Value.Offset != TimeSpan.Zero ||
                             intent.IssuedAtUtc.Value < intent.PreparedAtUtc)
                    {
                        errors.Add($"Issued action for '{componentId}' has an invalid issued timestamp.");
                    }

                    if (incident is null || !incident.AttemptInProgress)
                        errors.Add($"Issued action for '{componentId}' must have a counted attempt in progress.");
                    break;
                case RecoveryActionPhase.ConfirmedRunningAwaitingReadiness:
                    if (intent.IssuedAtUtc is { } confirmedIssuedAt &&
                        (confirmedIssuedAt.Offset != TimeSpan.Zero || confirmedIssuedAt < intent.PreparedAtUtc))
                        errors.Add($"Confirmed-running action for '{componentId}' has an invalid issued timestamp.");
                    if (incident is null ||
                        (intent.IssuedAtUtc is null && incident.AttemptInProgress) ||
                        (intent.IssuedAtUtc is not null && !incident.AttemptInProgress))
                        errors.Add($"Confirmed-running action for '{componentId}' has inconsistent attempt accounting.");
                    break;

                default:
                    errors.Add($"Pending action for '{componentId}' has an unsupported phase.");
                    break;
            }
        }

        foreach (var (componentId, incident) in snapshot.Incidents)
        {
            if (incident?.AttemptInProgress == true &&
                (!snapshot.PendingActions.TryGetValue(componentId, out var intent) ||
                 intent is null || intent.Phase is not (RecoveryActionPhase.Issued or RecoveryActionPhase.ConfirmedRunningAwaitingReadiness)))
            {
                errors.Add($"In-progress incident '{componentId}' has no matching Issued action intent.");
            }
        }

        return new RecoveryStateSnapshotValidationResult(errors.Count == 0, errors.AsReadOnly());
    }

    internal static bool IsValidComponentId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id[0] == '-' || id[^1] == '-')
            return false;

        var previousWasSeparator = false;
        foreach (var character in id)
        {
            var separator = character == '-';
            var validCharacter = character is >= 'a' and <= 'z' or >= '0' and <= '9';
            if (!separator && !validCharacter)
                return false;
            if (separator && previousWasSeparator)
                return false;
            previousWasSeparator = separator;
        }

        return true;
    }
}
