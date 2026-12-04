namespace ServerStartupOrchestrator.Core.Persistence;

public enum StateLoadStatus
{
    Found,
    NotFound,
    Corrupted,
    StorageError
}

public sealed record StateLoadResult(
    StateLoadStatus Status,
    RecoveryStateSnapshot? Snapshot,
    string? ErrorDiagnostic)
{
    public static StateLoadResult Found(RecoveryStateSnapshot snapshot) =>
        new(StateLoadStatus.Found, snapshot, null);

    public static StateLoadResult NotFound() =>
        new(StateLoadStatus.NotFound, null, null);

    public static StateLoadResult Corrupted(string diagnostic) =>
        new(StateLoadStatus.Corrupted, null, diagnostic);

    public static StateLoadResult StorageError(string diagnostic) =>
        new(StateLoadStatus.StorageError, null, diagnostic);
}
