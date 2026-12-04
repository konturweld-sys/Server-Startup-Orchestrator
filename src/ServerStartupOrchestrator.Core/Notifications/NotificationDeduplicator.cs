namespace ServerStartupOrchestrator.Core.Notifications;

/// <summary>
/// Suppresses repeated identical state/reason notifications per component and incident.
/// A changed fingerprint is admitted immediately; an identical one is admitted only
/// after the configured reminder cooldown.
/// </summary>
public sealed class NotificationDeduplicator(TimeSpan repeatCooldown)
{
    private readonly object _sync = new();
    private readonly TimeSpan _repeatCooldown = repeatCooldown >= TimeSpan.Zero
        ? repeatCooldown
        : throw new ArgumentOutOfRangeException(nameof(repeatCooldown));
    private readonly Dictionary<(string ComponentId, Guid? IncidentId), (string Fingerprint, DateTimeOffset SentAt)> _last =
        new(new ComponentIncidentComparer());

    public bool ShouldDispatch(OrchestratorEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.OccurredAtUtc.Offset != TimeSpan.Zero)
            throw new ArgumentException("Event timestamp must be UTC.", nameof(item));

        var key = (item.ComponentId, item.IncidentId);
        var fingerprint = string.Join("\n", item.EventCode, item.State, item.Reason, item.Severity);
        lock (_sync)
        {
            if (!_last.TryGetValue(key, out var previous) ||
                !string.Equals(previous.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                _last[key] = (fingerprint, item.OccurredAtUtc);
                return true;
            }

            if (item.OccurredAtUtc < previous.SentAt)
                return false;
            if (item.OccurredAtUtc - previous.SentAt < _repeatCooldown)
                return false;

            _last[key] = (fingerprint, item.OccurredAtUtc);
            return true;
        }
    }

    private sealed class ComponentIncidentComparer : IEqualityComparer<(string ComponentId, Guid? IncidentId)>
    {
        public bool Equals((string ComponentId, Guid? IncidentId) x, (string ComponentId, Guid? IncidentId) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.ComponentId, y.ComponentId) && x.IncidentId == y.IncidentId;
        public int GetHashCode((string ComponentId, Guid? IncidentId) value) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(value.ComponentId), value.IncidentId);
    }
}
