# Server Startup Orchestrator

Windows service for ordered startup, readiness monitoring, and bounded recovery of infrastructure components on `WIN-VAJ2LG8GNKM`.

## Project status

**Stage:** 1 — safe application skeleton. The platform-neutral Core domain now includes readiness and load-window evaluation, state projection, dependency-graph validation, recovery-attempt accounting, strict INI syntax parsing, typed semantic configuration validation, component registry loading, and atomic JSON recovery-state persistence/reconciliation through a durable state coordinator. A dependency-free assertion runner and .NET 10 GitHub Actions build/test workflow are committed. Windows adapters and the Worker Service host are not yet implemented. GitHub Actions built Core and passed all 91 checks using .NET SDK 10.0.404, including coordinator write-ahead/restart tests and deterministic OS restart classification. Boot baseline and one-time marker persistence remain pending. Development-workstation verification remains pending.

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
- `config/ServerStartupOrchestrator.example.ini` — safe sample configuration; all actions disabled

## Safety boundary

All discovery and development work must be read-only with respect to production services until the user explicitly approves a deployment or operational change. Never put real credentials, tokens, chat IDs, or connection secrets in the repository.
