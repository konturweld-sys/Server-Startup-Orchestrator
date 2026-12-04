# Core Implementation Baseline

**Status:** Stage 4 Core is implemented and CI-verified (125/125). Stage 5.1 has created `ServerStartupOrchestrator.Worker` targeting `net10.0-windows`, registered as a Windows Service host, with a Core project reference and CI smoke-test mode. Windows CI run 47327163146 passed the Worker build (0 warnings/0 errors) and host smoke test. Windows adapters and runtime composition are not implemented yet.

## 1. Project boundaries

- `src/ServerStartupOrchestrator.Core` targets platform-neutral `net10.0`. It contains domain types, readiness contracts, deterministic scheduling logic, the watchdog runtime loop, all/selected maintenance gating, dry-run/action gating, and notification queue/deduplication.
- `src/ServerStartupOrchestrator.Worker` targets `net10.0-windows`; it owns Windows Service Control Manager, Windows performance counters, DPAPI, Windows Event Log, Windows Service lifetime, and host composition. The current project is only the host skeleton; adapters are subsequent Stage 5 work.
- Probe implementations remain read-only. Service-control operations belong to a separate action interface and are gated by configuration, maintenance, dependency state, load gate, and explicit authorization.
- Do not add machine-specific service names, ports, process names, connection strings, or dependencies to the Core assembly.

## 2. Initial domain types

The current Core baseline defines:
- ManagementPolicy: ObserveOnly and StartIfStopped.
- ReadinessStatus: Unknown, NotReady, Ready.
- OrchestrationState: Pending, DeferredByLoad, StartingService, ProbingReadiness, Healthy, Degraded, ReadinessUnknown, BlockedByDependency, RecoveryPending, Recovering, Critical, MaintenancePaused.
- ServiceStatus: platform-neutral mapping of SCM states, retaining transitional states.
- ServerLoadSnapshot: nullable CPU Utility and disk queue metrics; invalid/missing metrics are Unknown.
- IReadinessProbe and immutable ProbeResult contracts.
- LoadWindowEvaluator: pure evaluation of a complete consecutive sample window.
- OrchestrationObservation and OrchestrationStateEvaluator: deterministic projection of watchdog observations into orchestration state, including a latched Critical incident.
- ComponentDependencyDefinition, DependencyGraphValidator, and DependencyGraphValidationResult: strict ID/reference validation, duplicate and self-edge detection, required/optional cycle detection, and deterministic prerequisite-first ordering.
- RecoveryAttemptPolicy, RecoveryIncidentState, and RecoveryAttemptEvaluator: persistable attempt snapshots with stable incident IDs/start times, cooldown gating, duplicate-action suppression, Critical latching after the configured number of unsuccessful issued attempts, and reset only after confirmed Healthy.
- IniDocumentParser and immutable IniDocument/IniSection types: UTF-8 BOM-compatible text input, case-insensitive sections/keys, duplicate rejection, line-numbered syntax errors, and preservation of internal value content.
- IniConfigurationLoader and immutable typed settings: strict known-section/key validation, invariant numeric parsing, bounded values, fail-closed defaults, maintenance reference checks, and Telegram credential requirements.
- ComponentRegistryLoader and ComponentConfiguration: component field validation, probe-specific endpoint requirements, strict action/kind compatibility, mandatory endpoint fields for ApplicationEndpoint, semantic validation of the committed sample INI, and validated prerequisite-first registry order.

## 3. Load-window implementation rules

The sampler/host adapter is responsible for collecting time-separated samples and resetting its consecutive-good window after any bad sample. LoadWindowEvaluator accepts a completed sample sequence and allows a start only if the final required window is fully known, fresh, strictly time-ordered, and within both thresholds.

The first PerformanceCounter read must be treated as a warm-up where required by the counter API. It must never be interpreted as proof of zero load. The host adapter must continue sampling until the full window passes or MaxLoadWaitSeconds expires. Timeout and Unknown produce DeferredByLoad, not a forced start.

## 4. Probe implementation order

1. Service state adapter (read-only SCM observation).
2. ServiceOnlyStableProbe.
3. ProcessExistsProbe.
4. TcpPortProbe for verified static endpoints only.
5. SqlQueryProbe with structured settings and dynamic named-instance discovery validation.
6. HttpEndpointProbe for explicitly configured endpoints.
7. RabbitMQ diagnostic adapter using a fixed executable/argument contract.

A probe result of Ready proves only the condition explicitly named by that probe. Process existence and stable SCM Running are not substitutes for application-level health.

## 5. SQL probe safeguards

- Build connection settings from validated structured INI fields; do not accept arbitrary executable commands or raw password-bearing connection strings.
- Windows Integrated Security uses the Orchestrator service identity.
- For named instances, SQL Browser/UDP 1434 is a possible dynamic endpoint discovery mechanism; verify it on the target server. Do not assume that SqlClient instance syntax guarantees successful discovery in every protocol/firewall configuration.
- SELECT 1 verifies query execution against the connected database context. To verify a configured application database, separately check its state_desc is ONLINE. A SELECT 1 against master alone is insufficient.
- Authentication/authorization or metadata visibility problems are Unknown, not proof that SQL itself is NotReady.

## 6. Load counter safeguards

The preferred CPU candidate is Processor Information / % Processor Utility / _Total. The disk candidate is PhysicalDisk / Current Disk Queue Length / _Total. Both require read-only validation on the target host. _Total may conceal a busy individual device; final disk instance selection and thresholds remain open until host observations are collected.

Counter exceptions, missing instances, non-finite values, and stale samples map to Unknown. The sampler must not crash the monitoring loop.

## 7. Current implementation files

- `Domain/OrchestrationObservation.cs` and `Domain/OrchestrationStateEvaluator.cs`
- `Domain/ComponentDependencyDefinition.cs`, `DependencyGraphValidator.cs`, and `DependencyGraphValidationResult.cs`
- `Domain/RecoveryAttemptPolicy.cs`, `RecoveryIncidentState.cs`, `RecoveryAttemptDecision.cs`, and `RecoveryAttemptEvaluator.cs`
- `Configuration/IniDocumentParser.cs`, `IniDocument.cs`, `IniSection.cs`, and `IniParseException.cs`
- `Configuration/IniConfigurationLoader.cs`, `OrchestratorConfiguration.cs`, `ConfigurationLoadResult.cs`, `ComponentRegistryLoader.cs`, `ComponentRegistryLoadResult.cs`, `ComponentConfiguration.cs`, and `ComponentKind.cs`
- `Persistence/RecoveryStateSnapshot.cs`, `RecoveryStateSnapshotValidator.cs`, `RecoveryActionIntent.cs`, `RecoveryStateTransition.cs`, `RecoveryActionReconciler.cs`, `IntentReconciliationRule.cs`, `RecoveryStateCoordinator.cs`, `BootReconciliationCoordinator.cs`, `StartupReconciliationPipeline.cs`, `ComponentObservedFact.cs`/`IComponentFactObserver`, `StartupGateState.cs`, `IRecoveryStateStore.cs`, `JsonFileRecoveryStateStore.cs`, and related decision/result types
- `Runtime/OrchestratorRuntimeLoop.cs`, `IOrchestratorClock.cs`, and `ISystemBootSnapshotProvider.cs` — unified lifecycle, monotonic cycle timing, and OS boot snapshot boundary.
- `Notifications/OrchestratorEvent.cs`, `NotificationDeduplicator.cs`, `DiagnosticNotificationDispatcher.cs`, and `IOrchestratorEventSink.cs` — incident-aware deduplication and bounded asynchronous in-memory outbox.
- `tests/ServerStartupOrchestrator.Core.Tests` — dependency-free automated assertion runner (125 checks; GitHub Actions run 47321051041 passed 125/125).

- `Domain/ReadinessStatus.cs`
- `Domain/ManagementPolicy.cs`
- `Domain/OrchestrationState.cs`
- `Domain/ServiceStatus.cs`
- `Domain/ServerLoadSnapshot.cs`
- `Probes/IReadinessProbe.cs`, `ProbeContext.cs`, `ProbeResult.cs`, and `ProbeFailureKind.cs`
- `Scheduling/LoadGateDecision.cs`, `LoadWindowEvaluator.cs`, `LoadStabilityGate.cs`, `LoadStabilityPolicy.cs`, `IServerLoadProvider.cs`, `IComponentCommandExecutor.cs`, `SchedulingCycleContext.cs`, and `DagLaunchScheduler.cs`

The dependency validator treats required and optional edges as part of one directed graph for cycle detection. Required/optional classification remains available to later orchestration logic; a valid topological order is returned only when the entire graph passes validation.

INI syntax parsing, typed semantic validation, and component-section registry loading are implemented. File I/O, file-change watching, last-known-good snapshot replacement, and atomic configuration reload remain host responsibilities and are not implemented yet.

The recovery snapshot (schema v2), intent lifecycle, invariant validation, immutable transitions, typed load outcomes, v1-to-v2 migration, compare-and-swap store interface, atomic OS boot reconciliation coordinator, restart classification, and platform-neutral atomic JSON file store are implemented. The read-only Windows fact observer, Windows service identity/ACL provisioning, backup/retention policy, and SCM adapter integration remain pending.

Recovery accounting, durable atomic persistence, OS boot reconciliation, retryable unresolved-intent reconciliation, DAG launch scheduling, and the unified watchdog lifecycle are implemented in Core. The notification queue is intentionally in-memory and bounded; delivery is isolated behind `IOrchestratorEventSink`. Windows observation, service-control execution, Windows load sampling, durable notification delivery, and sink adapters remain host responsibilities.

These files are committed and were compiled/tested by GitHub Actions with .NET SDK 10.0.404; all 125 assertions passed. They have not yet been compiled or test-executed in the user's development environment.

## 8. Build and verification gate

The exact SDK patch is intentionally not pinned until verified on the development workstation. Do not invent a global.json version. Run the dependency-free Core test runner with `dotnet run --project tests/ServerStartupOrchestrator.Core.Tests/ServerStartupOrchestrator.Core.Tests.csproj`. Once the SDK is verified:
- pin the SDK in global.json after workstation verification;
- retain the 125/125 Core CI acceptance gate;
- begin Stage 5 by creating the `ServerStartupOrchestrator.Worker` Windows Worker Service host project and Windows infrastructure adapters.

No production host changes or service installation are part of this stage.
