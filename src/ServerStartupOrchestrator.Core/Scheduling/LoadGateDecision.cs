namespace ServerStartupOrchestrator.Core.Scheduling;

public enum LoadGateStatus
{
    Stable = 0,
    AboveThreshold = 1,
    Unknown = 2,
    InsufficientSamples = 3
}

public sealed record LoadGateDecision(
    LoadGateStatus Status,
    int ConsecutiveGoodSamples,
    string Reason)
{
    public bool AllowsStart => Status == LoadGateStatus.Stable;
}
