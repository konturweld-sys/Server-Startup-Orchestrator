# Load-Aware Startup Scheduling

**Status:** Implemented in Core as the initial `LoadWindowEvaluator` + `DagLaunchScheduler` contract. The Windows sampler, notification delivery adapter, and production integration remain future work. This document does not authorize production actions or changes to Windows service configuration.

## 1. Purpose and separation of concerns

The controller observes three independent dimensions for each component:

1. **ServiceStatus** — the state reported by Windows Service Control Manager (SCM), where the component is a Windows service. Managed processes have a separate process-observation result and must not be represented as SCM services.
2. **Readiness** — whether the component's required application-level probes currently pass, using the contract in `docs/PROBE-CONTRACTS.md`.
3. **Load** — a timestamped snapshot of host resource pressure, used only to schedule a future start action.

Load does not change a component's readiness. A Ready component remains Ready when CPU or disk pressure is high. Conversely, low host load is not evidence that an application is ready.

## 2. Initial stabilization and sampling

The initial startup reconciliation may wait for a configurable stabilization period after the orchestrator service starts. Proposed default: **30 seconds**.

The load sampler then collects bounded samples at a configurable cadence. Proposed initial values:

| Setting | Proposed default | Meaning |
|---|---:|---|
| `InitialStabilizationSeconds` | 30 | Delay before initial startup scheduling |
| `LoadSampleIntervalSeconds` | 1 | Interval between load samples |
| `LoadStabilityWindowSeconds` | 10 | Consecutive sample window required for a stable-load decision |
| `MaxLoadWaitSeconds` | 180 | Maximum time to wait for acceptable load in one scheduling attempt |
| `CpuThresholdPercent` | 45 | Initial CPU scheduling threshold; hardware-dependent |
| `DiskQueueThreshold` | 2.0 | Initial aggregate disk-queue scheduling threshold; hardware-dependent |

These are proposed defaults, not universal performance limits. They must be configurable and validated. Operational dry-run observations should be used to tune them before any start action is enabled.

## 3. Load snapshot model

A snapshot is immutable and contains at least:

- `CpuUtilityPercent`: nullable percentage;
- `DiskQueueLength`: nullable queue metric;
- `ObservedAtUtc`: UTC timestamp;
- `Duration`: monotonic sample acquisition duration;
- `FailureKind` / safe diagnostic when a metric could not be collected.

A missing, unsupported, invalid, or inaccessible counter is **Unknown** (`null`), never zero. Each metric is evaluated independently. A snapshot is fully known for the initial two-metric gate only when both required metrics are present, finite, in range, and fresh.

The sampler must not silently substitute a different metric with different semantics. If a preferred CPU counter is unavailable, a separately documented and validated fallback may be used and identified in diagnostics. Counter names, instances, and availability must be checked on the target OS; do not assume that a particular counter is installed or behaves identically on every server.

## 4. CPU and disk measurement

### CPU

The preferred candidate for evaluation is the Windows `Processor Information\% Processor Utility\_Total` counter. It must be validated on the target Windows Server 2025 host. It is not assumed to be universally available or automatically more accurate for every workload.

A fallback such as `Processor\% Processor Time\_Total` may be considered only as a separately identified metric with documented semantics. The implementation must not silently mix values from different counter types in one stability window.

### Disk

Disk queue length is a scheduling heuristic, not a universal measure of disk saturation. An aggregate `_Total` value can hide a busy individual device or be misleading on systems with multiple physical/virtual disks.

Before implementation, determine which physical/logical disks contain the monitored applications and data, and define whether the gate uses the maximum queue across selected devices or another justified aggregate. Until that is verified, `2.0` is only a provisional threshold. A missing disk counter produces Unknown, not zero.

Counter collection errors (including unavailable categories/instances, access denial, and invalid counter data) are caught and converted into an Unknown metric plus a sanitized diagnostic. They must not crash the controller.

## 5. Stable-load decision

A load window is acceptable only when **every sample in the complete window** is:

- fresh and successfully collected;
- known for every metric required by the configured gate;
- at or below every configured threshold.

A single high, missing, invalid, or stale sample resets the consecutive stability window. The scheduler must not average away a short spike unless a future, separately approved policy explicitly defines averaging.

Sampling and the load-wait deadline use a monotonic clock. UTC timestamps are for diagnostics only.

## 6. Timeout and Unknown fallback

If load remains above threshold until `MaxLoadWaitSeconds`, the start candidate is deferred for the current scheduling attempt. It is not force-started merely because the maximum wait elapsed.

If one or more required metrics are Unknown, the controller records the reason and defers load-gated start actions. It may continue read-only monitoring and schedule independent components whose policies do not require a start action. It must not interpret Unknown as zero or as permission to bypass the gate.

There is no fixed-delay bypass in this baseline. An incomplete, Unknown, stale, or above-threshold window returns `DeferredByLoad` with a host-consumable `SchedulingDiagnosticEvent`; the scheduler ends the current launch attempt and is reevaluated on the next polling cycle. The Windows host must route the diagnostic through the notification queue when configured; notification delivery must never block monitoring. Continue observing already-running components.

## 7. Dependency-aware scheduling

The dependency graph remains authoritative:

- A component with an unready required dependency is BlockedByDependency and is not start-eligible.
- Independent graph branches continue to be observed and scheduled.
- A blocked or deferred component does not stall unrelated components.
- Start candidates are selected from currently eligible nodes; the scheduler may serialize heavy starts globally to avoid concurrent startup spikes.
- The first implementation uses one coordinated scheduler and one global start slot. `DagLaunchScheduler` evaluates the validated prerequisite-first graph and returns after at most one accepted start request. Parallel starts are not assumed safe.
- A component is not considered Ready until its own required readiness probes pass, regardless of load state.

The controller must distinguish a component that is waiting for dependencies from one that is waiting for host load, so status and Telegram diagnostics explain the actual blocker.

## 8. Performance-counter safety

The initial CPU candidate is Processor Information / % Processor Utility / _Total, subject to on-host validation. The initial disk candidate is PhysicalDisk / Current Disk Queue Length / _Total, also subject to validation. Do not assume these counters exist or that _Total represents the storage device that is actually limiting the workload.

PerformanceCounter.NextValue may require an initial warm-up read to establish a baseline. The implementation must discard the first CPU sample (or otherwise follow the API's documented sampling semantics) and must never treat its initial zero as proof of low load. A valid stability window consists of the required number of subsequent time-separated samples. The supplied illustrative loop that returns on the first bad/unknown sample is insufficient by itself: the scheduler must continue sampling until the full window is satisfied or the MaxLoadWaitSeconds deadline expires, resetting the consecutive-good count on every bad/unknown sample.

- Prefer documented Windows performance-counter APIs and verify exact category, counter, and instance names on the target host.
- Keep sampling bounded and lightweight.
- Dispose counter handles deterministically.
- Treat exceptions and non-finite/out-of-range values as Unknown.
- Do not write raw exception details or unrelated host information to Telegram.
- Do not change performance-counter configuration or rebuild counters automatically.
- Never let load sampling block SCM observation, readiness probes, Telegram queue processing, or monitoring of independent components.

## 9. Acceptance criteria

Tests and dry-run observations must demonstrate:

- unavailable counters produce Unknown/null, never zero;
- a single bad or above-threshold sample resets the stability window;
- only a complete consecutive stable window opens the load gate;
- maximum wait defers rather than force-starts a component;
- Unknown load never silently bypasses the gate;
- a deferred component does not block independent components;
- high load does not change application Readiness;
- sampler failures do not stop the monitoring loop;
- the scheduler does not launch overlapping starts;
- all proposed thresholds and timings are validated and configurable.
