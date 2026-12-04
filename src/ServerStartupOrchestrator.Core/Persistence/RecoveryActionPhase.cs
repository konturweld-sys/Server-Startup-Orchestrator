namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>
/// Prepared is durably recorded before calling SCM. Issued is recorded only
/// after the adapter confirms that the start request was accepted.
/// </summary>
public enum RecoveryActionPhase
{
    Prepared = 0,
    Issued = 1,
    ConfirmedRunningAwaitingReadiness = 2
}
