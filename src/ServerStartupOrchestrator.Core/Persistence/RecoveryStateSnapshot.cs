using System.Collections.ObjectModel;
using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>
/// Versioned, immutable state envelope persisted across controller restarts.
/// PendingActions is keyed by component ID using case-insensitive comparison.
/// </summary>
public sealed class RecoveryStateSnapshot
{
    public const int CurrentSchemaVersion = 2;

    public RecoveryStateSnapshot(
        int schemaVersion,
        long generation,
        DateTimeOffset savedAtUtc,
        IReadOnlyDictionary<string, RecoveryIncidentState> incidents,
        IReadOnlyDictionary<string, RecoveryActionIntent> pendingActions,
        BootBaselineState? bootBaseline = null,
        PlannedRebootMarker? activeRebootMarker = null,
        OsBootSessionState? lastBootSession = null)
    {
        ArgumentNullException.ThrowIfNull(incidents);
        ArgumentNullException.ThrowIfNull(pendingActions);

        SchemaVersion = schemaVersion;
        Generation = generation;
        SavedAtUtc = savedAtUtc;
        Incidents = new ReadOnlyDictionary<string, RecoveryIncidentState>(
            new Dictionary<string, RecoveryIncidentState>(incidents, StringComparer.OrdinalIgnoreCase));
        PendingActions = new ReadOnlyDictionary<string, RecoveryActionIntent>(
            new Dictionary<string, RecoveryActionIntent>(pendingActions, StringComparer.OrdinalIgnoreCase));
        BootBaseline = bootBaseline;
        ActiveRebootMarker = activeRebootMarker;
        LastBootSession = lastBootSession;
    }

    public int SchemaVersion { get; }

    public long Generation { get; }

    public DateTimeOffset SavedAtUtc { get; }

    public IReadOnlyDictionary<string, RecoveryIncidentState> Incidents { get; }

    public IReadOnlyDictionary<string, RecoveryActionIntent> PendingActions { get; }

    public BootBaselineState? BootBaseline { get; }

    public PlannedRebootMarker? ActiveRebootMarker { get; }

    public OsBootSessionState? LastBootSession { get; }

    internal bool WasMigratedFromV1 { get; init; }

    public static RecoveryStateSnapshot Empty(DateTimeOffset savedAtUtc) =>
        new(
            CurrentSchemaVersion,
            0,
            savedAtUtc,
            new Dictionary<string, RecoveryIncidentState>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, RecoveryActionIntent>(StringComparer.OrdinalIgnoreCase));

    internal RecoveryStateSnapshot Next(
        DateTimeOffset savedAtUtc,
        IDictionary<string, RecoveryIncidentState> incidents,
        IDictionary<string, RecoveryActionIntent> pendingActions) =>
        new(
            CurrentSchemaVersion,
            checked(Generation + 1),
            savedAtUtc,
            new Dictionary<string, RecoveryIncidentState>(incidents, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, RecoveryActionIntent>(pendingActions, StringComparer.OrdinalIgnoreCase),
            BootBaseline, ActiveRebootMarker, LastBootSession);

    internal RecoveryStateSnapshot WithBootState(
        DateTimeOffset savedAtUtc,
        BootBaselineState? bootBaseline,
        PlannedRebootMarker? activeRebootMarker,
        OsBootSessionState? lastBootSession) =>
        new(
            CurrentSchemaVersion, checked(Generation + 1), savedAtUtc, Incidents, PendingActions,
            bootBaseline, activeRebootMarker, lastBootSession);
}
