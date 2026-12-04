using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Core.Persistence;

public sealed record StartupGateState(
    bool IsBootReconciled,
    bool IsIntentReconciliationCompleted,
    bool CanExecuteScmCommands,
    RestartKind RestartKind,
    IReadOnlySet<string> UnresolvedComponentIds,
    string SummaryReason)
{
    /// <summary>Whether boot classification permits SCM after unresolved intents are reconciled.</summary>
    public bool BootAllowsScmCommands =>
        RestartKind != ServerStartupOrchestrator.Core.Domain.RestartKind.InitialBaselineEstablished &&
        RestartKind != ServerStartupOrchestrator.Core.Domain.RestartKind.Indeterminate;
}
