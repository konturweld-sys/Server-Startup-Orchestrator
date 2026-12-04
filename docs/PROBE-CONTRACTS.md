# Readiness Probe Contract

**Status:** Proposed design contract for the read-only monitoring baseline. It does not authorize production actions or change the component registry.

## 1. Purpose and boundary

A readiness probe answers a narrow question: does the observed component currently satisfy a defined operational condition?

The controller must distinguish three independent facts:

1. **SCM state** — what Windows Service Control Manager reports for a Windows service.
2. **Process state** — whether an expected process can be observed, where applicable.
3. **Application readiness** — whether the application-specific operation represented by a probe succeeds.

SCM Running or process existence is not, by itself, proof of application readiness. Conversely, a failed application probe does not prove that the Windows service is stopped.

Probes are read-only. They must not start, stop, restart, reconfigure, or otherwise mutate the monitored component. A probe may launch a documented diagnostic client process (for example, a local diagnostic CLI) only when that command is explicitly registered in code, bounded by a timeout, and verified safe for the target. The INI file must never supply arbitrary executable paths or command text.

## 2. Probe result

Every execution returns exactly one result with the following logical fields:

| Field | Required | Meaning |
|---|---|---|
| `ProbeId` | Yes | Stable identifier from the code-defined probe catalog |
| `ComponentId` | Yes | Component being evaluated |
| `Status` | Yes | `Ready`, `NotReady`, or `Unknown` |
| `ObservedAtUtc` | Yes | UTC time at which the observation was completed |
| `Duration` | Yes | Monotonic elapsed duration |
| `FailureKind` | Conditional | Normalized reason when the result is not Ready |
| `Retryable` | Yes | Whether repeating the same probe later may reasonably change the result |
| `Summary` | Yes | Short safe diagnostic suitable for logs and status output |
| `Evidence` | Optional | Sanitized structured facts supporting the result |

Evidence may include status codes, endpoint identity, service state, process ID, or a sanitized exception category. It must not include credentials, access tokens, full connection strings, SQL parameters containing secrets, or unrestricted command output.

A result must not be reused for a different component or probe. The result is immutable after publication.

## 3. Status semantics

The readiness result enum has exactly three values: `Unknown`, `NotReady`, and `Ready`. Unknown means that the probe could not establish either success or a definitive negative result. Do not add `Failed` to readiness: a critical incident or exhausted action policy belongs to OrchestrationState, not readiness.

SCM service state is a separate observation and should preserve the full state exposed by `ServiceController`, including transitional states such as `StartPending` and `StopPending`, and `Paused` where supported. Do not collapse SCM state into the readiness enum.

### Ready

Return `Ready` only when the probe's success condition was positively observed within its deadline.

Examples:
- SQL connection succeeded and the configured minimal read-only query completed.
- HTTP health endpoint returned the explicitly accepted success status.
- RabbitMQ diagnostic reported the expected running state.
- A required TCP listener accepted a connection, when TCP reachability is the actual contract being tested.

A TCP connection proves only that something accepted a connection at that endpoint. It does not prove the full application is healthy. The probe's name and summary must state this limitation.

### NotReady

Return `NotReady` when the probe completed and positively observed that its defined condition is false.

Examples:
- SCM reports the service as Stopped when the probe is specifically a service-state probe.
- The required TCP endpoint refused the connection.
- A SQL server accepted the connection but the required query failed with a classified server/application response.
- An HTTP health endpoint returned a response that the contract defines as unhealthy.

NotReady is an observation, not permission to recover. Action eligibility is decided separately by the state machine, dependencies, maintenance gate, action policy, and global safety gates.

### Unknown

Return `Unknown` when the probe could not establish either success or a definitive negative result.

Examples:
- Probe deadline expired.
- Access denied while querying SCM, process metadata, registry, or endpoint.
- Required diagnostic executable is missing or cannot be started.
- DNS/name resolution or local IPC failed in a way that prevents a reliable conclusion.
- The response is malformed, unexpected, or unsupported.
- The probe implementation itself failed.

Unknown must never be silently converted to Ready or to a definitive application failure. It should normally cause a bounded recheck and an operational diagnostic. It must not by itself authorize a start/recovery action.

## 4. Normalized failure kinds

The implementation should use a finite enum rather than parsing human-readable messages:

- `None` — successful Ready result.
- `ServiceStopped` — SCM definitively reports Stopped.
- `ServicePending` — SCM reports StartPending, StopPending, or another transitional state.
- `EndpointRefused` — connection was actively refused.
- `EndpointUnreachable` — endpoint could not be reached.
- `ApplicationUnhealthy` — application returned a documented unhealthy result.
- `AuthenticationFailed` — authentication was rejected.
- `AuthorizationDenied` — identity lacks required permission.
- `Timeout` — probe deadline expired.
- `ExecutableMissing` — required registered diagnostic executable is unavailable.
- `InvalidResponse` — response could not be parsed or violated the expected contract.
- `ConfigurationInvalid` — probe configuration is missing, invalid, or unsupported.
- `DependencyUnavailable` — a prerequisite needed to execute this probe is not ready.
- `ProbeError` — unexpected internal probe failure.

FailureKind is diagnostic classification, not a recovery instruction. Retryability is determined separately and may depend on the failure kind and probe.

## 5. Deadlines, cancellation, and concurrency

- Every probe has a hard deadline. A probe must not run indefinitely.
- Use a monotonic clock for elapsed-time measurement and deadlines; use UTC only for timestamps.
- Cancellation must be propagated to the underlying operation where supported.
- If an underlying API cannot be cancelled, isolate it so it cannot block the monitoring scheduler or create unbounded worker growth. A timed-out operation must not later publish a second result.
- The configured probe timeout is an upper bound, not a target duration.
- Default approved category limits remain: TCP 3 seconds, SQL 5 seconds, RabbitMQ diagnostic 10 seconds, and Gitea HTTP 5 seconds. Any override must be bounded and validated.
- Execute independent probes concurrently with a configured global concurrency limit. Do not run duplicate overlapping instances of the same probe for the same component.
- A slow or hung probe for one component must not prevent monitoring unrelated components.
- Dispose network, database, process, and SCM handles deterministically.

The service-start timeout and application-readiness timeout are separate orchestration timers. A probe timeout is a third, narrower limit and must not be confused with either.

## 6. Probe sets and aggregation

Each component declares a code-defined set of probes and whether each is required or informational.

Aggregation rules:

1. If any required probe is `NotReady`, aggregate readiness is `NotReady`.
2. Otherwise, if any required probe is `Unknown` or has no current result, aggregate readiness is `Unknown`.
3. Aggregate readiness is `Ready` only when every required probe is `Ready`.
4. Informational probes are reported but do not change aggregate readiness.
5. A missing required probe definition or invalid probe configuration makes the component's readiness `Unknown` and blocks automated actions.
6. A required dependency that is not Ready blocks the dependent component separately; it must not be misreported as a failed local probe.

When both NotReady and Unknown required results exist, aggregate status is NotReady, while all individual results remain visible. This preserves the known negative evidence without hiding diagnostic uncertainty.

## 7. Freshness and scheduling

A result is valid only for the probe execution that produced it. The scheduler may display the latest result, but must track its age.

- Each probe definition specifies its own maximum result age, or inherits a validated category default.
- An expired result becomes stale and is treated as Unknown for current readiness decisions.
- Do not use stale Ready results to authorize a start action or to mark a component Ready.
- The 30-second monitoring interval is the normal scheduling cadence, not a guarantee that every probe starts exactly every 30 seconds.
- A probe still running from the previous cycle must not be duplicated.
- After a component transition or recovery action, schedule a fresh observation; do not reuse a pre-action Ready result.

## 8. Relationship to component state machine

The probe aggregate informs, but does not replace, the component state machine:

| Observation | State-machine interpretation |
|---|---|
| No completed observation yet | `Unknown` |
| SCM confirms Stopped | `Stopped` |
| SCM reports a pending transition after a start request | `Starting` |
| SCM is Running, required readiness is not yet confirmed, and readiness deadline remains | `WaitingForReadiness` |
| All required probes are Ready and dependencies are Ready | `Ready` |
| Required probe is NotReady after the readiness evaluation window | `Degraded` |
| Required probe is Unknown before the readiness deadline | `WaitingForReadiness`; recheck and report diagnostic uncertainty |
| Required probe remains Unknown after the readiness deadline | `ReadinessUnknown`; continue bounded observation and report uncertainty, without treating it as a confirmed application failure or authorizing recovery |
| Required dependency is not Ready | `BlockedByDependency` |

The exact transition timing is governed by `docs/STATE-MACHINE.md`. A transient NotReady result during a component's startup grace period must not immediately trigger recovery. A probe timeout must not reset the service-start or application-readiness clocks.

## 9. Probe types and interface boundary

The implementation should expose a small asynchronous IReadinessProbe abstraction equivalent to:

- Input: immutable probe context containing component ID, probe ID, endpoint/configuration references, deadline, and cancellation token.
- Output: one immutable ProbeResult.
- Probe implementations: ServiceOnlyStable, ProcessExists, TcpPort, SqlQuery, RabbitMQ diagnostic, HTTP health, and later vendor-specific probes.
- Probe catalog: maps stable probe IDs to implementations and validated settings. Configuration selects known IDs; it does not define executable code or arbitrary commands.

Probe implementations must not own recovery policy, dependency decisions, Telegram delivery, or persistent incident counters. Those concerns belong to the controller/state-machine layers.

## 10. Security and diagnostics

- Use least-privilege access for every probe.
- Redact connection strings and secret-bearing exception properties before logging.
- Never log raw process command lines unless separately reviewed and sanitized.
- Bound diagnostic output size and normalize line breaks/control characters.
- Do not expose internal exception stack traces to Telegram; detailed sanitized diagnostics belong in local logs.
- Do not weaken TLS validation for HTTP probes.
- SQL probes must use a read-only minimal query and must not require sysadmin privileges.
- A diagnostic command must use a fixed executable and fixed argument list defined by the implementation, not shell concatenation.

## 11. Probe-specific contracts

### SqlQueryProbe

- Use Microsoft.Data.SqlClient with Windows Integrated Security under the orchestrator service identity unless a separately approved credential reference is configured.
- Do not store a raw arbitrary connection string or password in the INI. Configure server/instance, database, protocol/discovery mode, and timeout as structured validated fields; build the connection string in code.
- For a named SQL instance using a dynamic TCP port, instance discovery may rely on SQL Server Browser (UDP 1434). This is not guaranteed merely by writing Server=host\\instance: verify Browser availability, firewall/UDP reachability, and SqlClient protocol behavior on the target host. If discovery is unavailable, return Unknown; do not guess a port.
- Execute a bounded read-only SELECT 1 to establish engine/query readiness. If a specific application database must be ready, separately query sys.databases for its configured database name and require state_desc=ONLINE. SELECT 1 against master alone does not prove another database is ONLINE.
- Use a least-privilege identity. The required metadata visibility for database-state inspection must be verified; permission denial returns Unknown, not NotReady.

### ProcessExistsProbe

- Process.GetProcessesByName may establish only that at least one process with the configured image name is observable. Dispose every returned Process handle.
- Process presence is not proof of application readiness. The probe may be required for a component only when the component contract explicitly defines process existence as its readiness criterion.
- Never start, stop, or terminate the process from this probe.

### HttpEndpointProbe

- GET only an explicitly configured absolute HTTP(S) URL; validate scheme, host, and expected status code. Do not disable TLS certificate validation.
- The INI selects a registered HTTP probe and endpoint data; it never supplies arbitrary code or shell commands.

### ServiceOnlyStableProbe

- Observe the SCM service state and require Running continuously for a configured stability interval, using monotonic time and fresh SCM reads.
- This confirms stable SCM Running only; it does not claim that the application's internal functions or dependencies are healthy. The component registry must label this limited assurance explicitly.

### TcpPortProbe

- Use only for an endpoint whose port is confirmed static. TCP connect proves listener reachability, not application-level readiness.
- Dynamic SQL instance ports must use configured instance discovery or an explicitly verified runtime discovery mechanism, not TcpPortProbe with a stale port.

## 12. Acceptance criteria

The contract is accepted for implementation when tests demonstrate:

- each of the three statuses is returned correctly;
- timeouts and cancellation cannot hang the scheduler;
- a timed-out probe cannot later publish a second result;
- required-probe aggregation follows the rules above;
- informational probes do not affect readiness;
- stale Ready results cannot authorize actions;
- service Running with application NotReady is not marked Ready;
- Unknown is not silently treated as Ready or as a definitive failure;
- one slow probe does not block independent components;
- diagnostics are bounded and contain no secrets;
- probes make no service-control or application-configuration changes.
