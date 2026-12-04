# Monitored Component Registry

**Status:** Initial inventory and proposed probe/action registry. Dependency edges marked unverified are deliberately not enabled as required dependencies. All production actions remain globally disabled by default.

## 1. Registry rules

- Every monitored component has a stable ID used in configuration, state persistence, logs, and notifications.
- Service names and process names are identifiers, not proof of application readiness.
- Each component has one or more readiness probes. A required probe failure means the component is not Ready.
- A probe may return Ready, NotReady, or Unknown. Timeout, access denied, missing executable, and malformed response must not be converted into Ready.
- Required dependencies block a start action. Unknown dependency relationships are not guessed.
- `ObserveOnly` is the default until the readiness probe and operational action are reviewed.
- `StartIfStopped` is the only proposed automated service-control action. It is still blocked by global `DryRun` and `ActionsEnabled` gates until deployment and recovery are separately authorized.
- No component receives an automatic restart policy in this baseline.
- The controller must not directly launch or terminate processes managed by SQL Server, RabbitMQ, the 1C agent, or the 1C cluster.

## 2. Component registry loading

`ComponentRegistryLoader` reads every `[Component.<id>]` section from the parsed INI document. It rejects unknown component keys, missing required fields, invalid component IDs, malformed or duplicate dependency/probe lists, unsupported enum values, and incompatible action policies. `StartIfStopped` is accepted only for `WindowsService`; managed processes and application endpoints remain observation-only.

The loader validates probe-specific fields when a probe identifier has an explicit contract: `http-health` requires an absolute HTTP(S) `HttpUrl` and defaults the expected status to 200; `sql-query` requires `SqlServer` and `SqlDatabase`; `sql-dynamic-port` requires `SqlServer` and `SqlInstance`. Explicit `TcpHost` and `TcpPort` values must be supplied together. A component with `Kind=ApplicationEndpoint` must provide either a valid `HttpUrl` or a complete `TcpHost`/`TcpPort` pair. Other probe IDs remain logical identifiers and are not treated as executable commands.

The complete required/optional dependency graph is validated before a registry is returned. The loader returns no usable component list or startup order when any validation error exists. The returned order is deterministic and prerequisite-first.

## 3. Component inventory

| ID | Component / SCM service | Kind | Readiness probes | Required dependencies | Proposed action |
|---|---|---|---|---|---|
| `sql-default` | SQL Server default instance / `MSSQLSERVER` | WindowsService | SCM Running; SQL connection and `SELECT 1` via TCP 1433 | None | ObserveOnly |
| `sql-express` | SQL Server Express / `MSSQL$SQLEXPRESS` | WindowsService | SCM Running; discover configured dynamic TCP port; SQL connection and `SELECT 1` | None | ObserveOnly |
| `rabbitmq` | RabbitMQ / `RabbitMQ` | WindowsService | SCM Running; `rabbitmq-diagnostics -q check_running` | None confirmed | ObserveOnly |
| `onec-agent` | 1C Server Agent / `1C_PDM_8.3.12_Server_Agent` | WindowsService | SCM Running; TCP 1540; vendor-supported agent probe to be evaluated | SQL dependencies unknown | ObserveOnly |
| `onec-cluster-manager` | 1C cluster manager / `rmngr.exe` | ManagedProcess | Process observation; TCP 1541 | `onec-agent` (confirmed operational relationship) | ObserveOnly; never launch process directly |
| `onec-ras` | Existing 1C RAS / `1C_RAS_8.3.12.1529` | WindowsService | SCM Running; TCP 1545 | `onec-agent` (verify whether strict startup prerequisite) | ObserveOnly |
| `onec-worker` | 1C worker / `rphost.exe` | ManagedProcess | Process observation; discover listener in TCP 1560–1591 and correlate with process | `onec-cluster-manager` (managed by cluster) | ObserveOnly; never launch process directly |
| `pdm-archive` | SOLIDWORKS PDM Archive Server / `ArchiveServerService` | WindowsService | SCM Running; TCP 3030; vendor-supported functional probe TBD | SQL dependency unknown | ObserveOnly |
| `pdm-database` | SOLIDWORKS PDM Database Server / `ConisioDbServer` | WindowsService | SCM Running; process observation; vendor-supported functional probe TBD | SQL dependency unknown | ObserveOnly |
| `manage-email` | SOLIDWORKS Manage Email Server / `EmailServerService` | WindowsService | SCM Running; process observation; vendor-supported functional probe TBD | Dependencies unknown | ObserveOnly |
| `gitea` | Gitea / `gitea` | WindowsService | SCM Running; HTTP `/api/healthz` on 127.0.0.1:3000; SQL readiness through application health where possible | `sql-default` (confirmed configured DB endpoint) | ObserveOnly |

## 3. Dependency graph

Only the following edges are currently supported by observed configuration or established process ownership:

| Prerequisite | Dependent | Classification | Evidence / qualification |
|---|---|---|---|
| `sql-default` | `gitea` | Required | Gitea is configured for MSSQL at 127.0.0.1:1433 |
| `onec-agent` | `onec-cluster-manager` | Required | Cluster manager is part of the 1C server cluster controlled by the agent |
| `onec-agent` | `onec-ras` | Provisional | RAS is an existing separate service; operational relationship is known, but strict SCM startup gating should be confirmed |
| `onec-cluster-manager` | `onec-worker` | Required / managed | Worker process belongs to the 1C cluster and must not be launched independently |

The `onec-ras` edge is provisional and must not be enforced as a hard startup gate until verified. The worker edge is a monitoring/ownership relationship, not permission to start a worker process.

The following relationships remain unknown and must not be configured as required dependencies yet:

- SQL Server instance(s) used by the 1C agent and databases.
- SQL Server instance(s) used by PDM Archive Server and PDM Database Server.
- SQL Server or other prerequisites used by SOLIDWORKS Manage Email Server.
- Any dependency of RabbitMQ on another monitored component.

SQL Express is currently an independent root in the graph. Its observed dynamic port (50414 at the time of inspection) must not be hardcoded; discover the active configured/listening port at runtime.

## 4. Probe contracts and implementation notes

### SQL Server instances

- First observe SCM state.
- Resolve the endpoint from configuration/registry at runtime; never hardcode the Express dynamic port.
- Confirm a SQL protocol connection and execute a minimal read-only query such as `SELECT 1`. This proves engine/query availability only.
- Use a least-privilege identity and bounded timeout.
- Do not require `sysadmin` rights for a health probe.
- For a configured target database, separately verify sys.databases.state_desc=ONLINE. A SELECT 1 against master does not prove that the target database has completed recovery. Named-instance dynamic-port discovery through SQL Browser/UDP 1434 is a candidate mechanism only; verify SQL Browser service state, UDP reachability, and SqlClient behavior before relying on it.

### RabbitMQ

- Observe SCM state, then execute the documented local diagnostic `rabbitmq-diagnostics -q check_running` with a strict 10-second timeout.
- Resolve executable path safely; do not invoke arbitrary command text supplied by the INI.
- Do not restart RabbitMQ or alter its service account/configuration.

### 1C

- Preserve platform version **8.3.12.1529**.
- Agent readiness: service state plus TCP 1540 is the current baseline; assess whether an official management/cluster probe provides stronger readiness.
- Cluster manager: observe `rmngr.exe` and TCP 1541; do not treat it as an independently controllable Windows service unless actual SCM inventory proves otherwise.
- RAS: monitor the already installed `1C_RAS_8.3.12.1529` service and TCP 1545. Never create a duplicate RAS service.
- Worker: correlate `rphost.exe` with a listening port in 1560–1591. A port-only check is insufficient if the process cannot be correlated.
- Do not start or terminate `rmngr.exe` or `rphost.exe` directly.

### SOLIDWORKS PDM / Manage

- Archive Server currently has a known TCP listener on 3030.
- No listener was observed for `ConisioDbServer` or `EmailServerService`; do not invent a port or classify this alone as a failure.
- A ServiceOnlyStable probe may confirm only that SCM remains Running for a configured interval; it does not establish application-level health. Process existence is also limited evidence. A vendor-supported health or functional check must be identified before application readiness can be called fully verified.
- Existing SCM recovery settings must be preserved. In particular, do not replace the unusual `EmailServerService` recovery action or add recovery actions to Archive/Database Server without explicit authorization.

### Gitea

- Probe local HTTP `http://127.0.0.1:3000/api/healthz` and require HTTP 200.
- Confirm whether this endpoint fully represents application readiness and whether it reports database connectivity.
- The configured SQL dependency is the default SQL instance at 127.0.0.1:1433.
- Existing Gitea SCM recovery actions (three restart actions at 60-second intervals) must be preserved and must not be duplicated by the Orchestrator.

## 5. Action policy proposal

For the first production-capable version:

1. Default every component to `ObserveOnly`.
2. Consider `StartIfStopped` only for components with a validated service identity, readiness probe, dependency definition, and explicit operator-approved action policy.
3. Do not automatically restart a Running-but-Degraded component.
4. Do not start managed processes (`rmngr.exe`, `rphost.exe`) directly.
5. Do not change SCM startup type, service account, recovery actions, dependencies, binary path, or registry configuration.
6. Keep global `DryRun=true` and `ActionsEnabled=false` until an explicit deployment/recovery approval is recorded.

## 6. Verification work remaining

- Confirm SQL dependencies for 1C, PDM, and Manage from their actual configuration, without changing it.
- Identify a safe SQL readiness credential strategy for the controller service identity.
- Determine whether RabbitMQ's local diagnostic command is available to the eventual least-privileged service identity.
- Identify a supported functional readiness probe for `ConisioDbServer` and `EmailServerService`.
- Verify whether RAS must wait for the agent at startup or can reconnect independently.
- Confirm Gitea health endpoint semantics for its installed version.
- Validate the 1C worker process/port correlation approach.
- Review each component's `StartIfStopped` eligibility only after the above evidence is collected.
