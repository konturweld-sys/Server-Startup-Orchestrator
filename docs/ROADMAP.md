# Implementation Roadmap

**Current stage:** Stage 5.4 code is implemented and CI-verified. GitHub Actions run 47337854100 passed Linux Core assertions and Windows Worker build plus the full Worker smoke-test suite (durable Outbox, redaction, quarantine, Telegram 429/retry/acknowledgement, and isolated runtime composition). Stage 6 operational validation is next. No production deployment or service-control action has been performed.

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
- [x] Use the Core atomic JSON recovery-state store from Worker and enforce restrictive NTFS ACLs on State, Outbox, Logs, and the secret-bearing INI file.
- [x] Integrate the post-gate scheduler with the allowlisted Windows SCM executor. Provisioning the final least-privilege service identity remains a deployment prerequisite, not a CI action.
- [x] Implement read-only Processor Information and PhysicalDisk load sampler with one-second counter warm-up, bounded sample history, disposal/recreation after failures, and Unknown fallback.
- [x] Implement bounded SQL, process, process-owned TCP port correlation, static TCP, HTTP, and ServiceRunningOnly readiness probes; unsupported probe IDs remain Unknown.
- [x] Implement durable filesystem Outbox, Critical-priority handling, corruption quarantine, secret redaction, Windows Event Log sink, and Telegram.Bot background sender with Retry-After and exponential backoff.
- [x] Wire validated INI loading, DI runtime composition, load sampling, maintenance/dry-run gates, notification consumer/sender lifecycle, and Windows Service lifetime. File logging settings remain configuration metadata; only host logging and Windows Event Log are currently wired.

**Acceptance:** Windows CI run [47338911369](https://github.com/konturweld-sys/Server-Startup-Orchestrator/actions/runs/47338911369) builds Worker and passes `--smoke-test`; checks include read-only EventLog service observation, SCM safety gates, ambiguous Start handling, TCP/HTTP/process probes, Outbox FIFO/capacity/quarantine/redaction, Telegram 429 followed by successful acknowledgement, and isolated Worker runtime startup/shutdown. Linux Core assertions also pass. Production deployment remains unauthorized.

## Stage 5.5 — Interactive Telegram command gateway

- [x] Add immutable, atomically published `RuntimeStatusSnapshot`; command reads do not invoke probes or access the state file.
- [x] Add Telegram-independent Core command contracts, strict chat/user allowlisting, per-chat rate limiting, stale-message rejection, and HTML-safe formatting.
- [x] Add `/status`, `/incident`, `/help`, `/plan-reboot`, and `/cancel-reboot`.
- [x] Commit reboot markers through the existing `IRecoveryStateStore` generation compare-and-swap; reject missing/corrupt state and an absent boot baseline.
- [x] Add Worker Long Polling listener with one shared `ITelegramBotClient`, direct interactive replies, pending-update drop, command menu registration, and throttled polling diagnostics.
- [x] Keep Telegram token encrypted with the existing DPAPI CurrentUser mechanism; interactive mode is opt-in and defaults to disabled.
- [x] Pass Linux Core assertions and Windows Worker build/smoke-test: [CI run 47352432176](https://github.com/konturweld-sys/Server-Startup-Orchestrator/actions/runs/47352432176) — 139/139 Core assertions, Worker build with 0 warnings/errors, and smoke-test passed.
- [ ] Review target-host configuration and service identity before any ObserveOnly deployment.

`/reset-critical` is intentionally deferred until after Stage 6 operational validation. Telegram commands never invoke SCM directly; reboot commands only update the durable one-time marker.

**Acceptance:** [CI run 47352432176](https://github.com/konturweld-sys/Server-Startup-Orchestrator/actions/runs/47352432176) passed Core and Worker checks, including generation-conflict, indeterminate boot baseline, stale-message, authorization, HTML-encoding, active-marker cancellation, and no-network listener smoke tests. No production deployment is included.

## Stage 6 — Operational validation

- [ ] Confirm and provision the final least-privilege Windows service identity; protect DPAPI token material for that identity.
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
