# Server Startup Orchestrator 1.0 — Specification

**Status:** Approved design baseline. Platform-neutral Core implementation has started; production deployment and service-control activation are not authorized.

## 1. Purpose

Provide ordered startup, continuous readiness monitoring, and bounded recovery for selected infrastructure services on the Windows Server 2025 host.

## 2. Operating model

- The orchestrator runs as a separate, continuously running Windows service.
- It performs an initial startup reconciliation and then periodic monitoring.
- Default monitoring interval: 30 seconds.
- Initial startup scheduling uses a configurable stabilization delay (proposed default 30 seconds) and a load-aware gate; load affects scheduling only, never readiness.
- It starts only components that are stopped and whose prerequisites are ready, subject to the component action policy and global safety gates.
- A running but not-ready component is rechecked before recovery is considered.
- A component failure must not trigger a blanket restart of unrelated components.
- After three unsuccessful start attempts, transition the component to Critical, stop automatic start attempts for that incident, and continue Watchdog observations. A manually or independently restored component can return to Healthy after fresh probes.
- Readiness is determined by the uniform probe contract in `docs/PROBE-CONTRACTS.md`, not by SCM state alone.

## 3. Recovery policy

Approved baseline values:

| Setting | Value |
|---|---:|
| Monitoring interval | 30 seconds |
| Initial stabilization delay | 30 seconds (proposed) |
| Load sample interval | 1 second (proposed) |
| Consecutive load stability window | 10 seconds (proposed) |
| Maximum wait for acceptable load per candidate | 180 seconds (proposed) |
| CPU scheduling threshold | 45% (proposed; host-specific) |
| Disk queue scheduling threshold | 2.0 (proposed; device-specific) |
| TCP probe timeout | 3 seconds |
| SQL probe timeout | 5 seconds |
| RabbitMQ probe timeout | 10 seconds |
| Gitea HTTP probe timeout | 5 seconds |
| Service start timeout | 120 seconds (configurable) |
| Readiness timeout | 120 seconds (configurable, separate from service start timeout) |
| Maximum unsuccessful start attempts | 3 |
| Delay between attempts | 30 seconds |


Load thresholds and timing values are provisional scheduling defaults and must be validated through read-only observations on the target host. Unknown metrics are not zero. A high or unknown load condition defers the candidate; expiry of the maximum wait does not force a start. See `docs/LOAD-AWARE-STARTUP.md`.

The implementation must distinguish Windows service start timeout from application-readiness timeout. The 120-second value is a starting default, not a guarantee that every application will be ready within that period. Each individual probe has its own hard timeout, which is distinct from both orchestration timers.

When maximum start attempts are exhausted:
1. transition the component to Critical and suppress further automatic start attempts for the current incident;
2. attempt Telegram notification;
3. write a Windows Event Log event;
4. write a detailed entry to the orchestrator file log;
5. continue monitoring other independent components.

If a dependency is unavailable, do not start its dependent component. Recover the dependency first, then re-evaluate dependents.

The orchestrator must not continuously restart a component in a tight loop. Attempt state and Critical status must persist across controller restarts. Critical does not stop Watchdog observations and is not automatically reset by a timer.

For the initial release, `StartIfStopped` is the only proposed automated service-control action. A Running-but-Degraded service is observed and reported; it is not automatically stopped, restarted, or terminated. Every action remains blocked by global dry-run/action gates until separately authorized.

## 4. Notification and logging order

The administrator notification channel is a dedicated Telegram bot.

For a critical event, the logical order is:
1. attempt Telegram delivery;
2. write to Windows Event Log;
3. write detailed event data to the orchestrator's own log.

Telegram delivery must be bounded by a timeout and retry policy. A Telegram outage must never block service monitoring or recovery. Failed deliveries must be queued for later retry. Logging must still occur if Telegram is unavailable; this is a resilience exception to the preferred ordering, not a reason to suppress local records.

No token, password, connection secret, or decrypted configuration value may be written to either log.

## 5. Configuration

All operational settings are to be provided through an INI file at:

`C:\ProgramData\ServerStartupOrchestrator\ServerStartupOrchestrator.ini`

The configuration contract is documented in `docs/INI-CONFIGURATION.md`; the safe example is `config/ServerStartupOrchestrator.example.ini`.

Supported section families:

- `[General]` — controller enablement, dry-run and global action gates, polling, timeouts, retry limits, persistent attempt/incident state, state directory.
- `[Maintenance]` — global or selected-component maintenance pause.
- `[Telegram]` — enablement, encrypted bot token, administrator chat ID, request timeout, delivery attempts, retry interval, durable queue directory.
- `[Logging]` — Windows Event Log and file logging switches, log directory, level, and rotation limits.
- `[Component.<id>]` — component kind, SCM service/process identity, required/optional dependencies, named probes, and action policy.

Configuration validation must be strict and fail closed. Unknown keys, duplicate keys/sections, unknown component IDs, invalid dependency references, graph cycles, invalid values, and unsupported action policies must prevent automated actions. A malformed reload must never partially replace the last known-good configuration.

Global safety defaults are `DryRun=true` and `ActionsEnabled=false`. A component's action policy cannot override either gate. All components in the committed sample configuration use `ObserveOnly`.

The bot token is stored encrypted using Windows DPAPI. The repository and INI template must contain only an empty placeholder, never a real token or usable ciphertext.

The DPAPI protection scope, service identity, and secure token-provisioning workflow must be finalized before implementing credential handling. The service must not depend on a plaintext token in command-line arguments, environment variables, logs, or files.

## 6. Protected production configuration

Without explicit user authorization, the orchestrator must not:
- change service startup types;
- modify Windows Service Control Manager recovery actions;
- change service logon accounts;
- change ports or application configuration;
- install, remove, or reconfigure production services;
- stop or restart healthy services;
- stop, restart, or terminate Running-but-Degraded services under the initial policy;
- create a second RAS service or startup mechanism;
- change the installed 1C platform from 8.3.12.1529.

A maintenance/pause mode must be available so that intentional administrator maintenance is not interpreted as an unexpected failure.

## 7. Monitored components and known probes

| Component | Known readiness evidence | Dependency status |
|---|---|---|
| SQL Server `MSSQLSERVER` | Successful SQL query; TCP 1433 | Root dependency |
| SQL Server `SQLEXPRESS` | Successful SQL query; dynamic TCP port read from SQL registry configuration | Independent root |
| RabbitMQ | `rabbitmq-diagnostics -q check_running` | No application dependency confirmed |
| 1C agent | Service and TCP 1540 | Exact SQL dependency to confirm |
| 1C cluster manager | `rmngr.exe` and TCP 1541 | Owned/managed by 1C agent |
| 1C RAS | Existing service `1C_RAS_8.3.12.1529` and TCP 1545 | Operational relationship with agent; strict startup gating to confirm |
| 1C worker | `rphost.exe` and a listening port in 1560–1591 | Managed by cluster manager |
| SOLIDWORKS PDM Archive Server | `ArchiveServerService`, process, TCP 3030 | SQL dependency to confirm |
| SOLIDWORKS PDM Database Server | `ConisioDbServer` and process | SQL dependency to confirm; no listener was observed |
| SOLIDWORKS Manage Email Server | `EmailServerService` and process | Dependencies and application probe to confirm |
| Gitea | HTTP `/api/healthz` returns 200; TCP 3000 | `MSSQLSERVER` at `127.0.0.1:1433` |

Each probe must return `Ready`, `NotReady`, or `Unknown` according to `docs/PROBE-CONTRACTS.md`. A timeout, access denial, missing diagnostic executable, or invalid response is not Ready and must not be silently interpreted as a definitive application failure. Required probes are aggregated; all required probes must be Ready for aggregate readiness to be Ready. Stale results cannot authorize actions.

The detailed IDs, probe contracts, dependency evidence, and proposed action policies are maintained in `docs/COMPONENT-REGISTRY.md`. Load sampling and load-gated startup scheduling are defined in `docs/LOAD-AWARE-STARTUP.md`. The uniform result, timeout, cancellation, freshness, aggregation, and acceptance contracts are maintained in `docs/PROBE-CONTRACTS.md`.

Service state and process existence alone are not sufficient application-readiness checks where a reliable application-level probe is available. Managed processes must not be launched or terminated directly by the controller.

## 8. Verified environment facts

- Host: `WIN-VAJ2LG8GNKM`, Windows Server 2025.
- SQL Server 2022 default instance listens on TCP 1433; query via `sqlcmd -S localhost -E` succeeded.
- SQL Server 2022 Express listens on a dynamic port currently observed as 50414; query via `sqlcmd -S localhost\\SQLEXPRESS -E` succeeded. The port must be discovered dynamically.
- RabbitMQ 4.3.2 passed `rabbitmq-diagnostics -q ping` and `check_running`.
- 1C platform path is `C:\Program Files\1cv8\8.3.12.1529\bin\`; agent port 1540, cluster manager port 1541, RAS port 1545, worker range 1560–1591.
- RAS is already a separate automatic Windows service. Reuse and monitor it; do not create another mechanism.
- Archive Server listens on TCP 3030.
- Gitea listens on TCP 3000 and its `/api/healthz` endpoint returned HTTP 200.
- Gitea database type is `mssql`, configured endpoint `127.0.0.1:1433`.
- Recent seven-day Windows event checks found no matching Service Control Manager or application error events for the inspected PDM/Manage services.
- Existing Gitea SCM recovery policy has three restart actions at 60-second intervals. Preserve it.
- Existing EmailServerService recovery configuration is unusual (runs `SC START EmailServerService` after 60 seconds). Preserve it and do not overwrite it.
- ArchiveServerService and ConisioDbServer currently have no configured SCM failure actions. Do not change this without separate authorization.

## 9. Outstanding design/verification items

Before production implementation, resolve:
- exact SQL dependencies of each 1C/PDM/Manage component;
- a meaningful application-level readiness test for ConisioDbServer and EmailServerService;
- Gitea health endpoint semantics and SQL connection behavior under the eventual service identity;
- worker-port/process correlation for 1C;
- whether RAS must wait for the agent at startup or reconnects independently;
- RabbitMQ diagnostic command availability under the least-privileged service identity;
- service identity and DPAPI scope;
- token provisioning and chat-ID validation workflow;
- final per-component action authorization.
