# Core domain and test runner

The Core test project is a dependency-free executable test runner targeting .NET 10 and contains 125 checks. All 125 passed in GitHub Actions run 47321051041 using .NET SDK 10.0.404 (0 warnings, 0 errors). It deliberately avoids external test packages until the exact SDK and package baseline are selected on the development workstation.

Run from the repository root:

```powershell
dotnet run --project tests/ServerStartupOrchestrator.Core.Tests/ServerStartupOrchestrator.Core.Tests.csproj
```

The process returns exit code 0 only when every assertion passes; otherwise it returns 1. Each test prints PASS or FAIL and the final totals.

Coverage includes:
- the exact three-value readiness enum;
- Healthy/Degraded/ReadinessUnknown projection;
- dependency blocking;
- Critical incident persistence across intermediate Unknown/NotReady observations and watchdog-based recovery after external restoration;
- maintenance precedence;
- load-window insufficiency, Unknown, high load, stale/future timestamps, non-monotonic timestamps, and successful stable windows;
- dependency graph prerequisite-first ordering, unknown references, required/optional cycle detection, case-insensitive duplicate IDs, duplicate dependency declarations, and identifier format validation;
- issued-attempt counting, in-progress duplicate suppression, cooldown, Critical after three unsuccessful attempts, incident closure after Healthy, manual recovery closure, and fail-closed handling of inconsistent persisted retry state;
- INI multi-section parsing, optional BOM, case-insensitive lookup, duplicate section/key rejection, key-before-section rejection, malformed header and empty-key rejection, and value-content preservation;
- semantic configuration defaults, unknown sections/keys, numeric bounds and invariant decimals, maintenance-scope references, Telegram credential requirements, and fail-closed parse behavior;
- component registry loading, dependency order and reference checks, component ID and probe-specific field validation, unsupported action policies, strict enum names, malformed list rejection, and explicit endpoint requirements for ApplicationEndpoint components; semantic validation of the committed 11-component sample INI;
- empty and invalid recovery snapshots, stable incident IDs/start times across retries, Prepared versus Issued attempt accounting, immutable completion/Critical transitions, crash reconciliation for Prepared/Issued actions, Healthy closure, ambiguous-action manual review, and monotonic UTC transition timestamps;
- JSON file-store missing-state behavior, durable snapshot round-trip, atomic generation replacement, stale-generation rejection, corrupt JSON rejection, and invalid-snapshot refusal;
- coordinator-level persistence of a Prepared intent before the caller may execute the SCM side effect; preservation of an ambiguous Prepared intent when the side-effect call throws; persistence of Issued only after SCM acceptance; write-failure and generation-conflict fail-closed behavior; incident identity/attempt restoration after coordinator recreation; resume-observation behavior for an interrupted Issued action; and corrupt-storage rejection;
- restart classification for unchanged OS boot, valid planned-reboot marker, missing marker, expired/mismatched or pre-baseline marker, initial baseline establishment, and indeterminate evidence;
- boot reconciliation for NotFound bootstrap, atomic marker consumption and baseline update, storage failure, indeterminate no-write behavior, pending-intent gating, preservation of a future marker on orchestrator-only restart, v1-to-v2 migration without generation loss, explicit NotFound-versus-Corrupted load status, and generation-conflict abort;
- eight startup pipeline integration cases covering Prepared/Running/Ready, Prepared/Stopped, Issued/Stopped at the attempt limit, Unknown facts, reconciliation write failure, observation-only initial bootstrap, persistence/gating for Running-but-NotReady services, and propagation of unresolved prerequisite gates to dependents.

- DAG launch scheduling: closed global gate, ObserveOnly, independent branch progress despite Critical dependency branch, Running-but-NotReady prerequisite blocking, Unknown/high-load deferral without forced start, preservation of Healthy state under high load, and manual Critical recovery with dependent unblocking; selected maintenance pauses only the selected component while independent DAG branches continue.
- Watchdog runtime and notification integration: one-time boot reconciliation followed by periodic cycles; remaining-interval timing (12 seconds of work leaves 18 seconds of a 30-second interval); unresolved component recovery and dependent unblocking using the current cycle's observations; storage corruption closes the SCM gate before enqueueing a Critical event; state/reason deduplication and reminder cooldown; slow sink isolation with DropOldest overflow; graceful cancellation with a valid durable Prepared snapshot; reconciliation of Issued-but-Stopped actions with durable FailedAfterIssue/backoff and no retry in the same tick.

This runner is intentionally separate from production code. It does not access Windows services, counters, SQL, HTTP, network ports, Telegram, or the production server.

When the development workstation SDK is verified, this project can be migrated to a standard test framework if desired. The current runner remains executable without package restore dependencies beyond the SDK.
