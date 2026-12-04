# Architecture

**Status:** Core control-loop and notification primitives are implemented on platform-neutral `net10.0`; Windows Worker Service adapters and production integration remain pending.

## 1. Proposed technology boundary

Implement as a dedicated Windows Service with independent components:

1. **Configuration** — parse and validate the INI file; reject invalid or unsafe values at startup.
2. **Service Monitor** — read Windows service state and process information without modifying service configuration.
3. **Readiness Probes** — perform bounded TCP, SQL, RabbitMQ, HTTP, process, and later vendor-specific checks under the uniform contract in `docs/PROBE-CONTRACTS.md`.
4. **Load Sampler** — collect bounded CPU/disk observations as nullable, timestamped metrics; load is used only for start scheduling and never substitutes for application readiness.
5. **Dependency Manager** — evaluate a directed dependency graph and determine which components may start or recover.
6. **Recovery Manager** — perform bounded start/recovery actions and enforce retry/cooldown policy.
7. **Notification Dispatcher** — send Telegram messages asynchronously with bounded timeouts and a durable retry queue.
8. **Event Logger** — write Windows Event Log and structured rolling file logs.
9. **Maintenance Gate** — suppress automated recovery while an administrator has intentionally paused orchestration.

## 2. Technology baseline

The application target is a .NET 10 LTS Worker Service using a Windows-specific target framework (`net10.0-windows`) and Windows Service hosting integration through `Microsoft.Extensions.Hosting.WindowsServices`. Candidate implementation packages are `System.ServiceProcess.ServiceController` for SCM operations, `System.Diagnostics.PerformanceCounter` for host metrics, `Telegram.Bot` for Telegram delivery, and `Microsoft.Data.SqlClient` for optional SQL readiness probes. Package versions will be selected and pinned when the development workstation SDK is verified; this design does not imply that any package has already been installed.

The INI parser must implement the strict rules in `docs/INI-CONFIGURATION.md`. A small custom parser is acceptable only if it has complete tests for encoding, duplicate detection, strict keys, quoting/escaping, comments, numeric culture, and atomic reload. A third-party parser may be used only if it can meet the same contract. The parser should not be selected based on a target line count.

## 3. Control loop

The service should use one coordinated scheduler rather than spawning overlapping independent loops.

For each cycle:
1. load the validated in-memory configuration (reload only through a controlled, validated operation);
2. inspect maintenance/pause state;
3. evaluate root dependencies;
4. schedule due read-only observations and collect bounded probe results;
5. reject stale results for readiness and action decisions;
6. aggregate required probe results for each component;
7. evaluate the dependency graph;
8. build eligible actions from the dependency graph and safety gates;
9. execute bounded actions without blocking unrelated components;
10. dispatch pending notifications;
11. persist retry/cooldown state and emit diagnostic records.

A component action must be serialized per component. Repeated cycles must not launch concurrent starts/recovery attempts for the same service. Repeated cycles must also not create overlapping copies of the same probe for the same component.

## 4. Load-aware startup scheduling

The load-sampling and start-gating contract is defined in `docs/LOAD-AWARE-STARTUP.md`. The initial proposed stabilization delay is 30 seconds; proposed load sampling is once per second over a 10-second consecutive window, with a 180-second per-candidate maximum wait. CPU 45% and disk queue 2.0 are provisional, configurable thresholds requiring dry-run validation on the target host.

Load is a separate dimension from SCM/process state and application readiness. Unknown metrics are nullable/Unknown, never zero. A high or unknown load condition defers the current start candidate; expiry of the maximum wait does not force a start. Independent components continue to be monitored and scheduled. The first implementation uses one coordinated scheduler and a single global start slot; parallel starts are not assumed safe.

## 5. Dependency graph

Represent dependencies explicitly as data, not as hard-coded nested conditionals. A dependent component is eligible only when all required dependencies are Ready. Optional dependencies must be distinguishable from required dependencies.

Do not infer an application dependency solely because two services happen to be installed on the same host. Dependency edges require evidence from configuration, vendor documentation, or a user-approved operational decision.

## 6. Readiness probe contract

The normative probe model is defined in `docs/PROBE-CONTRACTS.md`.

Every probe produces one immutable result containing a stable probe and component ID, status, UTC observation timestamp, monotonic duration, normalized failure kind, retryability, safe summary, and optional sanitized evidence.

The only result statuses are:
- `Ready` — the defined success condition was positively observed.
- `NotReady` — the probe completed and positively observed that its condition is false.
- `Unknown` — the probe could not establish either outcome, for example because of timeout, access denial, missing executable, invalid response, or an internal probe error.

A required-probe set is Ready only when all required probes are Ready. A required NotReady result makes the aggregate NotReady; otherwise any missing, stale, or Unknown required result makes it Unknown. Informational probes do not affect aggregate readiness.

Each probe has a hard deadline and cancellation boundary. Probe timeout, service-start timeout, and application-readiness timeout are separate timers. Stale Ready results cannot authorize actions. A failed or Unknown probe is never itself permission to start, restart, or stop a service.

Probes are read-only. Probe definitions are code-controlled identifiers; the INI file must not supply arbitrary executable paths or command strings.

## 7. Recovery state machine and persistence

The authoritative component states are defined in `docs/STATE-MACHINE.md`. Readiness uses exactly `Ready`, `NotReady`, and `Unknown`; SCM/process state remains a separate observation dimension.

Recovery attempt counts and action intents must survive controller restarts. Core defines a versioned immutable `RecoveryStateSnapshot`, invariant validation, pure transitions, a compare-and-swap `IRecoveryStateStore` contract, and `RecoveryActionReconciler`.

Before invoking SCM, persist a `Prepared` intent. Only after SCM confirms the request was issued, persist `Issued` and increment the attempt count. On restart, never replay a pending action blindly. A Prepared intent with a stopped service is ambiguous and requires manual review; an Issued intent is reconciled against fresh SCM/readiness observations. The detailed protocol is in `docs/RECOVERY-STATE-PERSISTENCE.md`.

The durable Windows file-store adapter, atomic replacement, ACLs, and service-control integration remain host implementation tasks. A missing, corrupt, or unsupported snapshot must never be silently replaced with empty state to enable actions.

## 8. Telegram delivery

Telegram integration is independent of monitored applications. It must not rely on the PDM Telegram bot or 1C services.

The notification dispatcher should:
- read the encrypted token from the INI file;
- decrypt it only in memory under the configured service identity;
- use HTTPS and bounded request timeouts;
- queue failed messages for retry;
- avoid duplicate notifications for the same continuing incident;
- never block the recovery scheduler;
- redact the token from exceptions and diagnostics.

Any future durable queue must contain message content and incident identifiers only, never the bot token.

## 9. DPAPI and service identity

Do not choose DPAPI CurrentUser or LocalMachine scope until the service identity is chosen. CurrentUser binds decryption to the service account profile; LocalMachine permits any sufficiently privileged local process to decrypt if it can access the ciphertext. The final design must use restrictive file ACLs as well as DPAPI.

A separate provisioning workflow should encrypt the token for the intended runtime identity or machine scope. Plaintext must not be persisted by the provisioning tool.

## 10. Logging and event order

For critical incidents, attempt Telegram delivery first, then write Windows Event Log and file log. The dispatcher must have a strict time budget. If Telegram cannot be reached within that budget, local logging proceeds and the notification remains queued for retry.

Logs should use structured fields and include incident ID, component, state transition, attempt number, action, duration, and outcome. Do not include credentials, full connection strings, or secret-bearing configuration.

## 11. Safety and permissions

Use the least-privileged service identity that can:
- query required service states and process details;
- start only the explicitly configured target services;
- read required application configuration without exposing secrets;
- write to the designated log/state directories;
- access the Telegram API over HTTPS.

Do not grant broad local administrator rights by default. If Windows service start permissions require elevation, document the exact service-specific permissions instead of silently running as LocalSystem.
