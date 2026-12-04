namespace ServerStartupOrchestrator.Core.Domain;

// Platform-neutral representation. The Windows adapter maps ServiceControllerStatus
// to this enum without collapsing transitional states into readiness.
public enum ServiceStatus
{
    Unknown = 0,
    Stopped = 1,
    StartPending = 2,
    StopPending = 3,
    Running = 4,
    ContinuePending = 5,
    PausePending = 6,
    Paused = 7
}
