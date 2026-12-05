# Implementation Roadmap

**Current status:** Stages 1–5.5 are implemented and CI-verified. PR #1 (`e98d49d`), PR #2 (`ab3c238`), PR #3 (merge commit `dd5d9de`), PR #4 (merge commit `a2dfdebb0f07a7751a15a2b892c4a23d5f3a7316`), and PR #5 (merge commit `037605e48f79e39bdab1bbb2e256fb2efc39c131`) are incorporated into `main`. Core assertions: **140/140**. GitHub Actions runs the Core assertions on Ubuntu and Windows; Windows also builds the Worker and runs `--smoke-test`. Stage 6.1 inventory is complete. Phase 6.2 preparation is merged; package validation and production deployment remain separate gates.

## Stage 0 — Repository and design baseline

- [x] Create repository baseline and record approved operating principles.
- [x] Record known server facts and outstanding verification items.
- [x] Define component state model, recovery-attempt semantics, strict INI contract, and fail-closed validation.
- [x] Create a safe sample INI with dry-run enabled and all service-control actions disabled.
- [x] Inventory monitored components, known probes, and evidence-backed dependency edges.
- [x] Define readiness probe semantics, timeout/cancellation, aggregation, freshness, and security boundaries.
- [x] Define load-aware startup scheduling, nullable host metrics, stable-window gating, and safe deferral.
- [x] Separate development workstation requirements from production runtime/deployment requirements.
- [x] Verify workstation .NET 10 SDK baseline and add `global.json`.
- [x] Select self-contained `win-x64` publication for the initial deployment package; package validation remains a Phase 6.2 preparation gate.

## Stage 1 — Safe application skeleton

- [x] Create platform-neutral Core and Worker solution structure; Worker targets `net10.0-windows`.
- [x] Implement domain, readiness, load-window, state, dependency graph, recovery accounting, INI validation, and component registry.
- [x] Enforce DryRun and ActionsEnabled gates before Core can issue SCM commands.
- [x] Implement maintenance/pause control and deterministic state transitions.
- [x] Add dependency-free Core assertions and CI workflow.
- [ ] Add/extend structured logging abstractions where required by deployment review.

**Acceptance:** Core builds and all assertions pass on Windows and Linux; no production service is modified.

## Stages 2–4 — Monitoring, configuration, and recovery engine

- [x] Implement read-only observation and bounded readiness probe contracts/adapters.
- [x] Implement load-aware, dependency-first scheduling and independent branch progress.
- [x] Implement strict configuration/registry validation and fail-closed behavior.
- [x] Implement durable recovery snapshots, Prepared/Issued intent lifecycle, atomic JSON storage, generation checks, and boot reconciliation.
- [x] Implement watchdog runtime, retry/cooldown accounting, Critical latching, and isolated notification dispatch.
- [x] Verify Core acceptance suite; latest count is 140/140.

## Stage 5 — Windows Worker Service and infrastructure adapters

- [x] **PR #1 — Core/Worker foundation:** `e98d49d`.
- [x] **PR #2 — Worker infrastructure and runtime integration:** `ab3c238`.
- [x] Add Windows Service host, read-only SCM observation, explicitly gated Start executor, boot evidence, and load sampling.
- [x] Add SQL/process/TCP/HTTP/service readiness adapters and bounded timeouts.
- [x] Add filesystem Outbox, retry/backoff, quarantine, redaction, Windows Event Log, and Telegram delivery.
- [x] Add DPAPI-protected Telegram token handling using CurrentUser scope.
- [x] Add Worker runtime composition and `--smoke-test`.

**Acceptance:** Windows CI builds Worker and passes smoke tests; Linux Core CI remains platform-neutral. Production deployment is not implied by CI success.

## Stage 5.5 — Interactive Telegram command gateway

- [x] Publish immutable runtime status snapshots; command reads do not invoke probes.
- [x] Enforce chat/user authorization, rate limiting, stale-message rejection, and HTML-safe formatting.
- [x] Implement `/status`, `/incident`, `/plan-reboot`, `/cancel-reboot`, and `/help`.
- [x] Persist planned-reboot markers through generation-checked recovery-state storage.
- [x] Keep interactive mode opt-in and disabled by default; no command invokes SCM or reboots Windows.
- [x] Keep Telegram token protected with DPAPI CurrentUser scope.
- [x] Pass Core assertions and Worker smoke tests.

## Cross-platform test stabilization — PR #3

- [x] Normalize INI fixture line endings so LF and CRLF parse identically.
- [x] Add an explicit Windows CRLF regression assertion.
- [x] Run the full Core assertion runner on both `ubuntu-latest` and `windows-latest`.
- [x] Verify local Windows build and **140/140** Core assertions with SDK `10.0.100`.
- [x] Verify GitHub Actions with `10.0.x`; Windows additionally builds Worker and runs `--smoke-test`.
- [x] Merge PR #3: `dd5d9de638ae331a5081f843ac0bf6dbb3a70bb5`.

CI run: [47417504389](https://github.com/konturweld-sys/Server-Startup-Orchestrator/actions/runs/47417504389).

## SDK baseline and status synchronization — PR #4

- [x] Add root `global.json` with SDK `10.0.100` and `rollForward=latestFeature`.
- [x] Synchronize README, roadmap, and Core implementation/test status with the Stage 5.5 and 140-assertion baseline.
- [x] Verify CI on Ubuntu and Windows with the `10.0.x` SDK selector.
- [x] Merge PR #4 as `a2dfdebb0f07a7751a15a2b892c4a23d5f3a7316`.

## Stage 6 — Operational validation

### Phase 6.1 — Read-only target inventory

- [x] Complete read-only inventory of `WIN-VAJ2LG8GNKM`.
- [x] Verify Windows performance counter availability and baseline sampling.
- [x] Verify LocalSystem SQL connectivity and read-only query execution against both SQL instances.
- [x] Confirm RabbitMQ AMQP listener on TCP 5672.
- [x] Inventory 1C agent, cluster manager, worker and RAS process/service topology; preserve platform version 8.3.12.1529.
- [x] Confirm SOLIDWORKS Electrical `tew_*` databases use `.\SQLEXPRESS`.
- [x] Confirm Gitea is configured for MSSQL.
- [x] Record inventory and verify deployment backup integrity.

**Status:** complete. Inventory was read-only; no service installation or service-control action was performed. `SQLAgent$SQLEXPRESS` is disabled and excluded from the monitored component map.

### Approved Phase 6.2 observation set

The target-specific template contains the following 15 components:

| Component ID | Service / process |
|---|---|
| `sql-default` | `MSSQLSERVER` |
| `sql-express` | `MSSQL$SQLEXPRESS` |
| `sql-agent` | `SQLSERVERAGENT` |
| `rabbitmq` | `RabbitMQ` |
| `sw-flexnet` | `SolidWorks Flexnet Server` |
| `sw-electrical` | `ewserver` |
| `onec-agent` | `1C_PDM_8.3.12_Server_Agent` |
| `onec-ras` | `1C_RAS_8.3.12.1529` |
| `onec-cluster-manager` | `rmngr` |
| `onec-worker` | `rphost` |
| `pdm-archive` | `ArchiveServerService` |
| `pdm-database` | `ConisioDbServer` |
| `manage-data` | `DataServicesService` |
| `manage-email` | `EmailServerService` |
| `gitea` | `gitea` |

All 15 entries are configured `ActionPolicy=ObserveOnly`. The global gates are `DryRun=true` and `ActionsEnabled=false`. The Electrical component declares `RequiredDependencies=sql-express`. The template is an observation configuration, not permission to execute service-control operations.

### Phase 6.2 — Prepare and authorize ObserveOnly deployment

- [x] Review and merge PR #5 containing the 15-component target template and deployment documentation (`037605e48f79e39bdab1bbb2e256fb2efc39c131`).
- [ ] Publish the Worker locally as self-contained `win-x64`; record artifact hash and source commit.
- [ ] Run the published executable with `--smoke-test`.
- [ ] Validate the target INI locally with non-production test credentials/IDs; replace no production values during validation.
- [ ] Confirm LocalSystem service identity, DPAPI CurrentUser token provisioning, NTFS ACLs, paths, and log/Outbox permissions.
- [ ] Review installation, backup, rollback, and uninstall procedures.
- [ ] Obtain separate explicit authorization before installing the Worker service on `WIN-VAJ2LG8GNKM`.
- [ ] Install in ObserveOnly mode only after all gates above pass.

### Phase 6.3 — ObserveOnly operation and evidence review

- [ ] Run ObserveOnly for 3–5 days after authorized installation.
- [ ] Compare orchestrator observations with independent/manual checks.
- [ ] Validate Outbox delivery, Telegram/Event Log notifications, retry behavior, redaction, and restart reconciliation.
- [ ] Review false positives, Unknown outcomes, load gating, dependency blocking, and Critical incidents.
- [ ] Approve the observation report before considering recovery actions.

### Phase 6.4 — Controlled recovery enablement

- [ ] Review Phase 6.3 evidence and obtain separate explicit authorization.
- [ ] Enable recovery only for individually approved components and actions.
- [ ] Keep `rphost.exe` ObserveOnly.
- [ ] Validate each approved action with rollback and monitoring in place.
- [ ] Keep independent branches operating when another component is Critical or blocked.

**Acceptance:** no recovery action is enabled solely because CI or ObserveOnly validation passed. Each production action requires separate approval.

## Stage 7 — Production rollout (separate authorization required)

- [ ] Confirm service identity, ACLs, backups, rollback, and operational ownership.
- [ ] Obtain explicit approval for the specific rollout.
- [ ] Perform only the approved installation/configuration steps.
- [ ] Enable additional recovery actions only through the Phase 6.4 approval gate.
