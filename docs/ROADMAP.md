# Implementation Roadmap

**Current stage:** Stage 5.3 — Core and the Windows service/observation adapter layer are implemented. CI run 47332182713 passed Linux Core assertions and Windows Worker build plus service/probe smoke tests. Durable outbox, full runtime composition, least-privilege service setup, and production validation remain outstanding.

## Stage 0 — Repository and design baseline

- [x] Create repository baseline.
- [x] Record approved operating principles.
- [x] Record known server facts and outstanding verification items.
- [x] Define component state model and recovery-attempt semantics.
- [x] Define strict INI configuration contract and fail-closed validation requirements.
- [x] Create a sample INI with dry-run enabled and all service-control actions disabled.
- [x] Inventory monitored components, known probes, and evidence-backed dependency edges.
- [x] Define uniform readiness probe result semantics, timeout/cancellation, aggregation, freshness, and security boundaries.
- [x] Define load-aware startup scheduling, nullable host metrics, stable-window gating, and safe deferral behavior.
- [x] Separate development workstation requirements from production runtime/deployment requirements.
- [ ] Verify the development workstation's Visual Studio version and .NET 10 SDK.
- [ ] Select and record the exact .NET SDK patch version; then pin it in `global.json`.
- [ ] Select framework-dependent or self-contained publishing before production deployment.

**Note:** Visual Studio and the .NET SDK are development-workstation requirements. The production server does not need Visual Studio or the SDK; its runtime prerequisites depend on the publish model selected later.

## Stage 1 — Safe application skeleton

- [ ] Verify the development workstation's selected .NET 10 SDK and pin its exact patch in global.json.
- [x] Create the platform-neutral Core class library and initial domain/probe/load-gate contracts.
- [x] Add the pure load-window evaluator with explicit Unknown/threshold/freshness handling.
- [x] Create `ServerStartupOrchestrator.sln` and the `ServerStartupOrchestrator.Worker` host project targeting `net10.0-windows` (Stage 5.1).
- [x] Implement strict INI syntax parser and typed semantic configuration validation.
- [x] Implement component registry loading, strict field validation, dependency graph validation, and prerequisite-first ordering.
- [ ] Add structured logging abstractions.
- [x] Add maintenance/pause control for all or selected components in the Core runtime.
- [x] Enforce DryRun and ActionsEnabled gates before the Core scheduler can issue SCM commands.
- [x] Implement the documented component state model and pure transition evaluator.
- [x] Add dependency-free automated Core assertions for state transitions, load-window evaluation, and dependency graph validation.
- [x] Add automated assertions for INI syntax parsing, semantic configuration validation, component registry loading, dependency-graph validation, and recovery-attempt accounting.

**Acceptance:** Core builds cleanly on the pinned .NET 10 SDK; all automated tests pass; does not install itself or modify any production service.

## Stage 2 — Read-only monitoring

- [ ] Implement Windows service state inspection.
- [ ] Implement the uniform asynchronous probe contract, bounded scheduler, cancellation, freshness, and aggregation.
- [ ] Implement process and TCP probes.
- [ ] Implement read-only CPU/disk load sampling and stable-window scheduling gate.
- [ ] Implement SQL readiness probes for both SQL instances.
- [ ] Implement RabbitMQ readiness probe.
- [ ] Implement 1C process/port probes.
- [ ] Implement Gitea HTTP readiness probe.
- [ ] Investigate vendor-supported readiness probes for PDM/Manage components.

**Acceptance:** reports readiness accurately in dry-run mode; stale or Unknown results are never treated as Ready; no start/stop/restart actions are executed.

## Stage 3 — Telegram and secure configuration

- [ ] Finalize service identity and DPAPI protection scope.
- [ ] Implement secure token provisioning.
- [ ] Implement Telegram message delivery with bounded timeout.
- [ ] Implement durable retry queue and incident de-duplication.
- [ ] Verify that secrets never appear in logs or diagnostics.

**Acceptance:** test notifications can be sent with a dedicated bot; token is never stored in plaintext.

## Stage 4 — Dependency and recovery engine

- [x] Implement pure dependency graph validation and runtime registry integration.
- [x] Serialize scheduler cycles and enforce one durable start slot per watchdog cycle.
- [x] Implement pure three-attempt accounting, cooldown gating, persistent-state validation, Critical latching, and watchdog-confirmed incident closure.
- [x] Define versioned recovery snapshots, invariant validation, immutable transitions, store interface, and safe restart-reconciliation decisions in Core.
- [x] Add coordinator tests for Prepared-before-SCM ordering, ambiguous side-effect handling, storage failures, generation conflicts, and restart restoration.
- [x] Specify fail-closed policy distinguishing controller restarts, planned OS restarts, and unexpected OS restarts.
- [x] Implement pure `RestartClassifier`, boot-session models, planned-reboot marker validation, and deterministic unit tests.
- [x] Persist boot baseline and one-time planned-restart marker atomically with recovery state; implement `BootReconciliationCoordinator` and ordering/gate tests.
- [x] Implement platform-neutral JSON file storage with write-through, atomic replacement, and generation compare-and-swap.
- [x] Implement `StartupReconciliationPipeline` with read-only component fact observer contract and durable Prepared/Issued intent reconciliation.
- [x] Require read-after-write verification before opening the SCM gate; propagate unresolved gates to required dependents.
- [x] Keep independent DAG branches eligible when another branch is Critical or dependency-blocked.
- [x] Continue independent monitoring after a critical failure.
- [x] Implement the unified `OrchestratorRuntimeLoop` with one-time boot initialization, bounded observation concurrency, per-component readiness timeout, fixed-rate cadence, unresolved retry reconciliation, dry-run/action gating, and graceful cancellation.
- [x] Implement bounded diagnostic notification channel, DropOldest overflow, incident-aware state/reason deduplication, configurable reminder cooldown, and isolated delivery retries.
- [x] Add seven end-to-end runtime and notification acceptance scenarios, including storage-corruption fail-closed behavior and next-tick reconciliation of failed Issued actions; all 125 Core checks pass in GitHub Actions run 47321051041.

**Acceptance:** automated tests cover dependency failure, retry exhaustion, Critical persistence/recovery, maintenance pause, and unrelated component continuity.

## Stage 5 — Windows Worker Service and infrastructure adapters

- [x] Create `ServerStartupOrchestrator.Worker` targeting `net10.0-windows` with Core project reference and Windows Service host registration.
- [x] Implement reliable Windows boot identity/time provider using `GetTickCount64` cross-checked against the latest `Kernel-General` Event ID 12; missing, inaccessible, stale, or contradictory evidence returns `IsReliable = false`.
- [x] Implement read-only SCM observation and explicitly gated Start executor without changing service StartMode; Start allowlist includes only configured WindowsService + StartIfStopped components.
- [x] Implement the Windows read-only component fact observer and readiness aggregation adapter with a shared per-component timeout.
- [ ] Implement the Windows durable recovery-state store adapter with restrictive directory/file ACLs.
- [ ] Provision the least-privilege service identity and integrate the post-gate scheduler with SCM.
- [x] Implement read-only Processor Information and PhysicalDisk load sampler with one-second counter warm-up, bounded sample history, disposal/recreation after failures, and Unknown fallback.
- [x] Implement bounded SQL, process, process-owned TCP port correlation, static TCP, HTTP, and ServiceRunningOnly readiness probes; unsupported probe IDs remain Unknown.
- [ ] Implement Telegram sink and background notification dispatcher host.
- [ ] Wire DI, configuration, structured logging, maintenance mode, and Windows Service lifetime.

**Acceptance:** Windows CI run 47332182713 builds Worker with zero warnings/errors and passes `--smoke-test`; checks include read-only EventLog service observation, nonexistent service -> Unknown, ObserveOnly/no-ServiceName Start rejection, ambiguous Start timeout, and local TCP/HTTP/process probes. Core CI also passes. Production deployment remains unauthorized.

## Stage 6 — Operational validation

- [ ] Run dry-run monitoring on the target server.
- [ ] Compare reported status against manual checks.
- [ ] Validate Telegram outage handling.
- [ ] Validate log ordering and redaction.
- [ ] Review all actions before enabling recovery.

**Acceptance:** user reviews dry-run results and explicitly approves any production recovery capability.

## Stage 7 — Deployment (separate authorization required)

- [ ] Prepare service installation and rollback instructions.
- [ ] Confirm service identity and ACLs.
- [ ] Back up deployment configuration.
- [ ] Obtain explicit user approval.
- [ ] Install and start the orchestrator service.
- [ ] Enable recovery actions only after separate approval.
