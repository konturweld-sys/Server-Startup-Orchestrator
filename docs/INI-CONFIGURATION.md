# INI Configuration Contract

**Status:** Implemented INI contract used by the Worker. This document remains a configuration template, not a production-ready configuration file. No credentials or real chat identifiers belong in the repository.

## 1. File location and loading

Production path:

`C:\ProgramData\ServerStartupOrchestrator\ServerStartupOrchestrator.ini`

The controller must:

- read the file using a documented encoding (UTF-8; accept an optional UTF-8 BOM);
- reject duplicate section names and duplicate keys rather than silently choosing one;
- reject unknown keys in strict mode, so misspellings cannot silently disable safety controls;
- trim surrounding whitespace but preserve intentional spaces inside values;
- parse booleans only as `true` or `false` (case-insensitive);
- parse integers using invariant culture and enforce documented ranges;
- reject malformed component IDs, unknown dependencies, dependency cycles, unknown probe types, and unsupported action names;
- validate the complete configuration before any operational action;
- apply changes only after a complete successful reload; never partially apply a malformed reload;
- keep the last known-good configuration if a reload fails, while reporting the failure;
- never log secret values or full secret-bearing lines.

The Core implements both syntax parsing and semantic validation. The lexical parser applies the rules below:

- blank lines and full-line comments beginning with `;` are ignored;
- section and key lookup is case-insensitive;
- a key/value entry must appear after a section header;
- the first `=` separates key from value; later equals signs belong to the value;
- surrounding whitespace is trimmed, while internal value whitespace is preserved;
- inline comments are not supported;
- duplicate section names and duplicate keys are errors;
- malformed headers and empty keys produce a line-numbered parse error.

The semantic loader then:

- requires `[General]`, `[Maintenance]`, `[Telegram]`, and `[Logging]` sections; omitted known settings use the documented defaults;
- rejects unknown sections and keys, including misspelled component keys;
- parses decimal thresholds with invariant culture and enforces documented numeric ranges;
- validates `Maintenance.Scope` and ensures selected component IDs exist;
- requires both `EncryptedBotToken` and `AdminChatId` when Telegram is enabled;
- validates component kind, required service/process identity, action-policy compatibility, dependency references, SQL connection-string syntax, and probe-specific endpoint fields; `ApplicationEndpoint` requires an HTTP(S) URL or a complete TCP host/port pair;
- returns an immutable configuration snapshot only when the entire document is valid. On any error, no configuration snapshot is returned.

The application must start in dry-run mode unless an explicit, separately authorized operational configuration enables actions. A missing or invalid configuration must fail closed: no runtime loop or service-control action is started. The Worker writes Warning/Critical events to Windows Event Log before queueing them for Telegram. Telegram records are removed only after a successful Telegram API response. `FileLogEnabled`, `MinimumLevel`, `MaxFileSizeMB`, and `RetainedFileCount` are parsed but a rolling file logger is not yet wired; do not treat those settings as active until a separate implementation is accepted.

## 2. Section contract

### `[General]`

| Key | Type | Default | Meaning |
|---|---|---:|---|
| `Enabled` | Boolean | `true` | Enables the controller's monitoring loop |
| `DryRun` | Boolean | `true` | Observe and report; never issue service-control actions |
| `ActionsEnabled` | Boolean | `false` | Global action gate; must remain false until separately authorized |
| `MonitoringIntervalSeconds` | Integer | `30` | Delay between monitoring cycles; allowed 10–300 |
| `InitialStabilizationSeconds` | Integer | `30` | Initial delay before startup scheduling; allowed 0–600 |
| `LoadSampleIntervalSeconds` | Integer | `1` | Interval between host-load samples; allowed 1–10 |
| `LoadStabilityWindowSeconds` | Integer | `10` | Consecutive stable sample window; allowed 3–60 |
| `MaxLoadWaitSeconds` | Integer | `180` | Maximum wait for acceptable load per scheduling attempt; allowed 10–1800 |
| `CpuThresholdPercent` | Decimal | `45` | Provisional CPU scheduling threshold; allowed 1–100 |
| `DiskQueueThreshold` | Decimal | `2.0` | Provisional disk queue scheduling threshold; must be positive and bounded |
| `ServiceStartTimeoutSeconds` | Integer | `120` | Maximum wait for SCM to report a service as running; allowed 5–300 |
| `ReadinessTimeoutSeconds` | Integer | `120` | Maximum readiness wait after service start; allowed 5–900 |
| `MaxStartAttempts` | Integer | `3` | Maximum unsuccessful start actions per incident before Critical; allowed 1–5 |
| `RecoveryDelaySeconds` | Integer | `30` | Delay between unsuccessful start attempts; allowed 5–600 |
| `StateDirectory` | Path | `C:\ProgramData\ServerStartupOrchestrator\State` | Persistent retry/incident state directory |

### `[Maintenance]`

| Key | Type | Default | Meaning |
|---|---|---:|---|
| `Enabled` | Boolean | `false` | Global maintenance pause |
| `Scope` | Enum | `All` | `All` or `Selected` |
| `ComponentIds` | List | empty | Comma-separated component IDs when scope is Selected |

Maintenance is an action-suppression gate. Read-only probes may continue. Do not use a maintenance flag to report a component as healthy.

### `[Telegram]`

| Key | Type | Default | Meaning |
|---|---|---:|---|
| `Enabled` | Boolean | `false` | Enables notification delivery |
| `NotifyOnLoadDeferral` | Boolean | `true` | Queue a Telegram notification when a start candidate is deferred by high or Unknown host load |
| `EncryptedBotToken` | String | empty | DPAPI ciphertext only; never plaintext |
| `AdminChatId` | String | empty | Destination identifier; validate before enabling |
| `RequestTimeoutSeconds` | Integer | `8` | Per-request timeout; allowed 2–30 |
| `DeliveryAttempts` | Integer | `3` | Attempts per dispatch window; allowed 1–10 |
| `RetryIntervalSeconds` | Integer | `60` | Delay before retrying queued delivery; allowed 10–3600 |
| `RepeatNotificationCooldownMinutes` | Integer | `60` | Suppress identical component/incident state-and-reason notifications until this reminder interval; allowed 0–10080 |
| `NotificationQueueCapacity` | Integer | `256` | Maximum in-memory Core notification queue size; allowed 16–10000; overflow drops oldest |
| `QueueDirectory` | Path | `C:\ProgramData\ServerStartupOrchestrator\Notifications` | Persistent Worker JSON Outbox; FIFO, atomic temp/flush/rename, corruption quarantine, and soft capacity preserving Critical records |

`EncryptedBotToken` is Base64-encoded DPAPI ciphertext protected with `DataProtectionScope.CurrentUser`. Provisioning must therefore protect the token under the same Windows identity that will run the service. The Worker fails closed if decryption fails. The template intentionally contains no sample ciphertext that could be mistaken for a usable secret. The Worker protects the INI file and State/Outbox/Logs directories with explicit NTFS ACLs for SYSTEM, Administrators, and the current service identity. The chat ID is not a password, but it is still deployment-specific configuration and must not be committed.

### `[Logging]`

| Key | Type | Default | Meaning |
|---|---|---:|---|
| `WindowsEventLogEnabled` | Boolean | `true` | Write operational events to Windows Event Log |
| `FileLogEnabled` | Boolean | `true` | Write structured rolling file logs |
| `LogDirectory` | Path | `C:\ProgramData\ServerStartupOrchestrator\Logs` | File log directory |
| `MinimumLevel` | Enum | `Information` | `Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical` |
| `MaxFileSizeMB` | Integer | `20` | Rotate at this file size; allowed 1–512 |
| `RetainedFileCount` | Integer | `10` | Number of archived files to retain; allowed 1–100 |

### `[Component.<id>]`

One section per component. The section suffix is a stable lowercase ID and must match the component registry.

| Key | Type | Required | Meaning |
|---|---|---|---|
| `Enabled` | Boolean | yes | Include component in monitoring |
| `Kind` | Enum | yes | `WindowsService`, `ManagedProcess`, or `ApplicationEndpoint` |
| `ServiceName` | String | conditional | Exact SCM service name for WindowsService |
| `ProcessName` | String | conditional | Process name without `.exe` for process observation |
| `RequiredDependencies` | List | no | Comma-separated IDs; all must be Ready before a start action |
| `OptionalDependencies` | List | no | Comma-separated IDs; visible but do not block start |
| `ProbeSet` | List | yes | Named probe identifiers defined by the implementation |
| `ActionPolicy` | Enum | yes | `ObserveOnly` or `StartIfStopped` |
| `ServiceStartTimeoutSeconds` | Integer | no | Component-specific SCM start timeout override |
| `ReadinessTimeoutSeconds` | Integer | no | Component-specific application-readiness timeout override |
| `ProcessName` | String | conditional | Exact process image name for ProcessExists probes |
| `SqlServer` | String | conditional | SQL host or local endpoint; validated structured field, not an arbitrary connection string |
| `SqlInstance` | String | conditional | Named SQL instance; dynamic port discovery must be verified |
| `SqlDatabase` | String | conditional | Database whose ONLINE state is required; SELECT 1 against master alone does not prove this |
| `SqlConnectionString` | String | conditional | Optional full Microsoft.Data.SqlClient connection string; if omitted, the Worker builds one from `SqlServer`, `SqlInstance`, and `SqlDatabase` using Windows Integrated Security |
| `HttpUrl` | Absolute URL | conditional | Explicit HTTP(S) health endpoint for a registered HttpEndpointProbe |
| `ExpectedHttpStatusCode` | Integer | conditional | Expected status code for the registered HTTP probe |
| `TcpHost` | Host | conditional | Host for a registered static-port TCP probe |
| `TcpPort` | Integer | conditional | Confirmed static TCP port; do not use for dynamic SQL instance ports |
| `StableRunningSeconds` | Integer | conditional | Continuous SCM Running interval for ServiceOnlyStableProbe |

Load-gate settings are scheduling hints and do not affect component readiness. Unknown load is not zero. If load remains high or unknown through `MaxLoadWaitSeconds`, the component enters DeferredByLoad; the timeout does not authorize a forced start. If enabled, Telegram notification is queued according to NotifyOnLoadDeferral.

No per-component setting may override the global `DryRun=true` or `ActionsEnabled=false` safety gates. This contract intentionally has no `RestartIfDegraded`, `Stop`, or `KillProcess` action.

## 3. Validation and safety rules

1. `DryRun=true` always suppresses all service-control actions, regardless of `ActionsEnabled`.
2. `ActionsEnabled=false` suppresses all service-control actions, regardless of component policy.
3. An action is eligible only when both global gates permit it, the component is enabled, its policy permits the action, maintenance does not cover it, and all required dependencies are Ready.
4. Only `StartIfStopped` is defined for the initial release. It means a single SCM StartService request for a service confirmed Stopped. It does not change startup type, recovery actions, account, dependencies, or any other service property.
5. Running-but-degraded components are observed and reported. They are not automatically stopped, restarted, or killed.
6. Managed processes such as 1C cluster workers are observed through their owning application and are not started directly by this controller.
7. If an action outcome is ambiguous (timeout or controller interruption), re-observe before considering another attempt.
8. A component with an unknown required dependency or failed configuration validation is ineligible for automated actions.
9. Configuration changes that expand the set of controllable services require review and explicit deployment authorization.

## 4. Example template (all actions disabled)

The following is illustrative. Component probe names are logical identifiers, not commands that may be executed directly from the INI file.

```ini
[General]
Enabled=true
DryRun=true
ActionsEnabled=false
MonitoringIntervalSeconds=30
InitialStabilizationSeconds=30
LoadSampleIntervalSeconds=1
LoadStabilityWindowSeconds=10
MaxLoadWaitSeconds=180
CpuThresholdPercent=45
DiskQueueThreshold=2.0
ServiceStartTimeoutSeconds=120
ReadinessTimeoutSeconds=120
MaxStartAttempts=3
RecoveryDelaySeconds=30
StateDirectory=C:\ProgramData\ServerStartupOrchestrator\State

[Maintenance]
Enabled=false
Scope=All
ComponentIds=

[Telegram]
Enabled=false
EncryptedBotToken=
AdminChatId=
EnableInteractiveCommands=false
AllowedUserIds=
CommandRateLimitSeconds=3
MaxCommandAgeSeconds=60
MaxRebootMarkerMinutes=120
RequestTimeoutSeconds=8
DeliveryAttempts=3
RetryIntervalSeconds=60
RepeatNotificationCooldownMinutes=60
NotificationQueueCapacity=256
QueueDirectory=C:\ProgramData\ServerStartupOrchestrator\Notifications

[Logging]
WindowsEventLogEnabled=true
FileLogEnabled=true
LogDirectory=C:\ProgramData\ServerStartupOrchestrator\Logs
MinimumLevel=Information
MaxFileSizeMB=20
RetainedFileCount=10

[Component.sql-default]
Enabled=true
Kind=WindowsService
ServiceName=MSSQLSERVER
ProcessName=sqlservr
RequiredDependencies=
OptionalDependencies=
ProbeSet=service-running,sql-query
ActionPolicy=ObserveOnly

[Component.gitea]
Enabled=true
Kind=WindowsService
ServiceName=gitea
ProcessName=gitea
RequiredDependencies=sql-default
OptionalDependencies=
ProbeSet=service-running,http-health
ActionPolicy=ObserveOnly
```

The example deliberately uses `ObserveOnly` for both services. The component registry document records the proposed per-component policies and the evidence gaps that must be closed before any policy is enabled.

## 5. Interactive Telegram command settings

The following optional keys are accepted in `[Telegram]`:

| Key | Default | Meaning |
|---|---:|---|
| `EnableInteractiveCommands` | `false` | Explicit opt-in to Long Polling commands |
| `AllowedUserIds` | empty | Optional comma-separated positive Telegram user IDs; when set, both chat and sender must match |
| `CommandRateLimitSeconds` | `3` | Minimum interval between commands from one chat (1–60) |
| `MaxCommandAgeSeconds` | `60` | Maximum age allowed for a Telegram message relative to orchestrator startup |
| `MaxRebootMarkerMinutes` | `120` | Maximum planned-reboot marker lifetime (1–1440) |

Interactive mode requires `Enabled=true`, an existing DPAPI-protected `EncryptedBotToken`, and a numeric `AdminChatId`. The token is never accepted in plaintext. `AllowedUserIds` is optional; if empty, the exact administrator chat ID remains the authorization boundary.

The Worker uses Telegram's message timestamp for stale-message checks and drops pending updates when Long Polling starts. `/plan-reboot` and `/cancel-reboot` only update the generation-checked recovery JSON snapshot; they do not issue an OS reboot or call SCM. Interactive responses are sent directly to the initiating chat and are not placed in the notification Outbox.


Telegram Bot API command-menu names cannot contain hyphens. The menu therefore registers `plan_reboot` and `cancel_reboot`; the Core router accepts these aliases and normalizes them to the documented `/plan-reboot` and `/cancel-reboot` command names.
