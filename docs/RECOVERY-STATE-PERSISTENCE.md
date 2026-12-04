# Recovery State Persistence and Restart Reconciliation

**Status:** Core persistence contract and platform-neutral atomic JSON file store implemented; Windows ACL provisioning and SCM integration remain pending. No production state file is created or modified by this stage.

## 1. Goals

Recovery accounting must survive controller process and host restarts. A restart must never silently reset attempt counts, duplicate an ambiguous service-start request, or convert corrupt state into permission to act.

The Core project defines:
- a versioned immutable `RecoveryStateSnapshot`;
- per-component `RecoveryIncidentState`;
- durable `RecoveryActionIntent` records;
- snapshot invariants and validation;
- pure state transitions;
- a compare-and-swap `IRecoveryStateStore` contract;
- deterministic restart reconciliation decisions.

The Core does not perform file I/O, Windows service control, or deployment.

## 2. Snapshot envelope

The snapshot contains:
- `SchemaVersion` — currently 2; v1 is migrated in memory to v2 without changing generation or component recovery data; unknown versions fail closed;
- `Generation` — monotonically increasing commit number;
- `SavedAtUtc` — UTC timestamp of the last committed transition;
- `Incidents` — case-insensitive component ID to incident state, including a stable unique `IncidentId` and UTC `StartedAtUtc` preserved across retries;
- `PendingActions` — case-insensitive component ID to one pending action intent.
- `BootBaseline` — last trusted OS boot ID/time and the generation that established it.
- `ActiveRebootMarker` — optional one-time planned reboot marker.
- `LastBootSession` — last committed classification and diagnostic.

A non-empty snapshot must have a positive generation. Timestamps must be UTC and cannot move backwards. An in-progress incident must have exactly one matching `Issued` or `ConfirmedRunningAwaitingReadiness` intent with an issued timestamp. A `Prepared` or confirmed-running intent without an issued timestamp must not have a counted attempt in progress.

## 3. Start action transaction protocol

The host must use this order:

1. Re-read SCM and all action eligibility gates.
2. Create a unique action ID and persist a `Prepared` intent. This is not yet a counted attempt.
3. Only after that save succeeds, call the SCM start adapter once.
4. If SCM confirms that the start request was accepted, transition the intent to `Issued`, increment the attempt count exactly once, and persist the new snapshot.
5. Continue bounded SCM/readiness observations.
6. On a bounded unsuccessful outcome, complete the attempt and remove the pending intent in one snapshot transition. If the configured attempt limit is reached, the incident becomes Critical.
7. On fresh Healthy plus ready dependencies, close the incident and clear any pending intent.

The host must persist every transition before crossing the next side-effect boundary. A failed or conflicting state save suppresses the SCM action.

## 4. Restart reconciliation

A controller restart must load and validate the snapshot before any action is eligible. It then re-observes SCM and application readiness; it never blindly replays a persisted command.

| Persisted intent | Fresh observation | Decision |
|---|---|---|
| Prepared or Issued | Running + Ready | Close incident as Healthy; persist `ConfirmedExecuted`; clear intent |
| Prepared or Issued | Running + NotReady | Persist `ConfirmedRunningAwaitingReadiness`; retain original attempt accounting; do not issue another start |
| Prepared | Stopped | Persist `UnconfirmedAborted`; clear intent, preserve open incident and zero attempt count; normal scheduler may decide later |
| Issued | Stopped | Persist `FailedAfterIssue`; clear intent; attempt was already counted; latch Critical if limit exhausted |
| Any intent or active incident | Unknown, invalid, or transitional fact | `ReconciliationIncomplete`; no transition for that node; keep node and required dependents gated |
| Active incident without intent | Stopped | Preserve incident for normal recovery scheduling; keep it monitored |
| Active incident without intent | Running + Ready | Close incident after fresh Healthy observation |


A crash after the SCM accepted a request but before the `Issued` snapshot was committed leaves a `Prepared` intent. That outcome is inherently ambiguous. If the service is stopped after restart, the controller must not guess whether the command was accepted and must not retry automatically. It records the `UnconfirmedAborted` outcome without incrementing attempts; after durable reconciliation, the ordinary scheduler may make a fresh, policy-controlled decision. This deliberately favors preventing duplicate actions over automatic recovery from an ambiguous crash window.

## 5. Atomic store contract

`IRecoveryStateStore.SaveAsync` uses expected-generation compare-and-swap:
- the caller supplies the generation it previously loaded;
- the store rejects a stale generation with `RecoveryStateConcurrencyException`;
- the new snapshot must have the next generation;
- the store validates the complete snapshot before writing;
- the commit must be atomic and durable before returning success.

The Windows file adapter should write a temporary file in the same directory, flush file contents to stable storage, atomically replace the prior snapshot, and ensure the directory/file ACLs are restricted to the Orchestrator service identity and administrators. A crash must leave either the previous complete snapshot or the new complete snapshot, never a partially written document.

A corrupt, truncated, unsupported-version, or invariant-violating snapshot disables automated actions. Do not silently reset to an empty snapshot. Read-only observations and explicit operator-guided state repair may continue.

## 6. Security and retention

The recovery snapshot contains service/component IDs, timestamps, attempt counts, and action metadata only. It must not contain Telegram tokens, passwords, connection strings, or decrypted DPAPI data.

Keep at least one recoverable prior valid snapshot or an equivalent atomic replacement guarantee. Retention and backup behavior will be implemented in the Windows host after its service identity and ACL design are approved.

## 7. Distinguishing controller restart from operating-system restart

The Windows host must classify startup using durable evidence, not a short-uptime heuristic alone:

- **Controller restart, same OS boot:** the current OS boot timestamp matches the last persisted boot timestamp. Restore incidents, attempt counts, cooldown timing, and pending intents unchanged. Reconcile each pending intent against fresh SCM and readiness observations; never replay a command.
- **Planned OS restart:** the OS boot timestamp changed and a valid one-time planned-restart marker was durably recorded before shutdown. Consume the marker once. Preserve incident IDs, start timestamps, attempt counts, and Critical latches. Reconcile pending intents and perform fresh readiness checks after boot. A planned reboot is not proof that a component is Healthy and does not by itself close an incident.
- **Unexpected OS restart:** the OS boot timestamp changed without a valid planned marker. Preserve all recovery accounting and Critical state, reconcile pending intents without replay, and raise an administrator-visible unexpected-reboot condition.
- **Insufficient or contradictory evidence:** missing prior boot metadata, a marker with no subsequent boot change, invalid timestamps, or a failed state read must fail closed. Do not reset attempts or execute service-control actions; require explicit review/reconciliation.

The planned marker must be a durable, one-use record with a unique ID and creation timestamp. It is not inferred from uptime duration. A short uptime may occur after an orchestrator-only restart or a recent OS boot, so uptime thresholds alone cannot reliably distinguish the two.

For both planned and unexpected OS restarts, incidents are closed only after a fresh post-boot observation confirms the component and its required dependencies are Healthy. This conservative rule preserves the audit trail and avoids treating a reboot as successful recovery.

Core now stores `BootBaseline`, `ActiveRebootMarker`, and `LastBootSession` in the same schema-v2 `RecoveryStateSnapshot` as incidents and pending actions. `BootReconciliationCoordinator` commits marker consumption and baseline replacement in one generation-checked write. A v1 snapshot is migrated in memory to v2 while preserving generation, incidents, and pending intents; the next boot reconciliation commits the baseline. A definite NotFound establishes generation one and blocks immediate SCM commands. Corrupt or inaccessible storage fails closed. The Windows adapter must still supply authoritative boot-time evidence.

## 8. Startup reconciliation pipeline

`StartupReconciliationPipeline` composes `BootReconciliationCoordinator`, `RecoveryStateCoordinator`, and the read-only `IComponentFactObserver`. It performs no SCM operations. The observer supplies a UTC-timestamped `ComponentObservedFact`; Unknown facts, running-but-NotReady services, transitional SCM states, observation errors, storage errors, and generation conflicts keep the affected node gated.

| Persisted state | Observed fact | Durable transition |
|---|---|---|
| Prepared or Issued | Running + Ready | Remove intent, close incident, persist `ConfirmedExecuted` |
| Prepared | Running + NotReady | Retain intent as `ConfirmedRunningAwaitingReadiness`; keep node gated |
| Issued | Running + NotReady | Retain issued-attempt accounting and mark `ConfirmedRunningAwaitingReadiness`; keep node gated |
| Prepared | Stopped | Remove intent as `UnconfirmedAborted`; preserve open incident and zero attempt count |
| Issued | Stopped | Complete counted attempt as `FailedAfterIssue`; preserve Critical latch when limit is exhausted |
| Any unresolved intent or active incident | Unknown/ambiguous | No state transition; keep node and transitive dependents gated |

The pipeline performs a final read-after-write validation before opening the gate. A stopped component with no pending intent is considered reconciled and remains eligible for the ordinary recovery scheduler; a Critical incident remains open and observable. `StartupGateState.CanExecuteScmCommands` is permission for a later scheduler phase, not an SCM operation performed by this pipeline.

## 9. Implementation boundary

Implemented in Core:
- immutable snapshot and intent models;
- invariant validation;
- preparation, issue-confirmation, completion, and Healthy-close transitions;
- restart reconciliation decisions;
- store interface and generation-conflict contract.

Implemented:
- platform-neutral `JsonFileRecoveryStateStore` with same-directory temporary writes, write-through I/O, `Flush(true)`, atomic replacement, exclusive lock file, and expected-generation compare-and-swap;
- strict snapshot validation on load and save;
- fail-closed exception for corrupt JSON or invalid snapshot state.

Implemented in Core:
- schema-v2 boot baseline, one-time marker, and last boot-session state in the unified recovery snapshot;
- deterministic v1-to-v2 migration preserving component recovery data;
- typed load outcomes distinguishing Found, NotFound, Corrupted, and StorageError;
- boot reconciliation with one atomic generation-checked commit and separate intent-reconciliation/SCM gates;
- `StartupReconciliationPipeline`, read-only component fact observation, durable outcomes for ConfirmedExecuted/UnconfirmedAborted/FailedAfterIssue, transitive dependency gate propagation, and final read-after-write generation verification;
- final read-after-write verification before the startup gate can open.

Still pending:
- Windows service identity and restrictive state-directory/file ACL provisioning;
- schema migration policy and operational backup/retention configuration;
- Windows read-only component observer implementation and integration of the post-gate scheduler with the future SCM adapter;
- operational tests for process termination at every transaction boundary.

No service is started or modified by these Core contracts.
