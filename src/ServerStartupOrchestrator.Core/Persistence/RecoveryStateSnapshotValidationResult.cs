namespace ServerStartupOrchestrator.Core.Persistence;

public sealed record RecoveryStateSnapshotValidationResult(
    bool IsValid,
    IReadOnlyList<string> Errors);
