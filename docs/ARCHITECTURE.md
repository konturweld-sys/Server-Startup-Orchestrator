# Architecture

**Status:** Design baseline. Implementation details remain subject to the approved specification and outstanding verification items.

## 1. Proposed technology boundary

Implement as a dedicated Windows Service with independent components:

1. **Configuration** — parse and validate the INI file; reject invalid or unsafe values at startup.
2. **Service Monitor** — read Windows service state and process information without modifying service configuration.
3. **Readiness Probes** — perform bounded TCP, SQL, RabbitMQ, HTTP, and process checks.
4. **Dependency Manager** — evaluate a directed dependency graph and determine which components may start or recover.
5. **Recovery Manager** — perform bounded start/recovery actions and enforce retry/cooldown policy.
6. **Notification Dispatcher** — send Telegram messages asynchronously with bounded timeouts and a durable retry queue.
7. **Event Logger** — write Windows Event Log and structured rolling file logs.
8. **Maintenance Gate** — suppress automated recovery while an administrator has intentionally paused orchestration.

## 2. Control loop

The service should use one coordinated scheduler rather than spawning overlapping independent loops.

For each cycle:
1. load the validated in-memory configuration (reload only through a controlled, validated operation);
2. inspect maintenance/pause state;
3. evaluate root dependencies;
4. evaluate readiness probes;
5. build eligible actions from the dependency graph;
6. execute bounded actions without blocking unrelated components;
7. dispatch pending notifications;
8. persist retry/cooldown state and emit diagnostic records.

A component action must be serialized per component. Repeated cycles must not launch concurrent starts/recovery attempts for the same service.

## 3. Dependency graph

Represent dependencies explicitly as data, not as hard-coded nested conditionals. A dependent component is eligible only when all required dependencies are ready. Optional dependencies must be distinguishable from required dependencies.

Do not infer an application dependency solely because two services happen to be installed on the same host. Dependency edges require evidence from configuration, vendor documentation, or a user-approved operational decision.

## 4. Readiness probe contract

Each probe returns:
- component identifier;
- ready / not ready / indeterminate state;
- timestamp and duration;
- safe diagnostic detail;
- probe category;
- retryability classification.

Probe execution must have a hard timeout. Secrets and connection strings must be redacted before diagnostics are logged.

## 5. Recovery state machine

Suggested states:
- Unknown
- Stopped
- Starting
- WaitingForReadiness
- Ready
- Degraded
- Recovering
- CriticalFailure
- MaintenancePaused

State transitions must be explicit and logged. Recovery attempts and cooldowns must survive a controller process restart to prevent retry storms.

A service reporting Running while its readiness probe fails should enter Degraded, not be treated as Ready. A service intentionally stopped during maintenance must not be restarted.

## 6. Telegram delivery

Telegram integration is independent of monitored applications. It must not rely on the PDM Telegram bot or 1C services.

The notification dispatcher should:
- read the encrypted token from the INI file;
- decrypt it only in memory under the configured service identity;
- use HTTPS and bounded request timeouts;
- queue failed messages for retry;
- avoid duplicate notifications for the same continuing incident;
- never block the recovery scheduler;
- redact the token from exceptions and diagnostics.

The durable queue must contain message content and incident identifiers only, never the bot token.

## 7. DPAPI and service identity

Do not choose DPAPI CurrentUser or LocalMachine scope until the service identity is chosen. CurrentUser binds decryption to the service account profile; LocalMachine permits any sufficiently privileged local process to decrypt if it can access the ciphertext. The final design must use restrictive file ACLs as well as DPAPI.

A separate provisioning workflow should encrypt the token for the intended runtime identity or machine scope. Plaintext must not be persisted by the provisioning tool.

## 8. Logging and event order

For critical incidents, attempt Telegram delivery first, then write Windows Event Log and file log. The dispatcher must have a strict time budget. If Telegram cannot be reached within that budget, local logging proceeds and the notification remains queued for retry.

Logs should use structured fields and include incident ID, component, state transition, attempt number, action, duration, and outcome. Do not include credentials, full connection strings, or secret-bearing configuration.

## 9. Safety and permissions

Use the least-privileged service identity that can:
- query required service states and process details;
- start only the explicitly configured target services;
- read required application configuration without exposing secrets;
- write to the designated log/state directories;
- access the Telegram API over HTTPS.

Do not grant broad local administrator rights by default. If Windows service start permissions require elevation, document the exact service-specific permissions instead of silently running as LocalSystem.
