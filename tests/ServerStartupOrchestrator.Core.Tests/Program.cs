using ServerStartupOrchestrator.Core.Configuration;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Scheduling;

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
    ("INI parser preserves internal spaces and equals signs in values", IniParserPreservesValueContent)
};

var failures = new List<string>();
foreach (var test in tests)
{
    try
    {
        test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception exception)
    {
        failures.Add($"{test.Name}: {exception.Message}");
        Console.WriteLine($"FAIL {test.Name}: {exception.Message}");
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
        RecoveryIncidentState.StartNewIncident(),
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
        RecoveryIncidentState.StartNewIncident(),
        RetryPolicy(),
        Now());

    Equal(RecoveryAttemptDecision.AttemptInProgress,
        RecoveryAttemptEvaluator.Evaluate(state, RetryPolicy(), Now().AddMinutes(1)));
}

static void RecoveryCooldownBlocksRetry()
{
    var state = new RecoveryIncidentState(
        AttemptsIssued: 1,
        IsOpen: true,
        IsCritical: false,
        AttemptInProgress: false,
        LastAttemptUtc: Now().AddSeconds(-10));

    Equal(RecoveryAttemptDecision.Cooldown,
        RecoveryAttemptEvaluator.Evaluate(state, RetryPolicy(), Now()));
}

static void ThirdUnsuccessfulAttemptLatchesCritical()
{
    var state = RecoveryIncidentState.StartNewIncident();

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
    var state = RecoveryIncidentState.StartNewIncident();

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
        RecoveryIncidentState.StartNewIncident(),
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

static void InconsistentRetryStateFailsClosed()
{
    var corrupted = new RecoveryIncidentState(
        AttemptsIssued: 2,
        IsOpen: true,
        IsCritical: false,
        AttemptInProgress: false,
        LastAttemptUtc: null);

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
