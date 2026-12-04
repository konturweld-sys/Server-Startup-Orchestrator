# Component State Machine

**Status:** Approved design contract for the initial implementation. All production service-control actions remain disabled until separately authorized.

## 1. Independent state dimensions

The controller stores three independent dimensions per component:

- **ServiceStatus** — the complete SCM state for a Windows service, including Stopped, StartPending, Running, StopPending, Paused, and other states exposed by SCM. A managed process has a separate process observation and no fabricated SCM state.
- **ReadinessStatus** — exactly Unknown, NotReady, or Ready, derived only from configured readiness probes. Unknown means readiness could not be established; it is neither success nor proof of failure.
- **OrchestrationState** — the controller's scheduling/action lifecycle for the component.

Host load is a fourth, host-wide scheduling input. It never changes a component's readiness.

## 2. Orchestration states

| State | Meaning | Automatic behavior |
|---|---|---|
| Pending | Waiting for first observation, dependencies, or scheduling | Observe and evaluate eligibility |
| DeferredByLoad | A start candidate is postponed because load is high or required metrics are Unknown | Continue observations; retry scheduling later; notify according to policy |
| StartingService | An approved SCM start request was issued | Wait for SCM transition within the service-start deadline; never issue a duplicate start |
| ProbingReadiness | SCM reports Running; readiness has not yet been confirmed | Execute bounded readiness probes until ready or readiness deadline |
| Healthy | Required probes currently return Ready and required dependencies are Ready | Continue watchdog observations |
| Degraded | At least one required probe positively returned NotReady | Observe/report; no automatic restart of a Running service in the initial release |
| ReadinessUnknown | Readiness remains Unknown after its evaluation deadline | Continue bounded observations; do not treat uncertainty as failure or authorize recovery |
| BlockedByDependency | A required dependency is not Ready | Do not start the dependent; continue independent branches |
| RecoveryPending | A permitted start action is eligible but has not been issued | Revalidate gates and fresh observations |
| Recovering | An approved start action and its bounded outcome observation are in progress | Serialize actions for this component |
| Critical | The configured maximum number of unsuccessful start/recovery attempts has been exhausted for the current incident | Stop automatic start/restart attempts for this incident; continue watchdog monitoring and alert suppression |
| MaintenancePaused | Maintenance mode suppresses actions for this component | Continue read-only observation when configured |

The names above describe orchestration, not SCM state or readiness. In particular, Critical does not mean monitoring has stopped.

## 3. Readiness transitions and recovery from Critical

1. A fresh observation is required on every monitoring cycle. A cached or stale Ready result cannot keep a component Healthy.
2. Healthy requires every required probe to return fresh Ready and all required dependencies to be Ready.
3. Unknown remains distinct from NotReady. Probe timeout, access denial, missing diagnostic support, invalid response, or inability to query state produces Unknown unless the probe positively establishes its defined condition is false.
4. A component may be Degraded only when a required probe positively establishes NotReady; uncertainty alone never means Degraded.
5. If a service is Running but its readiness probes are still Unknown, use ProbingReadiness until the deadline, then ReadinessUnknown.
6. If the component is in Critical, continue the same watchdog observations as for other states. If SCM newly reports Running after an external/manual start, leave Critical and enter ProbingReadiness; only fresh successful required probes and ready dependencies may then move it to Healthy. If those checks return NotReady or remain Unknown, move to Degraded or ReadinessUnknown as appropriate. Close the incident and reset its attempt counter only after Healthy is confirmed, then re-evaluate dependents.
7. A Critical component does not automatically begin another start/recovery cycle merely because a cooldown elapsed. A new attempt window requires explicit operator reset/acknowledgement or a separately approved policy. The initial baseline does not implement automatic retry reset.
8. A dependency returning to Healthy causes dependents to be re-evaluated from fresh observations. Independent branches are never held behind an unrelated Critical or DeferredByLoad component.

## 4. Action eligibility and attempt accounting

A start action is eligible only when all of the following are true:

- global Enabled=true, DryRun=false, and ActionsEnabled=true;
- component is enabled and its ActionPolicy=StartIfStopped;
- component kind is WindowsService (managed processes are not started directly);
- SCM has just been re-read and confirms Stopped;
- every required dependency is freshly Healthy/Ready;
- maintenance mode does not cover the component;
- the load gate has a complete acceptable stability window;
- no action for this component is already in progress;
- the current incident has not reached Critical.

The initial release supports only a start request for a confirmed-stopped service. It does not stop, restart, kill processes, alter StartMode, modify service accounts, or change SCM recovery settings.

A recovery attempt is counted only when an approved start action is actually issued. A probe, SCM read, wait, or load sample is not an attempt. An attempt includes the action and its bounded SCM/readiness outcome. Ambiguous outcomes require fresh observation before any further decision.

After three unsuccessful start attempts (configurable, default 3), transition to Critical, emit one critical incident, and suppress further automatic actions for that incident. Do not reset attempts on controller restart. Manual/operator recovery is detected by the watchdog.

## 5. Dependency and scheduler behavior

- Dependencies are explicit directed edges. Required edges block start and Healthy aggregation; optional edges are informational.
- Unknown or non-Ready required dependency state blocks the dependent.
- Cycles, missing IDs, and invalid graph definitions are configuration errors; automated actions are disabled.
- A component deferred by load does not block unrelated components.
- One coordinated scheduler and one global start slot are used initially; no concurrent heavy starts.
- A component's load deferral is not a readiness failure.
- A required dependency becoming unavailable does not cause already-running dependents to be stopped or restarted.

## 6. Persistence and incident identity

Persist at least:

- component ID;
- orchestration state and last observation timestamp;
- readiness and service/process observations;
- incident ID and start time;
- start-attempt count;
- last action time and outcome;
- Critical acknowledgement/reset metadata;
- notification delivery status and retry metadata.

The Core persistence and restart-reconciliation contract is documented in `docs/RECOVERY-STATE-PERSISTENCE.md`.

The durable start protocol is:
1. Persist a `Prepared` action intent before calling SCM. This does not increment the attempt count.
2. Call SCM once. Only after the adapter confirms that the request was accepted, persist `Issued` and increment the attempt count.
3. Persist completion and remove the pending intent after the bounded SCM/readiness outcome.
4. If a fresh watchdog observation confirms Healthy, close the incident and clear any pending intent.

The versioned snapshot carries a monotonically increasing generation and UTC save time. The state-store contract uses expected-generation compare-and-swap. The Windows adapter must validate the whole snapshot and atomically replace/flush the durable file before returning success.

After a restart, a `Prepared` intent with a stopped service is ambiguous: the SCM request may have been accepted immediately before the controller crashed. The controller must not replay it automatically; it requires manual review. A `Prepared` or `Issued` intent with a running service continues readiness observation. An `Issued` intent with a stopped service completes as an unsuccessful counted attempt. Fresh Healthy plus ready dependencies closes the incident.

Corrupt, truncated, or incompatible state fails safely: automated actions remain disabled; do not silently reset to an empty snapshot. Never persist decrypted credentials.

An incident remains open until the component returns to Healthy. Critical notifications are sent once per incident, not every polling cycle. Recovery closes the incident; a later failure creates a new incident.

## 7. Required automated tests

- SCM transitional states remain distinct from readiness.
- Unknown, NotReady, and Ready map to the correct orchestration states.
- Load deferral does not alter readiness or block independent components.
- Start is denied for ObserveOnly, non-stopped, dependency-blocked, maintenance, Critical, or unknown-load candidates.
- Only one start operation can be active per component and one globally.
- Three unsuccessful starts lead to Critical.
- Critical continues watchdog observation and can recover to Healthy after a manual/system start.
- Critical does not auto-reset attempts after cooldown or process restart.
- A recovered dependency causes fresh dependent re-evaluation.
- Critical notifications are de-duplicated.
- Invalid dependency graph and corrupt state suppress actions.
