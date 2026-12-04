using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Persistence;

public sealed record BootReconciliationOutcome(
    bool IsBootStateCommitted,
    RestartKind RestartKind,
    bool RequiresIntentReconciliation,
    bool AllowScmCommandsAfterReconcile,
    RecoveryStateSnapshot? CommittedSnapshot,
    string DiagnosticReason);
