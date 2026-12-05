# Core Implementation Baseline

**Status:** Core and Windows Worker implementation through Stage 5.5 is complete. The Core assertion runner passes **140/140** locally on Windows with SDK `10.0.100`, and in GitHub Actions on `ubuntu-latest` and `windows-latest` using the `10.0.x` SDK selector. The Windows job also builds Worker and passes `--smoke-test`. PR #3 adds LF/CRLF regression coverage and the full Windows Core assertion run. Stage 6.1 read-only target inventory is complete; Phase 6.2 ObserveOnly deployment remains pending configuration preparation and separate authorization. No production deployment has occurred.

## 1. Project boundaries

- `src/ServerStartupOrchestrator.Core` targets platform-neutral `net10.0`. It contains domain types, readiness contracts, deterministic scheduling, watchdog runtime, maintenance and dry-run/action gates, persistence/reconciliation, and notification dispatch.
- `src/ServerStartupOrchestrator.Worker` targets `net10.0-windows`; it owns Windows Service Control Manager integration, performance counters, Event Log boot evidence, Windows Service lifetime, Windows probes, NTFS ACL enforcement, DPAPI token unprotection, durable filesystem Outbox, Event Log notification sink, Telegram sender/listener, and runtime composition.
- Probe implementations remain read-only. Service-control operations belong to a separate action interface and are gated by configuration, maintenance, dependency state, load gate, and explicit authorization.
- Do not add machine-specific service names, ports, process names, connection strings, or dependencies to the Core assembly.

## 2. Core domain and configuration

The Core baseline includes:
- Management policies `ObserveOnly` and `StartIfStopped`; readiness outcomes `Unknown`, `NotReady`, and `Ready`.
- Orchestration states, service-state mapping, nullable load snapshots, immutable probe results, and deterministic state projection.
- Dependency graph validation, prerequisite-first ordering, required/optional cycle detection, and independent-branch scheduling.
- Recovery-attempt accounting, cooldown, duplicate-action suppression, Critical latching, durable snapshots, and fail-closed handling of inconsistent state.
- Strict INI parsing and typed semantic validation, component registry loading, and probe-specific endpoint validation.
- Versioned recovery snapshots, Prepared/Issued intents, immutable transitions, v1-to-v2 migration, generation compare-and-swap, atomic JSON persistence, boot reconciliation, and startup reconciliation pipeline.
- Unified watchdog runtime with bounded observation concurrency, fixed-rate cadence, graceful cancellation, retry reconciliation, and dry-run/action gating.
- Bounded notification channels, incident-aware deduplication, and isolated delivery retries.

## 3. Load-window and probe rules

The host adapter collects time-separated samples and resets its consecutive-good window after any bad sample. The load-window evaluator permits a start only when the required window is known, fresh, strictly time-ordered, and within both thresholds.

The first PerformanceCounter read is a warm-up where required by the API and must not be interpreted as zero load. Missing counters, invalid values, exceptions, and stale samples map to Unknown. Timeout or Unknown defers a start; it never forces one.

A Ready probe result proves only the condition explicitly named by that probe. Process existence and SCM Running are not substitutes for application-level health.

## 4. Windows Worker implementation

Worker provides:
- Read-only SCM observation and an explicitly gated, allowlisted Start executor that does not change service StartMode.
- Boot identity/time evidence cross-checked against Windows Event Log; missing or contradictory evidence is unreliable.
- Read-only CPU/disk load sampling with warm-up, bounded history, and Unknown fallback.
- Bounded SQL, process, process-owned TCP port correlation, static TCP, HTTP, and ServiceRunningOnly probes.
- Restrictive NTFS ACL enforcement for state, Outbox, logs, and secret-bearing configuration.
- Durable filesystem Outbox, Critical-priority handling, corruption quarantine, secret redaction, Windows Event Log sink, and Telegram.Bot sender with Retry-After/exponential backoff.
- DPAPI CurrentUser protection for the Telegram token.
- Optional interactive Telegram Long Polling with authorization, rate limiting, immutable status snapshots, and HTML-safe responses.

The Telegram command gateway supports `/status`, `/incident`, `/help`, `/plan-reboot`, and `/cancel-reboot`. Reboot commands only update the durable one-time marker; they do not call SCM or reboot Windows. Interactive mode is disabled by default. `/reset-critical` remains deferred.

## 5. SQL probe safeguards

- Build SQL connections from validated INI settings; do not accept executable commands.
- Protect any credential-bearing INI with restrictive ACLs and never emit connection strings in logs or diagnostics.
- Windows Integrated Security uses the Orchestrator service identity.
- Verify named-instance discovery on the target server; do not assume SQL Browser/UDP 1434 is available.
- SELECT 1 verifies query execution in the connected database context. Check the configured application database state separately when required.
- Authentication/authorization or metadata visibility problems are Unknown, not proof that SQL itself is NotReady.

## 6. Current implementation files

Core implementation is organized under:
- `Domain/` — readiness, orchestration state, dependencies, recovery policies, and transitions.
- `Configuration/` — INI parser/loader, typed configuration, component registry, and validation.
- `Persistence/` — snapshots, validators, intents, transitions, state store, coordinator, boot reconciliation, and startup pipeline.
- `Runtime/` — watchdog runtime loop, clock, and OS boot snapshot boundary.
- `Notifications/` — event contracts, deduplication, bounded dispatch, and sink abstractions.

Worker implementation is organized under:
- Windows service/SCM and boot identity adapters.
- Windows performance counter and readiness probe adapters.
- Durable Outbox, redaction, Windows Event Log, and Telegram delivery/command gateway.
- Runtime composition, service lifetime, and ACL enforcement.

The dependency validator treats required and optional edges as one directed graph for cycle detection. Required/optional classification remains available to orchestration logic; a topological order is returned only when the entire graph passes validation.

INI syntax parsing, typed semantic validation, and component-section registry loading are implemented. File watching, last-known-good snapshot replacement, and atomic configuration reload remain host responsibilities unless separately implemented.

Recovery state schema v2, intent lifecycle, invariant validation, immutable transitions, typed load outcomes, migration, compare-and-swap, boot reconciliation, restart classification, and platform-neutral atomic JSON storage are implemented. Final service identity provisioning, deployment backup/retention policy, and target-server verification remain operational tasks.

## 7. Core and Worker verification

- Core assertion runner: **140/140** passed locally on Windows using SDK `10.0.100`.
- GitHub Actions: Core assertions pass on `ubuntu-latest` and `windows-latest` using `dotnet-version: 10.0.x`.
- Windows CI additionally builds `ServerStartupOrchestrator.Worker` and runs `--smoke-test`.
- PR #3 adds a regression assertion proving LF and CRLF versions of the valid INI fixture produce equivalent parsed configurations.
- CI run [47417504389](https://github.com/konturweld-sys/Server-Startup-Orchestrator/actions/runs/47417504389) completed successfully.

The root `global.json` pins the local baseline to SDK `10.0.100` and uses `rollForward: latestFeature` so CI can resolve the newer installed .NET 10 feature band selected by `10.0.x`.

## 8. Operational boundary

Stage 6.1 read-only inventory of `WIN-VAJ2LG8GNKM` is complete. Phase 6.2 remains pending final INI configuration, LocalSystem/DPAPI/ACL preparation, backup and rollback review, and separate explicit authorization. The intended initial configuration is:

- `ActionPolicy=ObserveOnly`
- `DryRun=true`
- `ActionsEnabled=false`

Phase 6.3 is a 3–5 day ObserveOnly evidence period after authorized installation. Phase 6.4 requires a separate review and approval before enabling individually approved recovery actions. `rphost.exe` remains ObserveOnly.

No production host changes or service installation are authorized by successful builds, tests, or CI.
