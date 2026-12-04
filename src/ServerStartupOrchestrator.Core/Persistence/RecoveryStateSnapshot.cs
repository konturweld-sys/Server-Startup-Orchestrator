using System.Collections.ObjectModel;
using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>
/// Versioned, immutable state envelope persisted across controller restarts.
/// PendingActions is keyed by component ID using case-insensitive comparison.
/// </summary>
public sealed class RecoveryStateSnapshot
{
    public const int CurrentSchemaVersion = 1;

    public RecoveryStateSnapshot(
        int schemaVersion,
        long generation,
        DateTimeOffset savedAtUtc,
        IReadOnlyDictionary<string, RecoveryIncidentState> incidents,
        IReadOnlyDictionary<string, RecoveryActionIntent> pendingActions)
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
    }

    public int SchemaVersion { get; }

    public long Generation { get; }

    public DateTimeOffset SavedAtUtc { get; }

    public IReadOnlyDictionary<string, RecoveryIncidentState> Incidents { get; }

    public IReadOnlyDictionary<string, RecoveryActionIntent> PendingActions { get; }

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
            SchemaVersion,
            checked(Generation + 1),
            savedAtUtc,
            new Dictionary<string, RecoveryIncidentState>(incidents, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, RecoveryActionIntent>(pendingActions, StringComparer.OrdinalIgnoreCase));
}
