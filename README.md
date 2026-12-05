# Server Startup Orchestrator

Windows service for ordered startup, readiness monitoring, and bounded recovery of infrastructure components on `WIN-VAJ2LG8GNKM`.

## Project status

**Core and Worker implementation through Stage 5.5 is complete.** The platform-neutral Core implements configuration validation, component/dependency modeling, load-aware scheduling, durable recovery state, boot reconciliation, watchdog runtime, and notification dispatch. The Windows Worker Service provides Windows-specific observation and adapters, durable Outbox delivery, DPAPI-protected Telegram credentials, Windows Event Log reporting, and an optional interactive Telegram command gateway.

**Verification status:**
- Core assertion runner: **140/140 passed** locally on Windows with .NET SDK `10.0.100`.
- GitHub Actions: **140/140 Core assertions passed** on `ubuntu-latest` and `windows-latest`; the Windows job also builds the Worker and passes `--smoke-test`. CI installs the .NET 10 SDK through `10.0.x`.
- PR #3 added LF/CRLF normalization coverage and runs the complete Core assertion runner on Windows CI. The merged main commit is `dd5d9de638ae331a5081f843ac0bf6dbb3a70bb5`.
- PR #4 was merged into `main` as `a2dfdebb0f07a7751a15a2b892c4a23d5f3a7316`; it pins the SDK baseline in `global.json` to `10.0.100` with `latestFeature` roll-forward and synchronizes implementation/roadmap status.
- PR #5 was merged into `main` as `037605e48f79e39bdab1bbb2e256fb2efc39c131`; it adds the target-specific 15-component ObserveOnly template and build/deployment procedure. This is preparation only, not a production deployment.

**Stage 6 status:** Phase 6.1 read-only inventory of `WIN-VAJ2LG8GNKM` is complete. Phase 6.2 ObserveOnly package validation and deployment are separate gates. No production service-control action has been enabled or performed.

The project repository is the authoritative place for source code, specifications, decisions, and progress. Do not rely on chat history as the project record.

## Implementation

- `src/ServerStartupOrchestrator.Core` — platform-neutral domain, configuration, scheduling, persistence, runtime, and notification contracts.
- `src/ServerStartupOrchestrator.Worker` — Windows Service host and Windows-specific adapters targeting `net10.0-windows`.
- `tests/ServerStartupOrchestrator.Core.Tests` — dependency-free Core assertion runner (140 assertions).
- `docs/IMPLEMENTATION-CORE.md` — implementation boundaries and verification baseline.
- `docs/CORE-TESTS.md` — assertion coverage and execution instructions.
- `docs/ROADMAP.md` — completed stages and operational acceptance gates.
- `.github/workflows/core-ci.yml` — Ubuntu and Windows CI; Windows also runs Worker `--smoke-test`.
- `global.json` — .NET SDK baseline `10.0.100`, with `latestFeature` roll-forward to support CI's `10.0.x` SDK.

## Worker capabilities implemented

- Read-only Windows service and component observation, bounded readiness probes, load sampling, and dependency-aware scheduling.
- Fail-closed recovery-state persistence and boot reconciliation, including atomic JSON replacement and generation checks.
- Durable filesystem Outbox, retry/backoff, quarantine, secret redaction, and Windows Event Log notifications.
- Telegram token protection through Windows DPAPI with `DataProtectionScope.CurrentUser`.
- Optional interactive commands: `/status`, `/incident`, `/plan-reboot`, `/cancel-reboot`, and `/help`. Commands are authorization-checked; reboot commands only update the durable planned-reboot marker and do not invoke SCM or reboot Windows.

## Approved operating and safety principles

- Run the orchestrator as a dedicated, continuously running Windows service.
- Check application readiness, not only Windows service state.
- Treat `Unknown` as uncertainty, never as success.
- Respect component dependencies and recover components independently.
- Limit recovery to three unsuccessful attempts, then latch a critical incident while continuing independent monitoring.
- Keep the initial deployment in `ObserveOnly`; do not enable service-control actions without separate explicit approval.
- Preserve existing service startup settings, service accounts, SCM recovery actions, ports, and application configuration.
- Do not install the orchestrator service or modify production services until explicitly authorized.

## Target environment

- Host: `WIN-VAJ2LG8GNKM` (`192.168.50.173`)
- OS: Windows Server 2025
- 1C platform: **8.3.12.1529 only**
- SQL Server 2022: default instance and SQLEXPRESS
- Gitea: HTTP on port 3000; database type `mssql`, endpoint `127.0.0.1:1433`
- RabbitMQ: 4.3.2

## Stage 6 target component map

The Phase 6.2 template records the approved observation set of 15 components. All are configured with `ActionPolicy=ObserveOnly`; global gates remain `DryRun=true` and `ActionsEnabled=false`.

| Component ID | Windows service / process |
|---|---|
| `sql-default` | `MSSQLSERVER` |
| `sql-express` | `MSSQL$SQLEXPRESS` |
| `sql-agent` | `SQLSERVERAGENT` |
| `rabbitmq` | `RabbitMQ` |
| `sw-flexnet` | `SolidWorks Flexnet Server` |
| `sw-electrical` | `ewserver` |
| `onec-agent` | `1C_PDM_8.3.12_Server_Agent` |
| `onec-ras` | `1C_RAS_8.3.12.1529` |
| `onec-cluster-manager` | `rmngr` process |
| `onec-worker` | `rphost` process |
| `pdm-archive` | `ArchiveServerService` |
| `pdm-database` | `ConisioDbServer` |
| `manage-data` | `DataServicesService` |
| `manage-email` | `EmailServerService` |
| `gitea` | `gitea` |

`SQLAgent$SQLEXPRESS` remains disabled and is excluded from the monitored component set.

## Stage 6 rollout gates

1. **Phase 6.1 — inventory:** complete; read-only checks only. Inventory confirmed both SQL Server instances and LocalSystem SQL connectivity, .NET performance counters, RabbitMQ AMQP port 5672, the 1C agent/cluster/RAS/worker process topology, SOLIDWORKS Electrical `tew_*` databases on `.\SQLEXPRESS`, and Gitea's MSSQL connection.
2. **Phase 6.2 — package validation and ObserveOnly deployment:** validate the self-contained `win-x64` artifact and target configuration locally. Production installation requires separate explicit authorization.
3. **Phase 6.3 — observation:** 3–5 days of ObserveOnly operation after authorized installation; compare reports with manual checks and validate notifications, logs, redaction, and failure handling.
4. **Phase 6.4 — controlled enablement:** review ObserveOnly evidence and obtain separate approval before enabling any per-component recovery action. `rphost.exe` remains ObserveOnly.

## Repository map

- `docs/SPECIFICATION.md` — approved functional specification and known constraints
- `docs/ARCHITECTURE.md` — internal architecture and component boundaries
- `docs/STATE-MACHINE.md` — component states, transitions, and recovery accounting
- `docs/RECOVERY-STATE-PERSISTENCE.md` — durable intent protocol, atomic JSON store, and restart reconciliation
- `docs/INI-CONFIGURATION.md` — INI schema, validation rules, and safety gates
- `docs/COMPONENT-REGISTRY.md` — monitored components, probes, dependency evidence, and action policies
- `docs/PROBE-CONTRACTS.md` — readiness result, timeout, cancellation, freshness, and aggregation contract
- `docs/LOAD-AWARE-STARTUP.md` — load sampling, stable-window gate, and dependency-aware scheduling
- `docs/BUILD-AND-DEPLOYMENT.md` — development workstation and production deployment separation
- `config/ServerStartupOrchestrator.example.ini` — safe generic sample configuration
- `config/ServerStartupOrchestrator.win-vaj2lg8gnkm.template.ini` — target-specific 15-component ObserveOnly template

## Safety boundary

All discovery and development work must be read-only with respect to production services until the user explicitly approves a deployment or operational change. Never commit real credentials, tokens, chat IDs, or connection secrets.
