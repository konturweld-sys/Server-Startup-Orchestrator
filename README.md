# Server Startup Orchestrator

Windows service for ordered startup, readiness monitoring, and bounded recovery of infrastructure components on `WIN-VAJ2LG8GNKM`.

## Project status

**Stage:** Stage 5.4 is implemented and CI-verified; Stage 5.5 interactive Telegram commands are in progress on `stage-5.5-telegram-commands`. GitHub Actions run [47338911369](https://github.com/konturweld-sys/Server-Startup-Orchestrator/actions/runs/47338911369) passed Core assertions and Windows Worker build/smoke tests for Stage 5.4. Stage 5.5 adds immutable in-memory runtime status, a platform-neutral command router, Generation-CAS reboot-marker operations, and a Worker Long Polling adapter. Stage 5.5 CI run [47347620218](https://github.com/konturweld-sys/Server-Startup-Orchestrator/actions/runs/47347620218) passed 135/135 Core assertions, Windows Worker build with 0 warnings/0 errors, and Worker smoke-test. Stage 6 target-server ObserveOnly validation and final service-identity provisioning remain outstanding. No production deployment has occurred.

The platform-neutral Core project is located at `src/ServerStartupOrchestrator.Core`. The project repository is the authoritative place for all source code, specifications, decisions, and progress. Do not rely on chat history as the project record.

## Core implementation

- `docs/IMPLEMENTATION-CORE.md` — implementation boundaries and build gates.
- `src/ServerStartupOrchestrator.Core` — domain, readiness-probe contracts, load-window/state evaluators, dependency-graph validation, recovery-attempt accounting, typed INI validation, component registry loading, and recovery-state/restart-reconciliation contracts and an atomic JSON file store.
- `tests/ServerStartupOrchestrator.Core.Tests` — dependency-free automated Core checks (91 checks; CI passed, local workstation verification pending).
- `.github/workflows/core-ci.yml` — .NET 10 CI build and assertion runner.

## Approved operating principles

- Run the orchestrator as a dedicated, continuously running Windows service.
- Check application readiness, not only Windows service state.
- Use explicit `Ready`, `NotReady`, and `Unknown` probe outcomes; uncertainty must never be treated as success.
- Respect component dependencies and recover components independently.
- Limit recovery to three attempts, then record a critical failure and continue monitoring independent components.
- Notify the administrator through a dedicated Telegram bot first, then write to the Windows Event Log and the orchestrator's own log.
- If Telegram is unavailable, queue/retry notification delivery without blocking monitoring or recovery.
- Store settings in an INI file. Keep the Telegram bot token encrypted with Windows DPAPI; never store or log it in plaintext.
- Preserve existing service startup settings, service accounts, SCM recovery actions, ports, and application configuration.
- Do not install the orchestrator service or modify production services until explicitly authorized.

## Target environment

- Host: `WIN-VAJ2LG8GNKM` (`192.168.50.173`)
- OS: Windows Server 2025
- 1C platform: **8.3.12.1529 only**
- SQL Server 2022: default instance and SQLEXPRESS
- Gitea: HTTP on port 3000; database type `mssql`, endpoint `127.0.0.1:1433`
- RabbitMQ: 4.3.2

## Repository map

- `docs/SPECIFICATION.md` — approved functional specification and known constraints
- `docs/ARCHITECTURE.md` — proposed internal architecture and component boundaries
- `docs/STATE-MACHINE.md` — component states, transitions, and recovery accounting
- `docs/RECOVERY-STATE-PERSISTENCE.md` — durable intent protocol, atomic JSON store, and restart reconciliation
- `docs/RECOVERY-STATE-PERSISTENCE.md` — durable intent protocol, atomic store contract, and restart reconciliation
- `docs/INI-CONFIGURATION.md` — INI schema, validation rules, and safety gates
- `docs/COMPONENT-REGISTRY.md` — monitored components, probes, dependency evidence, and action policies
- `docs/PROBE-CONTRACTS.md` — uniform readiness result, timeout, cancellation, freshness, and aggregation contract
- `docs/LOAD-AWARE-STARTUP.md` — CPU/disk load sampling, stable-window gate, Unknown handling, and dependency-aware start scheduling
- `docs/BUILD-AND-DEPLOYMENT.md` — separation of development workstation and production host
- `docs/ROADMAP.md` — implementation stages and acceptance gates
- `docs/TELEGRAM-COMMANDS.md` — interactive command architecture and safety contract
- `config/ServerStartupOrchestrator.example.ini` — safe sample configuration; all actions disabled

## Safety boundary

All discovery and development work must be read-only with respect to production services until the user explicitly approves a deployment or operational change. Never put real credentials, tokens, chat IDs, or connection secrets in the repository.
