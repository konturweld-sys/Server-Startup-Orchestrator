# Core Implementation Baseline

**Status:** Stage 4 Core is implemented and CI-verified (125/125). Stages 5.1–5.4 code are implemented. Windows CI run [47337854100](https://github.com/konturweld-sys/Server-Startup-Orchestrator/actions/runs/47337854100) passed the Worker build and smoke tests for Windows adapters, durable Outbox, redaction/quarantine, Telegram acknowledgement after 429 retry, and isolated runtime composition. Stage 6 target-server ObserveOnly validation and final service-identity provisioning remain outstanding; no production deployment has occurred.

## 1. Project boundaries

- `src/ServerStartupOrchestrator.Core` targets platform-neutral `net10.0`. It contains domain types, readiness contracts, deterministic scheduling logic, the watchdog runtime loop, all/selected maintenance gating, dry-run/action gating, and notification queue/deduplication.
- `src/ServerStartupOrchestrator.Worker` targets `net10.0-windows`; it owns Windows Service Control Manager, Windows performance counters, Event Log boot evidence, Windows Service lifetime, Windows-specific probes, NTFS ACL enforcement, DPAPI token unprotection, durable filesystem Outbox, Event Log notification sink, Telegram.Bot sender, and full runtime composition. It references Core and keeps Windows APIs out of Core.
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

1. `WindowsServiceExecutorAndObserver`: read-only SCM status, allowlisted Start, short-lived ServiceController handles, and ambiguous timeout preservation.
2. `ServiceRunningOnlyProbe` for services without a verified application protocol.
3. `ProcessExistsProbe` and `ProcessPortCorrelationProbe` for process identity and process-owned TCP listener ranges.
4. `TcpPortProbe` for explicitly configured static endpoints.
5. `SqlQueryProbe` with either a full INI connection string or structured host/instance/database fields.
6. `HttpEndpointProbe` for explicitly configured HTTP(S) health endpoints.

A probe result of Ready proves only the condition explicitly named by that probe. Process existence and stable SCM Running are not substitutes for application-level health.

## 5. SQL probe safeguards

- Build SQL connections from validated INI `SqlConnectionString` or structured host/instance/database fields; do not accept executable commands.
- If a connection string contains credentials, protect the INI with restrictive ACLs and never emit the string in diagnostics or logs.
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
- `Notifications/OrchestratorEvent.cs`, `NotificationDeduplicator.cs`, `DiagnosticNotificationDispatcher.cs`, and `IOrchestratorEventSink.cs` — incident-aware deduplication and bounded asynchronous in-memory channels. Worker persistence/delivery is implemented by `Notifications/FileSystemOutboxStore.cs`, `DurableDiagnosticEventSink.cs`, `WindowsEventLogSink.cs`, `TelegramOutboxSender.cs`, and `Notifications/DiagnosticSecretRedactor.cs`.
- `tests/ServerStartupOrchestrator.Core.Tests` — dependency-free automated assertion runner (139 checks; GitHub Actions run 47352432176 passed 139/139).

- `Domain/ReadinessStatus.cs`
- `Domain/ManagementPolicy.cs`
- `Domain/OrchestrationState.cs`
- `Domain/ServiceStatus.cs`
- `Domain/ServerLoadSnapshot.cs`
- `Probes/IReadinessProbe.cs`, `ProbeContext.cs`, `ProbeResult.cs`, and `ProbeFailureKind.cs`
- `Scheduling/LoadGateDecision.cs`, `LoadWindowEvaluator.cs`, `LoadStabilityGate.cs`, `LoadStabilityPolicy.cs`, `IServerLoadProvider.cs`, `IComponentCommandExecutor.cs`, `SchedulingCycleContext.cs`, and `DagLaunchScheduler.cs`

The dependency validator treats required and optional edges as part of one directed graph for cycle detection. Required/optional classification remains available to later orchestration logic; a valid topological order is returned only when the entire graph passes validation.

INI syntax parsing, typed semantic validation, and component-section registry loading are implemented. File I/O, file-change watching, last-known-good snapshot replacement, and atomic configuration reload remain host responsibilities and are not implemented yet.

The recovery snapshot (schema v2), intent lifecycle, invariant validation, immutable transitions, typed load outcomes, v1-to-v2 migration, compare-and-swap store interface, atomic OS boot reconciliation coordinator, restart classification, and platform-neutral atomic JSON file store are implemented. The read-only Windows fact observer, runtime ACL enforcement, and SCM adapter integration are implemented. Final service identity provisioning, deployment backup/retention policy, and target-server verification remain pending.

Recovery accounting, durable atomic persistence, OS boot reconciliation, retryable unresolved-intent reconciliation, DAG launch scheduling, and the unified watchdog lifecycle are implemented in Core. The Core notification channels remain bounded in-memory queues; the Worker consumer commits events to the durable filesystem Outbox before network delivery. Critical events use a non-dropping priority channel in Core and are not evicted by the Outbox soft capacity limit. Windows observation, allowlisted service-control execution, Windows load sampling, readiness probes, NTFS ACL enforcement, DPAPI token unprotection, Windows Event Log reporting, Telegram delivery, and complete Worker runtime composition are implemented. Final service identity provisioning and target-server validation remain operational tasks.

These files are committed and were compiled/tested by GitHub Actions with .NET SDK 10.0.404; all 139 assertions passed in run 47352432176. They have not yet been compiled or test-executed in the user's development environment.

## 8. Interactive Telegram command gateway — Stage 5.5

The Core command boundary is implemented independently of Telegram.Bot:

- `RuntimeStatusSnapshotProvider` publishes a copied immutable projection with `Interlocked.Exchange`; readers use `Volatile.Read` and do not run probes.
- `BotCommandRouter` enforces the configured administrator chat, optional user allowlist, per-chat rate limit, and Telegram message-age guard. It supports `/status`, `/incident`, `/help`, `/plan-reboot`, and `/cancel-reboot`.
- All dynamic status and diagnostic text is HTML-encoded before Worker sends `ParseMode.Html`.
- `RebootMarkerCoordinator` requires a Found, valid snapshot and trusted boot baseline. It saves through `IRecoveryStateStore.SaveAsync(next, expectedGeneration)`, retries one generation conflict by re-reading and rebuilding, and does not write when cancellation finds no active marker.
- The incident schema stores only its latest reconciliation outcome; `/incident` reports that value and does not claim a full outcome history.

Worker uses one Telegram client for Outbox delivery and Long Polling. Interactive replies are sent directly with a bounded timeout and are not written to the durable Outbox. Polling accepts Message updates only, drops pending updates on startup, and throttles Event Log diagnostics by exception type. The listener is opt-in via `EnableInteractiveCommands=false` by default. The token remains DPAPI-protected for the service identity.

`/reset-critical` is deferred. No Telegram command calls SCM or performs a Windows reboot. Stage 5.5 CI verification passed in [run 47352432176](https://github.com/konturweld-sys/Server-Startup-Orchestrator/actions/runs/47352432176): 139/139 Core assertions, Windows Worker build with zero warnings/errors, and smoke-test success. Stage 6 remains an ObserveOnly target-host validation step and production deployment is not authorized.

## 9. Build and verification gate

The exact SDK patch is intentionally not pinned until verified on the development workstation. Do not invent a global.json version. Run the dependency-free Core test runner with `dotnet run --project tests/ServerStartupOrchestrator.Core.Tests/ServerStartupOrchestrator.Core.Tests.csproj`. Once the SDK is verified:
- pin the SDK in global.json after workstation verification;
- retain the 125/125 Core CI acceptance gate;
- Stage 5.4 code is complete and CI-verified. Continue with Stage 6 ObserveOnly validation on the target Windows Server 2025 host after the service identity and DPAPI token are provisioned.

No production host changes or service installation are part of this stage.


Telegram command-menu entries use underscore aliases `plan_reboot` and `cancel_reboot`, because the Bot API command-name grammar excludes hyphens. The Core router normalizes both aliases and the documented hyphenated forms.
