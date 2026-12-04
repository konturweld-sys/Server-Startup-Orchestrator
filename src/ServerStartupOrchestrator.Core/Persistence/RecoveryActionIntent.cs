namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>
/// Durable intent for one service start. A Prepared intent is deliberately not
/// counted as an attempt; an Issued intent is paired with an in-progress incident.
/// </summary>
public sealed record RecoveryActionIntent(
    Guid ActionId,
    string ComponentId,
    RecoveryActionPhase Phase,
    DateTimeOffset PreparedAtUtc,
    DateTimeOffset? IssuedAtUtc)
{
    public static RecoveryActionIntent Prepare(Guid actionId, string componentId, DateTimeOffset preparedAtUtc)
    {
        if (actionId == Guid.Empty)
            throw new ArgumentException("Action ID cannot be empty.", nameof(actionId));
        if (string.IsNullOrWhiteSpace(componentId))
            throw new ArgumentException("Component ID cannot be empty.", nameof(componentId));
        if (preparedAtUtc.Offset != TimeSpan.Zero)
            throw new ArgumentException("Prepared timestamp must be UTC.", nameof(preparedAtUtc));

        return new RecoveryActionIntent(
            actionId, componentId, RecoveryActionPhase.Prepared, preparedAtUtc, null);
    }

    public RecoveryActionIntent MarkIssued(DateTimeOffset issuedAtUtc)
    {
        if (Phase != RecoveryActionPhase.Prepared || IssuedAtUtc is not null)
            throw new InvalidOperationException("Only a Prepared action intent can be marked Issued.");
        if (issuedAtUtc.Offset != TimeSpan.Zero || issuedAtUtc < PreparedAtUtc)
            throw new ArgumentOutOfRangeException(nameof(issuedAtUtc), "Issued timestamp must be UTC and not precede preparation.");

        return this with
        {
            Phase = RecoveryActionPhase.Issued,
            IssuedAtUtc = issuedAtUtc
        };
    }
}
