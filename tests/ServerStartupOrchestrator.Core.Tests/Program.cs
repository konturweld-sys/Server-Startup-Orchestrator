using ServerStartupOrchestrator.Core.Configuration;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Scheduling;
using ServerStartupOrchestrator.Core.Persistence;
using ServerStartupOrchestrator.Core.Tests;

var tests = new (string Name, Action Run)[]
{
    ("Readiness enum has exactly three values", ReadinessEnumHasThreeValues),
    ("Healthy requires execution, readiness and dependencies", HealthyRequiresAllSignals),
    ("Unknown readiness never becomes Healthy", UnknownReadinessIsNotHealthy),
    ("NotReady maps to Degraded", NotReadyMapsToDegraded),
    ("Unavailable dependency blocks an executing component", DependencyBlocks),
    ("Critical remains monitored while execution is absent", CriticalPersistsWithoutExecution),
    ("External restoration from Critical requires readiness evaluation", CriticalCanRecoverThroughProbe),
    ("Critical incident remains latched until Healthy", CriticalIncidentRemainsLatched),
    ("Maintenance suppresses normal state projection", MaintenanceWins),
    ("Insufficient load samples do not allow a start", InsufficientLoadWindowDefers),
    ("Unknown load does not allow a start", UnknownLoadDefers),
    ("High load does not allow a start", HighLoadDefers),
    ("A complete fresh low-load window allows a start", StableLoadAllowsStart),
    ("Stale load samples are Unknown", StaleLoadIsUnknown),
    ("Future load timestamps are Unknown", FutureLoadIsUnknown),
    ("Non-monotonic load samples are Unknown", NonMonotonicLoadIsUnknown),
    ("Valid dependency graph returns prerequisite-first order", ValidDependencyGraphOrdersPrerequisitesFirst),
    ("Unknown dependency reference invalidates graph", UnknownDependencyInvalidatesGraph),
    ("Required and optional edges are both checked for cycles", OptionalEdgeCycleInvalidatesGraph),
    ("Component IDs are unique case-insensitively", DuplicateComponentIdInvalidatesGraph),
    ("Duplicate dependency declarations invalidate graph", DuplicateDependencyInvalidatesGraph),
    ("Invalid component identifier is rejected", InvalidComponentIdIsRejected),
    ("Issued start action increments persistent attempt count", IssuedStartIncrementsAttemptCount),
    ("In-progress attempt prevents duplicate start", InProgressAttemptPreventsDuplicate),
    ("Recovery cooldown blocks an early retry", RecoveryCooldownBlocksRetry),
    ("Third unsuccessful attempt latches Critical", ThirdUnsuccessfulAttemptLatchesCritical),
    ("Healthy confirmation closes incident and resets attempts", HealthyConfirmationClosesIncident),
    ("Watchdog Healthy observation closes an in-progress manual recovery", ManualRecoveryClosesInProgressAttempt),
    ("Inconsistent persisted retry state fails closed", InconsistentRetryStateFailsClosed),
    ("INI parser reads multiple sections and key/value pairs", IniParserReadsSections),
    ("INI parser accepts an optional UTF-8 BOM", IniParserAcceptsBom),
    ("INI section and key lookup is case-insensitive", IniLookupIsCaseInsensitive),
    ("INI parser rejects duplicate section names", IniParserRejectsDuplicateSections),
    ("INI parser rejects duplicate keys", IniParserRejectsDuplicateKeys),
    ("INI parser rejects entries before the first section", IniParserRejectsKeyBeforeSection),
    ("INI parser rejects malformed section headers", IniParserRejectsMalformedSection),
    ("INI parser rejects empty keys", IniParserRejectsEmptyKey),
    ("INI parser preserves internal spaces and equals signs in values", IniParserPreservesValueContent),
    ("Valid INI creates a complete immutable configuration", ValidIniCreatesConfiguration),
    ("IniParser handles Windows CRLF line endings identically to LF", IniParserHandlesWindowsCrLfLineEndings),
    ("Malformed INI returns a validation error without throwing", MalformedIniFailsClosed),
    ("Unknown global section is rejected", UnknownGlobalSectionIsRejected),
    ("Unknown global key is rejected", UnknownGlobalKeyIsRejected),
    ("Out-of-range monitoring interval is rejected", OutOfRangeMonitoringIntervalIsRejected),
    ("Decimal configuration uses invariant culture", DecimalUsesInvariantCulture),
    ("Selected maintenance requires component IDs", SelectedMaintenanceRequiresIds),
    ("Maintenance rejects unknown component IDs", MaintenanceRejectsUnknownComponent),
    ("Enabled Telegram requires encrypted token and chat ID", EnabledTelegramRequiresCredentials),
    ("Managed process cannot use StartIfStopped", ManagedProcessCannotBeStarted),
    ("Component registry returns prerequisite-first order", RegistryReturnsStartupOrder),
    ("Registry rejects unknown dependency references", RegistryRejectsUnknownDependency),
    ("Registry rejects malformed component IDs", RegistryRejectsMalformedComponentId),
    ("Registry rejects invalid HTTP URL", RegistryRejectsInvalidHttpUrl),
    ("Registry requires TCP host and port together", RegistryRequiresTcpHostAndPort),
    ("Registry rejects unknown component keys", RegistryRejectsUnknownComponentKey),
    ("Registry rejects empty dependency list entries", RegistryRejectsEmptyDependencyEntry),
    ("Registry rejects numeric enum values", RegistryRejectsNumericEnum),
    ("Maintenance rejects duplicate component IDs", MaintenanceRejectsDuplicateComponentIds),
    ("Application endpoint requires a concrete health endpoint", ApplicationEndpointRequiresEndpoint),
    ("Committed sample INI passes full semantic validation", SampleIniPassesSemanticValidation),
    ("Empty recovery snapshot is valid", EmptyRecoverySnapshotIsValid),
    ("Prepared start intent is durable but not counted", PreparedStartIsNotCounted),
    ("Confirmed issued action increments attempt exactly once", IssuedActionIncrementsAttempt),
    ("Completed unsuccessful action clears pending intent", CompletedActionClearsIntent),
    ("Third unsuccessful persisted action latches Critical", PersistedThirdFailureLatchesCritical),
    ("Prepared action after restart never replays when service is stopped", PreparedActionNeverReplays),
    ("Issued action with running service resumes observation", IssuedRunningActionResumesObservation),
    ("Issued action with stopped service completes unsuccessfully", IssuedStoppedActionCompletes),
    ("Fresh Healthy observation closes pending incident", HealthyObservationClosesPendingIncident),
    ("Expired ambiguous Prepared action requires manual review", ExpiredPreparedActionRequiresReview),
    ("Snapshot rejects in-progress incident without Issued intent", SnapshotRejectsUnmatchedInProgressIncident),
    ("Recovery transitions reject backward timestamps", RecoveryTransitionsRejectBackwardTime),
    ("File state store returns null when no state exists", FileStoreReturnsNullForMissingState),
    ("File state store saves and reloads a validated snapshot", FileStoreRoundTripsSnapshot),
    ("File state store atomically replaces an older generation", FileStoreReplacesOlderGeneration),
    ("File state store rejects stale expected generation", FileStoreRejectsStaleGeneration),
    ("File state store rejects corrupt JSON", FileStoreRejectsCorruptJson),
    ("File state store refuses invalid snapshots", FileStoreRejectsInvalidSnapshot),
    ("Incident identity remains stable across retries and changes after closure", IncidentIdentityLifecycle),
    ("Recovery state coordinator persists each transition before returning", CoordinatorPersistsStartLifecycle),
    ("Coordinator persists Prepared intent before caller executes side effect", RecoveryStateCoordinatorTests.All[0].Run),
    ("Side-effect exception leaves persisted Prepared intent for reconciliation", RecoveryStateCoordinatorTests.All[1].Run),
    ("Storage write failure prevents side effect", RecoveryStateCoordinatorTests.All[2].Run),
    ("Generation conflict prevents side effect", RecoveryStateCoordinatorTests.All[3].Run),
    ("Restart preserves incident identity and attempt count", RecoveryStateCoordinatorTests.All[4].Run),
    ("Interrupted Issued action resumes observation without replay", RecoveryStateCoordinatorTests.All[5].Run),
    ("Corrupt storage fails closed", RecoveryStateCoordinatorTests.All[6].Run),
    ("Same boot ID and time classify as orchestrator-only restart", RestartClassifierTests.All[0].Run),
    ("Changed boot with valid marker classifies as planned reboot", RestartClassifierTests.All[1].Run),
    ("Changed boot without marker classifies as unexpected reboot", RestartClassifierTests.All[2].Run),
    ("Expired or mismatched marker cannot classify a planned reboot", RestartClassifierTests.All[3].Run),
    ("Missing baseline or unreliable snapshot blocks automatic actions", RestartClassifierTests.All[6].Run),
    ("Initial baseline is explicitly classified", RestartClassifierTests.All[4].Run),
    ("A marker created before baseline is rejected", RestartClassifierTests.All[5].Run),
    ("Bootstrap commits generation one and blocks immediate SCM", BootReconciliationCoordinatorTests.All[0].Run),
    ("Planned reboot consumes marker and updates baseline atomically", BootReconciliationCoordinatorTests.All[1].Run),
    ("Boot-state write failure blocks SCM", BootReconciliationCoordinatorTests.All[2].Run),
    ("Indeterminate boot evidence does not overwrite state", BootReconciliationCoordinatorTests.All[3].Run),
    ("Pending intents require reconciliation before SCM", BootReconciliationCoordinatorTests.All[4].Run),
    ("Orchestrator-only restart preserves future reboot marker", BootReconciliationCoordinatorTests.All[5].Run),
    ("Schema v1 migrates to v2 without changing generation", BootReconciliationCoordinatorTests.All[6].Run),
    ("Missing and corrupt state have distinct load statuses", BootReconciliationCoordinatorTests.All[7].Run),
    ("Generation conflict aborts boot-state commit", BootReconciliationCoordinatorTests.All[8].Run),
    ("Pipeline confirms Prepared running and ready without SCM re-execution", StartupReconciliationPipelineTests.All[0].Run),
    ("Pipeline aborts Prepared stopped intent without blind retry", StartupReconciliationPipelineTests.All[1].Run),
    ("Pipeline latches Critical after exhausted Issued attempt", StartupReconciliationPipelineTests.All[2].Run),
    ("Pipeline keeps gate closed on Unknown component facts", StartupReconciliationPipelineTests.All[3].Run),
    ("Pipeline aborts on reconciliation persistence failure", StartupReconciliationPipelineTests.All[4].Run),
    ("Pipeline keeps first baseline pass observation-only", StartupReconciliationPipelineTests.All[5].Run),
    ("Pipeline persists Running-but-NotReady and keeps the gate closed", StartupReconciliationPipelineTests.All[6].Run),
    ("Pipeline gates dependent components when prerequisite is unresolved", StartupReconciliationPipelineTests.All[7].Run),
    ("Closed global gate blocks SCM while observations remain projected", DagLaunchSchedulerTests.All[0].Run),
    ("ObserveOnly never triggers a start", DagLaunchSchedulerTests.All[1].Run),
    ("A blocked dependency branch does not stop an independent branch", DagLaunchSchedulerTests.All[2].Run),
    ("Running but NotReady parent holds its child", DagLaunchSchedulerTests.All[3].Run),
    ("Unknown or excessive load defers without timeout force-start", DagLaunchSchedulerTests.All[4].Run),
    ("High load does not degrade an already healthy parent", DagLaunchSchedulerTests.All[5].Run),
    ("Manual restoration clears Critical and unblocks children", DagLaunchSchedulerTests.All[6].Run),
    ("Selected maintenance pauses only selected components", DagLaunchSchedulerTests.All[7].Run),
    ("Maintenance activation is durable and time-limited", MaintenanceManagerTests.All[0].Run),
    ("Maintenance expiry automatically restores eligibility", MaintenanceManagerTests.All[1].Run),
    ("Disabling one component leaves other maintenance active", MaintenanceManagerTests.All[2].Run),
    ("Unknown component is rejected without persistence", MaintenanceManagerTests.All[3].Run),
    ("Maintenance state survives manager restart", MaintenanceManagerTests.All[4].Run),
    ("Persistence failure does not publish maintenance state", MaintenanceManagerTests.All[5].Run),
    ("Maintenance guard suppresses an action after activation", MaintenanceManagerTests.All[6].Run),
    ("Maintenance activation waits for an in-flight start action", MaintenanceManagerTests.All[7].Run),
    ("JSON maintenance store survives reload and atomic replacement", MaintenanceManagerTests.All[8].Run),
    ("Runtime performs startup reconciliation once then runs periodic watchdog cycles", OrchestratorRuntimeLoopTests.All[0].Run),
    ("OS boot summary retries after an orchestrator-only restart until durable delivery succeeds", OrchestratorRuntimeLoopTests.All[1].Run),
    ("OS boot summary lists every component requiring attention", OrchestratorRuntimeLoopTests.All[2].Run),
    ("Recovered is emitted once when an incident closes after Healthy confirmation", OrchestratorRuntimeLoopTests.All[3].Run),
    ("Runtime retries unresolved startup component and unblocks its dependent", OrchestratorRuntimeLoopTests.All[4].Run),
    ("Storage corruption during watchdog closes SCM gate and emits Critical event", OrchestratorRuntimeLoopTests.All[5].Run),
    ("Notification deduplicator suppresses repeats until cooldown or state change", OrchestratorRuntimeLoopTests.All[6].Run),
    ("Critical notifications survive ordinary queue overflow", OrchestratorRuntimeLoopTests.All[7].Run),
    ("Slow notification sink never blocks the watchdog producer", OrchestratorRuntimeLoopTests.All[8].Run),
    ("Graceful cancellation preserves confirmed Prepared state without partial snapshot", OrchestratorRuntimeLoopTests.All[9].Run),
    ("Runtime reconciles issued-but-stopped action on next tick without blind retry", OrchestratorRuntimeLoopTests.All[10].Run),
    ("Unauthorized chat is silently ignored", BotCommandRouterTests.All[0].Run),
    ("Status reads the published snapshot without probing", BotCommandRouterTests.All[1].Run),
    ("Plan reboot commits marker with next generation", BotCommandRouterTests.All[2].Run),
    ("Plan reboot menu alias with underscore is accepted", BotCommandRouterTests.All[3].Run),
    ("Plan reboot rejects duration above configured maximum", BotCommandRouterTests.All[4].Run),
    ("Plan reboot rejects missing boot baseline", BotCommandRouterTests.All[5].Run),
    ("Incident command returns persisted incident details", BotCommandRouterTests.All[6].Run),
    ("Stale message is rejected before state mutation", BotCommandRouterTests.All[7].Run),
    ("Status diagnostics are HTML encoded", BotCommandRouterTests.All[8].Run),
    ("Cancel without marker does not write or increment generation", BotCommandRouterTests.All[9].Run),
    ("Generation conflict is retried against a fresh read", BotCommandRouterTests.All[10].Run),
    ("Per-chat command rate limit ignores rapid repeats", BotCommandRouterTests.All[11].Run),
    ("Plan reboot rejects indeterminate boot reconciliation", BotCommandRouterTests.All[12].Run),
    ("Cancel reboot clears active marker with next generation", BotCommandRouterTests.All[13].Run),
    ("Status returns all 15 configured components", BotCommandRouterTests.All[14].Run),
    ("Maintenance command lists all components and current state", BotCommandRouterTests.All[15].Run),
    ("Maintenance command enables one component for a duration", BotCommandRouterTests.All[16].Run),
    ("Maintenance command enables all components", BotCommandRouterTests.All[17].Run),
    ("Maintenance command disables only selected component", BotCommandRouterTests.All[18].Run)
};

var failures = new List<string>();
foreach (var test in tests)
{
    Exception? failure = null;
    Console.WriteLine($"RUN  {test.Name}");
    var execution = new Thread(() =>
    {
        try
        {
            test.Run();
        }
        catch (Exception exception)
        {
            failure = exception;
        }
    })
    {
        IsBackground = true,
        Name = "CoreTest-" + test.Name
    };

    execution.Start();
    if (!execution.Join(TimeSpan.FromSeconds(30)))
    {
        failures.Add($"{test.Name}: timed out after 30 seconds");
        Console.WriteLine($"FAIL {test.Name}: timed out after 30 seconds");
        continue;
    }

    if (failure is null)
    {
        Console.WriteLine($"PASS {test.Name}");
    }
    else
    {
        failures.Add($"{test.Name}: {failure.Message}");
        Console.WriteLine($"FAIL {test.Name}: {failure.Message}");
    }
}

Console.WriteLine($"Executed: {tests.Length}; Passed: {tests.Length - failures.Count}; Failed: {failures.Count}");
return failures.Count == 0 ? 0 : 1;

static void ReadinessEnumHasThreeValues() =>
    Equal(3, Enum.GetValues<ReadinessStatus>().Length);

static void HealthyRequiresAllSignals()
{
    var result = OrchestrationStateEvaluator.Evaluate(
        OrchestrationState.Pending,
        Observation(execution: true, readiness: ReadinessStatus.Ready, dependenciesReady: true));
    Equal(OrchestrationState.Healthy, result);
}

static void UnknownReadinessIsNotHealthy()
{
    var result = OrchestrationStateEvaluator.Evaluate(
        OrchestrationState.ProbingReadiness,
        Observation(execution: true, readiness: ReadinessStatus.Unknown));
    Equal(OrchestrationState.ReadinessUnknown, result);
}

static void NotReadyMapsToDegraded()
{
    var result = OrchestrationStateEvaluator.Evaluate(
        OrchestrationState.ProbingReadiness,
        Observation(execution: true, readiness: ReadinessStatus.NotReady));
    Equal(OrchestrationState.Degraded, result);
}

static void DependencyBlocks()
{
    var result = OrchestrationStateEvaluator.Evaluate(
        OrchestrationState.Healthy,
        Observation(execution: true, readiness: ReadinessStatus.Ready, dependenciesReady: false));
    Equal(OrchestrationState.BlockedByDependency, result);
}

static void CriticalPersistsWithoutExecution()
{
    var result = OrchestrationStateEvaluator.Evaluate(
        OrchestrationState.Critical,
        Observation(execution: false, readiness: ReadinessStatus.Unknown, criticalIncident: true));
    Equal(OrchestrationState.Critical, result);
}

static void CriticalCanRecoverThroughProbe()
{
    var pending = OrchestrationStateEvaluator.Evaluate(
        OrchestrationState.Critical,
        Observation(execution: true, readiness: ReadinessStatus.Unknown, criticalIncident: true));
    Equal(OrchestrationState.ReadinessUnknown, pending);

    var healthy = OrchestrationStateEvaluator.Evaluate(
        OrchestrationState.Critical,
        Observation(execution: true, readiness: ReadinessStatus.Ready, criticalIncident: true));
    Equal(OrchestrationState.Healthy, healthy);
}

static void CriticalIncidentRemainsLatched()
{
    var state = OrchestrationStateEvaluator.Evaluate(
        OrchestrationState.ReadinessUnknown,
        Observation(execution: false, readiness: ReadinessStatus.Unknown, criticalIncident: true));
    Equal(OrchestrationState.Critical, state);
}

static void MaintenanceWins()
{
    var result = OrchestrationStateEvaluator.Evaluate(
        OrchestrationState.Critical,
        Observation(execution: true, readiness: ReadinessStatus.Ready, maintenance: true));
    Equal(OrchestrationState.MaintenancePaused, result);
}

static void InsufficientLoadWindowDefers()
{
    var decision = EvaluateLoad([Sample(20, 0.2, 0)], requiredSamples: 2);
    Equal(LoadGateStatus.InsufficientSamples, decision.Status);
    Equal(false, decision.AllowsStart);
}

static void UnknownLoadDefers()
{
    var decision = EvaluateLoad(
        [Sample(20, 0.2, 2), new ServerLoadSnapshot(null, 0.2, Now().AddSeconds(-1))],
        requiredSamples: 2);
    Equal(LoadGateStatus.Unknown, decision.Status);
    Equal(false, decision.AllowsStart);
}

static void HighLoadDefers()
{
    var decision = EvaluateLoad(
        [Sample(20, 0.2, 2), Sample(70, 0.2, 1)],
        requiredSamples: 2);
    Equal(LoadGateStatus.AboveThreshold, decision.Status);
    Equal(false, decision.AllowsStart);
}

static void StableLoadAllowsStart()
{
    var decision = EvaluateLoad(
        [Sample(20, 0.2, 2), Sample(25, 0.5, 1)],
        requiredSamples: 2);
    Equal(LoadGateStatus.Stable, decision.Status);
    Equal(true, decision.AllowsStart);
}

static void StaleLoadIsUnknown()
{
    var decision = EvaluateLoad(
        [Sample(20, 0.2, 20), Sample(20, 0.2, 1)],
        requiredSamples: 2,
        maximumAge: TimeSpan.FromSeconds(5));
    Equal(LoadGateStatus.Unknown, decision.Status);
}

static void FutureLoadIsUnknown()
{
    var decision = EvaluateLoad(
        [new ServerLoadSnapshot(20, 0.2, Now().AddSeconds(1)), new ServerLoadSnapshot(20, 0.2, Now().AddSeconds(2))],
        requiredSamples: 2);
    Equal(LoadGateStatus.Unknown, decision.Status);
}

static void NonMonotonicLoadIsUnknown()
{
    var decision = EvaluateLoad(
        [Sample(20, 0.2, 1), Sample(20, 0.2, 2)],
        requiredSamples: 2);
    Equal(LoadGateStatus.Unknown, decision.Status);
}

static void ValidDependencyGraphOrdersPrerequisitesFirst()
{
    var result = DependencyGraphValidator.Validate(
    [
        Definition("gitea", required: ["sql-default"]),
        Definition("onec-cluster-manager", required: ["onec-agent"]),
        Definition("sql-default"),
        Definition("onec-agent")
    ]);

    Equal(true, result.IsValid);
    Equal(4, result.TopologicalOrder.Count);
    Equal(true, result.TopologicalOrder.ToList().IndexOf("sql-default") < result.TopologicalOrder.ToList().IndexOf("gitea"));
    Equal(true, result.TopologicalOrder.ToList().IndexOf("onec-agent") < result.TopologicalOrder.ToList().IndexOf("onec-cluster-manager"));
}

static void UnknownDependencyInvalidatesGraph()
{
    var result = DependencyGraphValidator.Validate([Definition("gitea", required: ["missing-sql"])]);
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("unknown dependency", StringComparison.OrdinalIgnoreCase)));
    Equal(0, result.TopologicalOrder.Count);
}

static void OptionalEdgeCycleInvalidatesGraph()
{
    var result = DependencyGraphValidator.Validate(
    [
        Definition("alpha", required: ["beta"]),
        Definition("beta", optional: ["alpha"])
    ]);
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("cycle", StringComparison.OrdinalIgnoreCase)));
}

static void DuplicateComponentIdInvalidatesGraph()
{
    var result = DependencyGraphValidator.Validate(
    [
        Definition("sql-default"),
        Definition("SQL-DEFAULT")
    ]);
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("duplicated", StringComparison.OrdinalIgnoreCase)));
}

static void DuplicateDependencyInvalidatesGraph()
{
    var result = DependencyGraphValidator.Validate(
    [
        Definition("sql-default"),
        Definition("gitea", required: ["sql-default"], optional: ["SQL-DEFAULT"])
    ]);
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("more than once", StringComparison.OrdinalIgnoreCase)));
}

static void InvalidComponentIdIsRejected()
{
    var result = DependencyGraphValidator.Validate([Definition("SQL Default")]);
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("kebab-case", StringComparison.OrdinalIgnoreCase)));
}

static void IssuedStartIncrementsAttemptCount()
{
    var state = RecoveryAttemptEvaluator.RecordStartIssued(
        RecoveryIncidentState.StartNewIncident(Now()),
        RetryPolicy(),
        Now());

    Equal(1, state.AttemptsIssued);
    Equal(true, state.AttemptInProgress);
    Equal(RecoveryAttemptDecision.AttemptInProgress,
        RecoveryAttemptEvaluator.Evaluate(state, RetryPolicy(), Now().AddSeconds(1)));
}

static void InProgressAttemptPreventsDuplicate()
{
    var state = RecoveryAttemptEvaluator.RecordStartIssued(
        RecoveryIncidentState.StartNewIncident(Now()),
        RetryPolicy(),
        Now());

    Equal(RecoveryAttemptDecision.AttemptInProgress,
        RecoveryAttemptEvaluator.Evaluate(state, RetryPolicy(), Now().AddMinutes(1)));
}

static void RecoveryCooldownBlocksRetry()
{
    var state = RecoveryIncidentState.StartNewIncident(Now().AddMinutes(-1)) with
    {
        AttemptsIssued = 1,
        LastAttemptUtc = Now().AddSeconds(-10)
    };

    Equal(RecoveryAttemptDecision.Cooldown,
        RecoveryAttemptEvaluator.Evaluate(state, RetryPolicy(), Now()));
}

static void ThirdUnsuccessfulAttemptLatchesCritical()
{
    var state = RecoveryIncidentState.StartNewIncident(Now());

    for (var attempt = 0; attempt < RetryPolicy().MaxAttempts; attempt++)
    {
        state = RecoveryAttemptEvaluator.RecordStartIssued(
            state,
            RetryPolicy(),
            Now().AddMinutes(attempt));
        state = RecoveryAttemptEvaluator.CompleteAttempt(
            state,
            RecoveryAttemptOutcome.Unsuccessful,
            RetryPolicy());
    }

    Equal(3, state.AttemptsIssued);
    Equal(true, state.IsCritical);
    Equal(RecoveryAttemptDecision.Critical,
        RecoveryAttemptEvaluator.Evaluate(state, RetryPolicy(), Now().AddMinutes(5)));
}

static void HealthyConfirmationClosesIncident()
{
    var state = RecoveryIncidentState.StartNewIncident(Now());

    for (var attempt = 0; attempt < 2; attempt++)
    {
        state = RecoveryAttemptEvaluator.RecordStartIssued(
            state,
            RetryPolicy(),
            Now().AddMinutes(attempt));
        state = RecoveryAttemptEvaluator.CompleteAttempt(
            state,
            RecoveryAttemptOutcome.Unsuccessful,
            RetryPolicy());
    }

    state = RecoveryAttemptEvaluator.CloseAfterHealthy(state);

    Equal(RecoveryIncidentState.Closed, state);
    Equal(RecoveryAttemptDecision.IncidentClosed,
        RecoveryAttemptEvaluator.Evaluate(state, RetryPolicy(), Now().AddMinutes(5)));
}

static void ManualRecoveryClosesInProgressAttempt()
{
    var state = RecoveryAttemptEvaluator.RecordStartIssued(
        RecoveryIncidentState.StartNewIncident(Now()),
        RetryPolicy(),
        Now());

    state = RecoveryAttemptEvaluator.CloseAfterHealthy(state);

    Equal(RecoveryIncidentState.Closed, state);
}

static void IniParserReadsSections()
{
    var document = IniDocumentParser.Parse(
        "; sample\n[General]\nEnabled=true\nName = service host\n[Component.gitea]\nServiceName=gitea");

    Equal(2, document.Sections.Count);
    Equal("true", document.Sections["General"].Values["Enabled"]);
    Equal("service host", document.Sections["General"].Values["Name"]);
    Equal("gitea", document.Sections["Component.gitea"].Values["ServiceName"]);
}

static void IniParserAcceptsBom()
{
    var document = IniDocumentParser.Parse("\uFEFF[General]\nEnabled=true");
    Equal("true", document.Sections["General"].Values["Enabled"]);
}

static void IniLookupIsCaseInsensitive()
{
    var document = IniDocumentParser.Parse("[General]\nEnabled=true");
    Equal("true", document.Sections["general"].Values["enabled"]);
}

static void IniParserRejectsDuplicateSections() =>
    IniErrorHasLine("[General]\nA=1\n[general]\nB=2", 3);

static void IniParserRejectsDuplicateKeys() =>
    IniErrorHasLine("[General]\nEnabled=true\nenabled=false", 3);

static void IniParserRejectsKeyBeforeSection() =>
    IniErrorHasLine("Enabled=true\n[General]", 1);

static void IniParserRejectsMalformedSection() =>
    IniErrorHasLine("[General\nEnabled=true", 1);

static void IniParserRejectsEmptyKey() =>
    IniErrorHasLine("[General]\n=value", 2);

static void IniParserPreservesValueContent()
{
    var document = IniDocumentParser.Parse("[Endpoint]\nUrl = https://localhost/path?a=b  c");
    Equal("https://localhost/path?a=b  c", document.Sections["Endpoint"].Values["Url"]);
}

static void IniErrorHasLine(string content, int expectedLine)
{
    try
    {
        IniDocumentParser.Parse(content);
    }
    catch (IniParseException exception)
    {
        Equal(expectedLine, exception.LineNumber);
        return;
    }

    throw new InvalidOperationException("Expected IniParseException, but parsing succeeded.");
}

static void ValidIniCreatesConfiguration()
{
    var result = IniConfigurationLoader.Load(ValidIni());

    Equal(true, result.IsValid);
    Equal(2, result.Configuration!.Components.Count);
    Equal("sql-default", result.Configuration.ComponentStartupOrder[0]);
    Equal("gitea", result.Configuration.ComponentStartupOrder[1]);
    Equal(true, result.Configuration.General.DryRun);
    Equal(false, result.Configuration.General.ActionsEnabled);
    Equal(3, result.Configuration.General.MaxStartAttempts);
}

static void MalformedIniFailsClosed()
{
    var result = IniConfigurationLoader.Load("[General\nEnabled=true");
    Equal(false, result.IsValid);
    Equal(null, result.Configuration);
    Equal(true, result.Errors.Any(error => error.Contains("INI line 1")));
}

static void UnknownGlobalSectionIsRejected()
{
    var result = IniConfigurationLoader.Load(ValidIni() + "\n[Unexpected]\nValue=1");
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("Unknown section")));
}

static void UnknownGlobalKeyIsRejected()
{
    var result = IniConfigurationLoader.Load(ValidIni().Replace(
        "MonitoringIntervalSeconds=30",
        "MonitoringIntervalSeconds=30\nMonitorInterval=5"));
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("unknown key 'MonitorInterval'")));
}

static void OutOfRangeMonitoringIntervalIsRejected()
{
    var result = IniConfigurationLoader.Load(ValidIni().Replace(
        "MonitoringIntervalSeconds=30",
        "MonitoringIntervalSeconds=2"));
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("MonitoringIntervalSeconds")));
}

static void DecimalUsesInvariantCulture()
{
    var invalid = IniConfigurationLoader.Load(ValidIni().Replace("CpuThresholdPercent=45", "CpuThresholdPercent=45,5"));
    Equal(false, invalid.IsValid);

    var valid = IniConfigurationLoader.Load(ValidIni().Replace("CpuThresholdPercent=45", "CpuThresholdPercent=45.5"));
    Equal(true, valid.IsValid);
    Equal(45.5, valid.Configuration!.General.CpuThresholdPercent);
}

static void SelectedMaintenanceRequiresIds()
{
    var result = IniConfigurationLoader.Load(ValidIni().Replace(
        "Scope=All",
        "Scope=Selected"));
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("requires at least one ComponentIds")));
}

static void MaintenanceRejectsUnknownComponent()
{
    var result = IniConfigurationLoader.Load(ValidIni().Replace(
        "Scope=All\nComponentIds=",
        "Scope=Selected\nComponentIds=missing-component"));
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("unknown component ID")));
}

static void EnabledTelegramRequiresCredentials()
{
    var result = IniConfigurationLoader.Load(ValidIni().Replace(
        "[Telegram]\nEnabled=false",
        "[Telegram]\nEnabled=true"));
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("EncryptedBotToken is required")));
    Equal(true, result.Errors.Any(error => error.Contains("AdminChatId is required")));
}

static void ManagedProcessCannotBeStarted()
{
    var ini = ValidIni();
    var marker = ini.IndexOf("[Component.gitea]", StringComparison.Ordinal);
    var giteaSection = ini[marker..]
        .Replace("Kind=WindowsService", "Kind=ManagedProcess")
        .Replace("ServiceName=gitea", "ProcessName=gitea")
        .Replace("ActionPolicy=ObserveOnly", "ActionPolicy=StartIfStopped");
    ini = ini[..marker] + giteaSection;

    Equal(true, ini.Contains("Kind=ManagedProcess", StringComparison.Ordinal));
    Equal(true, ini.Contains("ActionPolicy=StartIfStopped", StringComparison.Ordinal));
    var result = IniConfigurationLoader.Load(ini);

    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("StartIfStopped is supported only for WindowsService")));
}

static void RegistryReturnsStartupOrder()
{
    var document = IniDocumentParser.Parse(ValidIni());
    var result = ComponentRegistryLoader.Load(document);

    Equal(true, result.IsValid);
    Equal("sql-default", result.TopologicalOrder[0]);
    Equal("gitea", result.TopologicalOrder[1]);
    Equal("gitea", result.Components.Single(component => component.Id == "gitea").ServiceName);
}

static void RegistryRejectsUnknownDependency()
{
    var result = IniConfigurationLoader.Load(ValidIni().Replace(
        "RequiredDependencies=sql-default",
        "RequiredDependencies=sql-missing"));
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("unknown dependency 'sql-missing'")));
}

static void RegistryRejectsMalformedComponentId()
{
    var result = IniConfigurationLoader.Load(ValidIni().Replace("[Component.gitea]", "[Component.Gitea Service]"));
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("kebab-case")));
}

static void RegistryRejectsInvalidHttpUrl()
{
    var result = IniConfigurationLoader.Load(ValidIni().Replace(
        "HttpUrl=http://127.0.0.1:3000/api/healthz",
        "HttpUrl=not-a-url"));
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("HttpUrl must be an absolute")));
}

static void RegistryRequiresTcpHostAndPort()
{
    var result = IniConfigurationLoader.Load(ValidIni().Replace(
        "ProbeSet=service-running,sql-query",
        "ProbeSet=service-running,sql-query\nTcpHost=127.0.0.1"));
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("TcpHost requires TcpPort")));
}

static void RegistryRejectsUnknownComponentKey()
{
    var result = IniConfigurationLoader.Load(ValidIni().Replace(
        "ActionPolicy=ObserveOnly\n\n[Component.gitea]",
        "ActionPolicy=ObserveOnly\nTypoKey=true\n\n[Component.gitea]"));
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("unknown key 'TypoKey'")));
}

static void RegistryRejectsEmptyDependencyEntry()
{
    var result = IniConfigurationLoader.Load(ValidIni().Replace(
        "RequiredDependencies=sql-default",
        "RequiredDependencies=sql-default,,rabbitmq"));
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("empty list item")));
}

static void CoordinatorPersistsStartLifecycle()
{
    WithTempDirectory(directory =>
    {
        var store = new JsonFileRecoveryStateStore(Path.Combine(directory, "recovery-state.json"));
        var coordinator = new RecoveryStateCoordinator(store);
        var actionId = Guid.Parse("60000000-0000-0000-0000-000000000001");

        var prepared = coordinator.PrepareStartAsync(
            "gitea", actionId, RetryPolicy(), Now(), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        Equal(1L, prepared.Generation);

        var afterPrepare = coordinator.LoadValidatedAsync(CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        Equal(RecoveryActionPhase.Prepared, afterPrepare!.PendingActions["gitea"].Phase);
        Equal(0, afterPrepare.Incidents["gitea"].AttemptsIssued);

        var issued = coordinator.MarkStartIssuedAsync(
            "gitea", actionId, RetryPolicy(), Now().AddSeconds(1), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        Equal(1, issued.Incidents["gitea"].AttemptsIssued);

        var completed = coordinator.CompleteIssuedActionAsync(
            "gitea", actionId, RecoveryAttemptOutcome.Unsuccessful, RetryPolicy(),
            Now().AddSeconds(2), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Equal(0, completed.PendingActions.Count);

        var closed = coordinator.CloseAfterHealthyAsync(
            "gitea", Now().AddSeconds(3), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Equal(RecoveryIncidentState.Closed, closed.Incidents["gitea"]);
        Equal(true, RecoveryStateSnapshotValidator.Validate(closed).IsValid);
    });
}

static void IncidentIdentityLifecycle()
{
    var actionId = Guid.Parse("50000000-0000-0000-0000-000000000001");
    var snapshot = RecoveryStateTransition.PrepareStart(
        RecoveryStateSnapshot.Empty(Now()), "gitea", actionId, RetryPolicy(), Now());
    var incidentId = snapshot.Incidents["gitea"].IncidentId;
    var incidentStartedAt = snapshot.Incidents["gitea"].StartedAtUtc;

    snapshot = RecoveryStateTransition.MarkStartIssued(
        snapshot, "gitea", actionId, RetryPolicy(), Now().AddSeconds(1));
    snapshot = RecoveryStateTransition.CompleteIssuedAction(
        snapshot, "gitea", actionId, RecoveryAttemptOutcome.Unsuccessful,
        RetryPolicy(), Now().AddSeconds(2));

    var secondActionId = Guid.Parse("50000000-0000-0000-0000-000000000002");
    snapshot = RecoveryStateTransition.PrepareStart(
        snapshot, "gitea", secondActionId, RetryPolicy(), Now().AddMinutes(1));

    Equal(incidentId, snapshot.Incidents["gitea"].IncidentId);
    Equal(incidentStartedAt, snapshot.Incidents["gitea"].StartedAtUtc);

    snapshot = RecoveryStateTransition.CloseAfterHealthy(
        snapshot, "gitea", Now().AddMinutes(1).AddSeconds(1));
    var thirdActionId = Guid.Parse("50000000-0000-0000-0000-000000000003");
    snapshot = RecoveryStateTransition.PrepareStart(
        snapshot, "gitea", thirdActionId, RetryPolicy(), Now().AddMinutes(2));

    Equal(false, incidentId == snapshot.Incidents["gitea"].IncidentId);
    Equal(Now().AddMinutes(2), snapshot.Incidents["gitea"].StartedAtUtc);
}

static void FileStoreReturnsNullForMissingState()
{
    WithTempDirectory(directory =>
    {
        var store = new JsonFileRecoveryStateStore(Path.Combine(directory, "recovery-state.json"));
        var loaded = store.LoadAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Equal(null, loaded);
    });
}

static void FileStoreRoundTripsSnapshot()
{
    WithTempDirectory(directory =>
    {
        var store = new JsonFileRecoveryStateStore(Path.Combine(directory, "recovery-state.json"));
        var snapshot = RecoveryStateTransition.PrepareStart(
            RecoveryStateSnapshot.Empty(Now()),
            "gitea",
            Guid.Parse("40000000-0000-0000-0000-000000000001"),
            RetryPolicy(),
            Now());

        store.SaveAsync(snapshot, 0, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var loaded = store.LoadAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();

        Equal(snapshot.Generation, loaded!.Generation);
        Equal(RecoveryActionPhase.Prepared, loaded.PendingActions["gitea"].Phase);
        Equal(snapshot.Incidents["gitea"].IncidentId, loaded.Incidents["gitea"].IncidentId);
        Equal(snapshot.Incidents["gitea"].StartedAtUtc, loaded.Incidents["gitea"].StartedAtUtc);
        Equal(true, RecoveryStateSnapshotValidator.Validate(loaded).IsValid);
    });
}

static void FileStoreReplacesOlderGeneration()
{
    WithTempDirectory(directory =>
    {
        var store = new JsonFileRecoveryStateStore(Path.Combine(directory, "recovery-state.json"));
        var actionId = Guid.Parse("40000000-0000-0000-0000-000000000002");
        var prepared = RecoveryStateTransition.PrepareStart(
            RecoveryStateSnapshot.Empty(Now()), "gitea", actionId, RetryPolicy(), Now());
        store.SaveAsync(prepared, 0, CancellationToken.None).AsTask().GetAwaiter().GetResult();

        var issued = RecoveryStateTransition.MarkStartIssued(
            prepared, "gitea", actionId, RetryPolicy(), Now().AddSeconds(1));
        store.SaveAsync(issued, prepared.Generation, CancellationToken.None).AsTask().GetAwaiter().GetResult();

        var loaded = store.LoadAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Equal(issued.Generation, loaded!.Generation);
        Equal(RecoveryActionPhase.Issued, loaded.PendingActions["gitea"].Phase);
        Equal(1, loaded.Incidents["gitea"].AttemptsIssued);
    });
}

static void FileStoreRejectsStaleGeneration()
{
    WithTempDirectory(directory =>
    {
        var store = new JsonFileRecoveryStateStore(Path.Combine(directory, "recovery-state.json"));
        var snapshot = RecoveryStateTransition.PrepareStart(
            RecoveryStateSnapshot.Empty(Now()),
            "gitea",
            Guid.Parse("40000000-0000-0000-0000-000000000003"),
            RetryPolicy(),
            Now());
        store.SaveAsync(snapshot, 0, CancellationToken.None).AsTask().GetAwaiter().GetResult();

        try
        {
            store.SaveAsync(snapshot, 0, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }
        catch (RecoveryStateConcurrencyException exception)
        {
            Equal(0L, exception.ExpectedGeneration);
            Equal(1L, exception.ActualGeneration);
            return;
        }

        throw new InvalidOperationException("Expected stale generation rejection.");
    });
}

static void FileStoreRejectsCorruptJson()
{
    WithTempDirectory(directory =>
    {
        var path = Path.Combine(directory, "recovery-state.json");
        Directory.CreateDirectory(directory);
        File.WriteAllText(path, "{ this is not valid JSON");

        var store = new JsonFileRecoveryStateStore(path);
        try
        {
            store.LoadAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }
        catch (RecoveryStateCorruptException)
        {
            return;
        }

        throw new InvalidOperationException("Expected corrupt recovery state rejection.");
    });
}

static void FileStoreRejectsInvalidSnapshot()
{
    WithTempDirectory(directory =>
    {
        var store = new JsonFileRecoveryStateStore(Path.Combine(directory, "recovery-state.json"));
        var invalid = new RecoveryStateSnapshot(
            schemaVersion: 99,
            generation: 1,
            savedAtUtc: Now(),
            incidents: new Dictionary<string, RecoveryIncidentState>(),
            pendingActions: new Dictionary<string, RecoveryActionIntent>());

        try
        {
            store.SaveAsync(invalid, 0, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }
        catch (RecoveryStateCorruptException)
        {
            return;
        }

        throw new InvalidOperationException("Expected invalid snapshot rejection.");
    });
}

static void WithTempDirectory(Action<string> action)
{
    var directory = Path.Combine(Path.GetTempPath(), "sso-core-tests-" + Guid.NewGuid().ToString("N"));
    try
    {
        action(directory);
    }
    finally
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }
}

static void EmptyRecoverySnapshotIsValid()
{
    var snapshot = RecoveryStateSnapshot.Empty(Now());
    Equal(true, RecoveryStateSnapshotValidator.Validate(snapshot).IsValid);
}

static void PreparedStartIsNotCounted()
{
    var prepared = RecoveryStateTransition.PrepareStart(
        RecoveryStateSnapshot.Empty(Now()),
        "gitea",
        Guid.Parse("10000000-0000-0000-0000-000000000001"),
        RetryPolicy(),
        Now());

    Equal(0, prepared.Incidents["gitea"].AttemptsIssued);
    Equal(false, prepared.Incidents["gitea"].AttemptInProgress);
    Equal(RecoveryActionPhase.Prepared, prepared.PendingActions["gitea"].Phase);
    Equal(true, RecoveryStateSnapshotValidator.Validate(prepared).IsValid);
}

static void IssuedActionIncrementsAttempt()
{
    var actionId = Guid.Parse("10000000-0000-0000-0000-000000000002");
    var prepared = RecoveryStateTransition.PrepareStart(
        RecoveryStateSnapshot.Empty(Now()), "gitea", actionId, RetryPolicy(), Now());
    var issued = RecoveryStateTransition.MarkStartIssued(
        prepared, "gitea", actionId, RetryPolicy(), Now().AddSeconds(1));

    Equal(1, issued.Incidents["gitea"].AttemptsIssued);
    Equal(true, issued.Incidents["gitea"].AttemptInProgress);
    Equal(RecoveryActionPhase.Issued, issued.PendingActions["gitea"].Phase);
    Equal(true, RecoveryStateSnapshotValidator.Validate(issued).IsValid);
}

static void CompletedActionClearsIntent()
{
    var actionId = Guid.Parse("10000000-0000-0000-0000-000000000003");
    var prepared = RecoveryStateTransition.PrepareStart(
        RecoveryStateSnapshot.Empty(Now()), "gitea", actionId, RetryPolicy(), Now());
    var issued = RecoveryStateTransition.MarkStartIssued(
        prepared, "gitea", actionId, RetryPolicy(), Now().AddSeconds(1));
    var completed = RecoveryStateTransition.CompleteIssuedAction(
        issued, "gitea", actionId, RecoveryAttemptOutcome.Unsuccessful,
        RetryPolicy(), Now().AddSeconds(2));

    Equal(0, completed.PendingActions.Count);
    Equal(1, completed.Incidents["gitea"].AttemptsIssued);
    Equal(false, completed.Incidents["gitea"].AttemptInProgress);
    Equal(true, RecoveryStateSnapshotValidator.Validate(completed).IsValid);
}

static void PersistedThirdFailureLatchesCritical()
{
    var snapshot = RecoveryStateSnapshot.Empty(Now());

    for (var attempt = 0; attempt < RetryPolicy().MaxAttempts; attempt++)
    {
        var preparedAt = Now().AddMinutes(attempt * 2);
        var actionId = Guid.Parse($"20000000-0000-0000-0000-{attempt + 1:000000000000}");
        snapshot = RecoveryStateTransition.PrepareStart(
            snapshot, "gitea", actionId, RetryPolicy(), preparedAt);
        snapshot = RecoveryStateTransition.MarkStartIssued(
            snapshot, "gitea", actionId, RetryPolicy(), preparedAt.AddSeconds(1));
        snapshot = RecoveryStateTransition.CompleteIssuedAction(
            snapshot, "gitea", actionId, RecoveryAttemptOutcome.Unsuccessful,
            RetryPolicy(), preparedAt.AddSeconds(2));
    }

    Equal(3, snapshot.Incidents["gitea"].AttemptsIssued);
    Equal(true, snapshot.Incidents["gitea"].IsCritical);
    Equal(true, RecoveryStateSnapshotValidator.Validate(snapshot).IsValid);
}

static void PreparedActionNeverReplays()
{
    var actionId = Guid.Parse("30000000-0000-0000-0000-000000000001");
    var prepared = RecoveryStateTransition.PrepareStart(
        RecoveryStateSnapshot.Empty(Now()), "gitea", actionId, RetryPolicy(), Now());
    var decision = RecoveryActionReconciler.Evaluate(
        prepared.PendingActions["gitea"],
        new RecoveryReconciliationObservation(
            ServiceStatus.Stopped, ReadinessStatus.Unknown, false, false));

    Equal(RecoveryReconciliationDecision.ManualReviewRequired, decision);
    Equal(0, prepared.Incidents["gitea"].AttemptsIssued);
}

static void IssuedRunningActionResumesObservation()
{
    var actionId = Guid.Parse("30000000-0000-0000-0000-000000000002");
    var prepared = RecoveryStateTransition.PrepareStart(
        RecoveryStateSnapshot.Empty(Now()), "gitea", actionId, RetryPolicy(), Now());
    var issued = RecoveryStateTransition.MarkStartIssued(
        prepared, "gitea", actionId, RetryPolicy(), Now().AddSeconds(1));
    var decision = RecoveryActionReconciler.Evaluate(
        issued.PendingActions["gitea"],
        new RecoveryReconciliationObservation(
            ServiceStatus.Running, ReadinessStatus.Unknown, true, false));

    Equal(RecoveryReconciliationDecision.ContinueMonitoring, decision);
}

static void IssuedStoppedActionCompletes()
{
    var actionId = Guid.Parse("30000000-0000-0000-0000-000000000003");
    var prepared = RecoveryStateTransition.PrepareStart(
        RecoveryStateSnapshot.Empty(Now()), "gitea", actionId, RetryPolicy(), Now());
    var issued = RecoveryStateTransition.MarkStartIssued(
        prepared, "gitea", actionId, RetryPolicy(), Now().AddSeconds(1));
    var decision = RecoveryActionReconciler.Evaluate(
        issued.PendingActions["gitea"],
        new RecoveryReconciliationObservation(
            ServiceStatus.Stopped, ReadinessStatus.Unknown, false, false));

    Equal(RecoveryReconciliationDecision.CompleteUnsuccessfulAttempt, decision);
}

static void HealthyObservationClosesPendingIncident()
{
    var actionId = Guid.Parse("30000000-0000-0000-0000-000000000004");
    var prepared = RecoveryStateTransition.PrepareStart(
        RecoveryStateSnapshot.Empty(Now()), "gitea", actionId, RetryPolicy(), Now());
    var issued = RecoveryStateTransition.MarkStartIssued(
        prepared, "gitea", actionId, RetryPolicy(), Now().AddSeconds(1));
    var decision = RecoveryActionReconciler.Evaluate(
        issued.PendingActions["gitea"],
        new RecoveryReconciliationObservation(
            ServiceStatus.Running, ReadinessStatus.Ready, true, false));

    Equal(RecoveryReconciliationDecision.CloseIncidentHealthy, decision);
    var closed = RecoveryStateTransition.CloseAfterHealthy(
        issued, "gitea", Now().AddSeconds(2));
    Equal(false, closed.Incidents["gitea"].IsOpen);
    Equal(actionId, closed.Incidents["gitea"].LastActionId);
    Equal(RecoveryActionResolution.ConfirmedExecuted, closed.Incidents["gitea"].LastActionResolution);
    Equal(0, closed.PendingActions.Count);
}

static void ExpiredPreparedActionRequiresReview()
{
    var actionId = Guid.Parse("30000000-0000-0000-0000-000000000005");
    var prepared = RecoveryStateTransition.PrepareStart(
        RecoveryStateSnapshot.Empty(Now()), "gitea", actionId, RetryPolicy(), Now());
    var decision = RecoveryActionReconciler.Evaluate(
        prepared.PendingActions["gitea"],
        new RecoveryReconciliationObservation(
            ServiceStatus.Running, ReadinessStatus.NotReady, true, true));

    Equal(RecoveryReconciliationDecision.ManualReviewRequired, decision);
}

static void SnapshotRejectsUnmatchedInProgressIncident()
{
    var incident = RecoveryIncidentState.StartNewIncident(Now()) with
    {
        AttemptsIssued = 1,
        AttemptInProgress = true,
        LastAttemptUtc = Now()
    };
    var snapshot = new RecoveryStateSnapshot(
        RecoveryStateSnapshot.CurrentSchemaVersion,
        1,
        Now(),
        new Dictionary<string, RecoveryIncidentState> { ["gitea"] = incident },
        new Dictionary<string, RecoveryActionIntent>());

    Equal(false, RecoveryStateSnapshotValidator.Validate(snapshot).IsValid);
}

static void RecoveryTransitionsRejectBackwardTime()
{
    var snapshot = RecoveryStateSnapshot.Empty(Now());
    try
    {
        RecoveryStateTransition.PrepareStart(
            snapshot,
            "gitea",
            Guid.Parse("30000000-0000-0000-0000-000000000006"),
            RetryPolicy(),
            Now().AddSeconds(-1));
    }
    catch (ArgumentOutOfRangeException)
    {
        return;
    }

    throw new InvalidOperationException("Expected backward timestamp rejection.");
}

static void SampleIniPassesSemanticValidation()
{
    var path = Path.Combine(AppContext.BaseDirectory, "ServerStartupOrchestrator.example.ini");
    var result = IniConfigurationLoader.Load(File.ReadAllText(path));

    Equal(true, result.IsValid);
    Equal(11, result.Configuration!.Components.Count);
    Equal(60, result.Configuration.Telegram.RepeatNotificationCooldownMinutes);
    Equal(256, result.Configuration.Telegram.NotificationQueueCapacity);
    var order = result.Configuration.ComponentStartupOrder.ToList();
    Equal(true, order.IndexOf("sql-default") < order.IndexOf("gitea"));
    Equal(true, order.IndexOf("onec-agent") < order.IndexOf("onec-cluster-manager"));
}

static void ApplicationEndpointRequiresEndpoint()
{
    var ini = ValidIni();
    var marker = ini.IndexOf("[Component.gitea]", StringComparison.Ordinal);
    var giteaSection = ini[marker..]
        .Replace("Kind=WindowsService", "Kind=ApplicationEndpoint")
        .Replace("ServiceName=gitea\n", "")
        .Replace("ProbeSet=service-running,http-health", "ProbeSet=service-running")
        .Replace("HttpUrl=http://127.0.0.1:3000/api/healthz\n", "")
        .Replace("ExpectedHttpStatusCode=200\n", "");
    ini = ini[..marker] + giteaSection;

    Equal(true, ini.Contains("Kind=ApplicationEndpoint", StringComparison.Ordinal));
    Equal(false, ini.Contains("HttpUrl=", StringComparison.Ordinal));
    var result = IniConfigurationLoader.Load(ini);

    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("ApplicationEndpoint requires HttpUrl")));
}

static void RegistryRejectsNumericEnum()
{
    var result = IniConfigurationLoader.Load(ValidIni().Replace(
        "ActionPolicy=ObserveOnly",
        "ActionPolicy=0"));
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("unsupported value '0'")));
}

static void MaintenanceRejectsDuplicateComponentIds()
{
    var result = IniConfigurationLoader.Load(ValidIni().Replace(
        "Scope=All\nComponentIds=",
        "Scope=Selected\nComponentIds=gitea,gitea"));
    Equal(false, result.IsValid);
    Equal(true, result.Errors.Any(error => error.Contains("ComponentIds contains duplicate items")));
}

static string ValidIni() => """
[General]
Enabled=true
DryRun=true
ActionsEnabled=false
MonitoringIntervalSeconds=30
CpuThresholdPercent=45
DiskQueueThreshold=2.0

[Maintenance]
Enabled=false
Scope=All
ComponentIds=

[Telegram]
Enabled=false

[Logging]
WindowsEventLogEnabled=true

[Component.sql-default]
Enabled=true
Kind=WindowsService
ServiceName=MSSQLSERVER
SqlServer=127.0.0.1
SqlDatabase=master
ProbeSet=service-running,sql-query
ActionPolicy=ObserveOnly

[Component.gitea]
Enabled=true
Kind=WindowsService
ServiceName=gitea
RequiredDependencies=sql-default
ProbeSet=service-running,http-health
HttpUrl=http://127.0.0.1:3000/api/healthz
ExpectedHttpStatusCode=200
ActionPolicy=ObserveOnly
""".Replace("\r\n", "\n");

static void IniParserHandlesWindowsCrLfLineEndings()
{
    var lf = IniConfigurationLoader.Load(ValidIni());
    var crlf = IniConfigurationLoader.Load(ValidIni().Replace("\n", "\r\n"));

    Equal(true, lf.IsValid);
    Equal(true, crlf.IsValid);
    Equal(System.Text.Json.JsonSerializer.Serialize(lf.Configuration),
        System.Text.Json.JsonSerializer.Serialize(crlf.Configuration));
}

static void InconsistentRetryStateFailsClosed()
{
    var corrupted = RecoveryIncidentState.StartNewIncident(Now()) with
    {
        AttemptsIssued = 2,
        LastAttemptUtc = null
    };

    Equal(RecoveryAttemptDecision.InvalidState,
        RecoveryAttemptEvaluator.Evaluate(corrupted, RetryPolicy(), Now()));
}

static RecoveryAttemptPolicy RetryPolicy() =>
    new(MaxAttempts: 3, Cooldown: TimeSpan.FromSeconds(30));

static ComponentDependencyDefinition Definition(
    string id,
    string[]? required = null,
    string[]? optional = null) =>
    new(id, required ?? [], optional ?? []);

static DateTimeOffset Now() => DateTimeOffset.Parse("2026-12-04T12:00:00Z");

static ServerLoadSnapshot Sample(double cpu, double disk, int secondsAgo) =>
    new(cpu, disk, Now().AddSeconds(-secondsAgo));

static LoadGateDecision EvaluateLoad(
    IReadOnlyList<ServerLoadSnapshot> samples,
    int requiredSamples,
    TimeSpan? maximumAge = null) =>
    LoadWindowEvaluator.Evaluate(
        samples,
        requiredSamples,
        maxCpuUtilityPercent: 45,
        maxDiskQueueLength: 2,
        maximumSampleAge: maximumAge ?? TimeSpan.FromSeconds(10),
        nowUtc: Now());

static OrchestrationObservation Observation(
    bool execution,
    ReadinessStatus readiness,
    bool dependenciesReady = true,
    bool maintenance = false,
    bool actionInProgress = false,
    bool criticalIncident = false) =>
    new(execution, readiness, dependenciesReady, maintenance, actionInProgress, criticalIncident);

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
}
