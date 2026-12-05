# Telegram Interactive Commands — Stage 5.5

## Scope and safety boundary

Interactive commands are an optional control-plane interface. Core owns authorization, parsing, freshness checks, rate limiting, formatting, and durable marker transactions. Worker owns Telegram.Bot, Long Polling, command-menu registration, and direct reply transport.

Telegram commands never call the Windows Service Control Manager. The only state-changing commands in this stage are `/plan-reboot` and `/cancel-reboot`; they update only the existing `RecoveryStateSnapshot`. The normal boot reconciliation pipeline remains the only consumer of the one-time reboot marker.

`/reset-critical` is explicitly out of scope until after Stage 6 operational validation.

## Runtime status snapshot

At the end of each watchdog tick, `OrchestratorRuntimeLoop` builds a deeply immutable `RuntimeStatusSnapshot` and publishes it through `IRuntimeStatusPublisher`. `AtomicRuntimeStatusProvider` uses `Interlocked.Exchange` for publication and `Volatile.Read` for readers. A reader receives either the complete previous tick or the complete new tick; it does not trigger probes, disk reads, or SCM calls.

Before the first completed tick, `GetCurrentSnapshot()` returns null and `/status` reports that the first observation has not completed.

The snapshot includes tick and timestamps, the latest known CPU/disk sample (or Unknown), effective startup gate and restart classification, dry-run/action flags, boot baseline and active reboot marker, and component status projected from the same tick's observations and scheduler results.

## Commands

| Command | Behavior |
|---|---|
| `/status` | Reads only the atomically published in-memory snapshot |
| `/incident <ComponentId or IncidentId>` | Reads the durable snapshot and displays the matching active incident |
| `/help` | Lists commands and the current safety mode |
| `/plan-reboot <minutes> [reason]` | Atomically writes a one-time planned-reboot marker |
| `/cancel-reboot` | Atomically clears an existing marker; no write occurs when none exists |

The persisted recovery model currently retains the latest reconciliation outcome per incident, not an unbounded history of every reconciliation event. Therefore `/incident` reports the latest stored outcome and current attempt count; it does not claim to provide a historical event timeline.

## Authorization and message safety

- A command is accepted only when `ChatId == AdminChatId`.
- When `AllowedUserIds` is non-empty, the sender's `UserId` must also be present.
- Unauthorized chats and users receive no reply.
- Ordinary non-command messages are ignored.
- The Worker passes Telegram's original message timestamp to Core. It must not replace it with the time the update was received.
- Messages older than `MaxCommandAgeSeconds` relative to orchestrator startup are rejected.
- Long Polling requests Message updates only and uses `DropPendingUpdates=true`; Core timestamp validation remains an independent guard.
- Accepted commands are rate-limited per admin chat.
- Every dynamic diagnostic or component string included in HTML-mode responses is HTML-encoded.

## Reboot marker transaction

`RebootMarkerCoordinator` reads through `IRecoveryStateStore.LoadStateAsync` and proceeds only when the load result is Found and the snapshot passes `RecoveryStateSnapshotValidator`.

For `/plan-reboot` it requires a valid boot baseline, checks the requested duration, creates a marker bound to `BootBaseline.LastKnownBootId`, and saves a new immutable snapshot at `Generation + 1` using the store's expected-generation compare-and-swap. On a generation conflict it reloads and rebuilds the proposed snapshot; it never retries a stale write.

For `/cancel-reboot`, an absent marker is a no-op and does not increment Generation. A present marker is cleared in a new snapshot with the same compare-and-swap contract.

Missing, corrupt, inaccessible, or invalid state is never initialized or overwritten by an interactive command. A clock value earlier than the persisted state/baseline timestamps also fails closed.

## Worker transport

When both `[Telegram] Enabled=true` and `EnableInteractiveCommands=true`, the Worker creates one Telegram client instance and shares it between `TelegramOutboxSender` and `TelegramCommandListener`.

- Monitoring notifications continue through the durable filesystem Outbox.
- Interactive command replies are sent directly to the initiating chat with a bounded timeout and do not enter the Outbox.
- Command menu registration is best-effort; a temporary Telegram API failure does not prevent polling startup.
- Polling errors are logged by exception type with a five-minute per-type throttle and do not terminate the Worker.
- When interactive commands are disabled, no polling listener is started.
- The Worker smoke test validates the shared status-provider DI registration and does not start network polling.

The bot token remains DPAPI-protected in `EncryptedBotToken`; no plaintext `BotToken` setting is introduced.

## Verification gates

Core tests cover unauthorized requests, stale messages, per-chat rate limiting, snapshot-only status, reboot-marker Generation increment, missing boot baseline, idempotent cancellation, and HTML-safe incident output.

Worker verification must build the Windows target and run `--smoke-test` without a real Telegram network call. GitHub Actions run [47347620218](https://github.com/konturweld-sys/Server-Startup-Orchestrator/actions/runs/47347620218) passed: 135/135 Core assertions, Windows Worker build with 0 warnings/0 errors, and the network-free Worker smoke-test.
