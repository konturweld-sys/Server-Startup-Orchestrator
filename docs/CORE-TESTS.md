# Core domain and test runner

The Core test project is a dependency-free executable assertion runner targeting .NET 10. It contains **145 assertions**. All 140 passed locally on Windows with SDK `10.0.100` and in GitHub Actions on both `ubuntu-latest` and `windows-latest`, where the workflow installs the .NET 10 SDK through `10.0.x`. The Windows job also builds the Worker and runs its `--smoke-test`.

PR #3 added explicit Windows line-ending regression coverage and enabled the complete Core assertion runner in Windows CI. The regression verifies that the valid INI fixture parses equivalently with LF and CRLF line endings.

Run from the repository root:

```powershell
dotnet run --project tests/ServerStartupOrchestrator.Core.Tests/ServerStartupOrchestrator.Core.Tests.csproj
```

The process returns exit code 0 only when every assertion passes; otherwise it returns 1. Each test prints PASS or FAIL and the final totals.

Coverage includes:
- the exact readiness outcomes and orchestration state projection;
- dependency blocking, prerequisite-first ordering, independent branch progress, and cycle detection;
- Critical incident persistence, recovery-attempt accounting, cooldown, duplicate-action suppression, and closure after confirmed Healthy;
- load-window insufficiency, Unknown, high load, stale/future timestamps, non-monotonic timestamps, and successful stable windows;
- INI parsing, optional BOM, case-insensitive lookup, duplicate section/key rejection, malformed headers, empty keys, and value-content preservation;
- LF and CRLF INI fixture equivalence;
- semantic configuration defaults, unknown sections/keys, numeric bounds, invariant decimals, maintenance references, Telegram credential requirements, and fail-closed parse behavior;
- component registry loading, dependency order/reference checks, component ID and probe-specific field validation, unsupported action policies, strict enum names, malformed lists, and endpoint requirements;
- recovery snapshot validation, Prepared/Issued intent lifecycle, immutable transitions, crash reconciliation, atomic persistence, generation replacement/conflict, corrupt JSON rejection, and invalid-snapshot refusal;
- restart classification, planned-reboot marker validation, boot baseline establishment, and fail-closed handling of indeterminate evidence;
- boot reconciliation, atomic marker consumption, storage failures, pending-intent gating, v1-to-v2 migration, and generation-conflict abort;
- startup pipeline integration, persistence/gating, unresolved prerequisite propagation, and read-only observation;
- DAG launch scheduling, maintenance pauses, ObserveOnly behavior, and safe deferral under Unknown/high load;
- watchdog runtime cadence, reconciliation, storage-corruption gates, one-time boot summaries with explicit failing-component details, Healthy notification silence, one-time Recovered transitions, notification deduplication/cooldown, bounded-channel overflow, graceful cancellation, and independent component continuity;
- Telegram `/status` rendering of the complete 15-component runtime snapshot without invoking probes.

This runner is intentionally separate from production code. It does not access Windows services, counters, SQL, HTTP, network ports, Telegram, or the production server.

The assertion runner remains dependency-free and executable with the .NET SDK. A standard test framework migration is optional and is not a prerequisite for the current acceptance gate.
