using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Persistence;

public sealed record StartupGateState(
    bool IsBootReconciled,
    bool IsIntentReconciliationCompleted,
    bool CanExecuteScmCommands,
    RestartKind RestartKind,
    IReadOnlySet<string> UnresolvedComponentIds,
    string SummaryReason);
