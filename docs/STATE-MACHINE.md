# Component State Machine

**Status:** Design contract derived from the approved 1.0 operating principles. No production actions are enabled by this document.

## 1. State model

The controller keeps a separate state record for every monitored component.

| State | Meaning | Automatic action |
|---|---|---|
| `Unknown` | No successful initial observation has been completed | Run the configured read-only probes |
| `Stopped` | The Windows service or required process is confirmed stopped | Evaluate dependencies; start only if policy permits |
| `Starting` | A start request has been issued and Windows has not yet reported the service as running | Wait within the service-start timeout; do not issue a duplicate start |
| `WaitingForReadiness` | Windows reports running, and the application-readiness deadline has not expired | Repeat the readiness probe within its separate timeout |
| `Ready` | All required readiness checks currently pass | Monitor; no recovery action |
| `ReadinessUnknown` | The application-readiness deadline expired, but one or more required probes remain Indeterminate | Continue bounded observation and report uncertainty; no recovery action based solely on uncertainty |
| `Degraded` | The service/process exists, but a required readiness condition is confirmed NotReady after the readiness evaluation window | Recheck and report; no automatic restart in the initial release |
| `BlockedByDependency` | One or more required dependencies are not ready | Do not start or recover this component; evaluate dependencies first |
| `RecoveryPending` | A recovery action is eligible but has not yet been issued | Revalidate maintenance state, dependencies, and current component state |
| `Recovering` | A permitted recovery action is in progress | Serialize actions for this component and observe its result |
| `CriticalFailure` | The configured recovery-attempt limit has been exhausted | Notify/log once for the incident; continue monitoring independent components |
| `MaintenancePaused` | Automated actions are suppressed by maintenance mode | Continue read-only observation if configured; never start/restart the component |

## 2. Observation and transition rules

1. Every monitoring cycle begins with observation. A stale state record must never be treated as proof that a component is currently ready.
2. `Ready` requires all configured required probes to pass in the current observation window.
3. A Windows service in `Running` state is not `Ready` until every required readiness probe returns a fresh `Ready` result. A confirmed `NotReady` result after the readiness evaluation window becomes `Degraded`.
4. An `Indeterminate` result (including timeout, access denied, missing diagnostic executable, or invalid response) means readiness is unconfirmed. Before the application-readiness deadline, remain in `WaitingForReadiness` and perform bounded rechecks. If the deadline expires while required probes remain Indeterminate, transition to `ReadinessUnknown`. Preserve the probe's failure classification; do not interpret uncertainty as a confirmed application failure or as permission to issue a recovery action.
5. A failed or timed-out probe is not the same as a confirmed stopped service. Preserve the distinction between `Stopped`, `Degraded`, `Unknown`, and an indeterminate readiness observation.
6. Before issuing an action, re-read the service state and re-evaluate dependencies. This prevents duplicate starts caused by a state change between observation and execution.
7. Only one start/recovery operation may be active for a given component. Independent components may be observed and processed without waiting for an unrelated component's long probe.
8. A dependency becoming unavailable moves its dependents to `BlockedByDependency` or keeps them there. It does not by itself authorize stopping or restarting already-running dependents.
9. When all required dependencies become ready, re-evaluate the dependent component from fresh observations.

## 3. Recovery attempt accounting

- A probe, status query, or wait is not a recovery attempt.
- An attempt is counted only when the controller actually issues an approved recovery action.
- One attempt consists of the action plus its bounded observation/readiness result.
- A failed attempt increments the persistent counter for that component and incident.
- The controller must not issue a second action while the first action is pending or its outcome is unknown.
- After three failed attempts, transition to `CriticalFailure`, emit one critical incident notification, and continue monitoring unrelated components.
- The five-minute cooldown after exhaustion prevents repeated recovery cycles. At cooldown expiry, the controller may re-evaluate the component and begin a new incident/recovery window only according to the configured policy; it must not silently reset counters on process restart.

**Safety boundary:** the initial implementation may start a confirmed-stopped service only when that service is explicitly configured and all required dependencies are ready. Automatically stopping or restarting a service that is already running but degraded is not enabled by this design baseline; it requires a separate explicit authorization and component-specific policy. Existing SCM recovery actions remain untouched.

## 4. Dependency handling

Dependencies are directed edges from prerequisite to dependent component. Each edge is explicitly marked required or optional.

- Required dependencies must be `Ready` before a dependent can be started.
- Optional dependencies do not block startup, but their status remains visible.
- Unknown or indeterminate required dependency status is treated as not ready.
- A dependency failure must not cause a global restart or stop cascade.
- Cycles in the configured dependency graph are configuration errors. The controller must refuse automated actions for an invalid graph and report the configuration error.

## 5. Maintenance mode

Maintenance mode is an action-suppression gate, not a simulated healthy state.

- When enabled, the controller issues no automatic start, stop, or restart actions.
- Read-only monitoring and local diagnostics may continue.
- Components affected by maintenance are represented as `MaintenancePaused`; the controller must retain their last observed health separately from the pause marker.
- Leaving maintenance mode triggers fresh observations and dependency evaluation before any action is considered.
- Maintenance mode and its scope must be visible in logs and operator status.

## 6. Persistence and incident identity

Persist the minimum state required to avoid retry storms and duplicate alerts across controller restarts:

- component identifier;
- current state and last observation timestamp;
- incident identifier and incident start time;
- recovery attempt count;
- last action time and outcome;
- cooldown-until timestamp;
- notification delivery status and retry metadata.

State updates must be atomic or recoverable after an interrupted write. Corrupt or incompatible state must fail safely: do not issue recovery actions until a valid state has been reconstructed through read-only observation. Secrets and decrypted credentials must never be stored in this state.

An incident remains the same incident while the component has not returned to `Ready`. A continuing incident must not generate a new critical alert every polling cycle. Recovery to `Ready` closes the incident; a later failure creates a new incident identifier.

## 7. Required automated tests

The state engine must have deterministic tests for:

- stopped component with ready dependencies;
- stopped component with unavailable required dependency;
- running service with failed readiness probe;
- indeterminate probe result before and after the readiness deadline (`WaitingForReadiness` and `ReadinessUnknown`);
- duplicate monitoring cycles while a start is in progress;
- three failed recovery attempts;
- cooldown persistence across controller restart;
- dependency recovery followed by dependent re-evaluation;
- maintenance enabled during a pending action;
- independent component monitoring while another component is in critical failure;
- duplicate critical-notification suppression;
- invalid dependency graph containing a cycle.
