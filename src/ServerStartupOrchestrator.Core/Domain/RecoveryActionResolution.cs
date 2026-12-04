namespace ServerStartupOrchestrator.Core.Domain;

/// <summary>Durable outcome of reconciling a previously persisted start intent.</summary>
public enum RecoveryActionResolution
{
    ConfirmedExecuted = 0,
    UnconfirmedAborted = 1,
    FailedAfterIssue = 2
}
