using System.Text.Json;
using ServerStartupOrchestrator.Core.Notifications;

namespace ServerStartupOrchestrator.Worker.Notifications;

/// <summary>
/// Durable, FIFO JSON outbox. Critical records are never evicted to satisfy the
/// soft capacity limit; when all queued records are Critical, the limit may be exceeded.
/// </summary>
public sealed class FileSystemOutboxStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly string _directory;
    private readonly string _corruptedDirectory;
    private readonly string _deliveredDirectory;
    private readonly int _maximumFiles;
    private readonly Action<string>? _corruptionReporter;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FileSystemOutboxStore(string directory, int maximumFiles = 2000, Action<string>? corruptionReporter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (maximumFiles < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumFiles));

        _directory = Path.GetFullPath(directory);
        _corruptedDirectory = Path.Combine(_directory, "Corrupted");
        _deliveredDirectory = Path.Combine(_directory, "DeliveredBootSummaries");
        _maximumFiles = maximumFiles;
        _corruptionReporter = corruptionReporter;
    }

    public string DirectoryPath => _directory;

    public async ValueTask<bool> EnqueueAsync(OrchestratorEvent item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();

        var safeEvent = item with { Reason = DiagnosticSecretRedactor.Redact(item.Reason) };
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? temporaryPath = null;
        try
        {
            Directory.CreateDirectory(_directory);
            if (await HasQueuedEventAsync(safeEvent.EventId, cancellationToken).ConfigureAwait(false) ||
                safeEvent.EventCode == "OsBootSummary" && HasDeliveredBootSummary(safeEvent.EventId))
                return true;

            var createdAtUtc = DateTimeOffset.UtcNow;
            long sequence = 0;
            var existingFiles = GetQueueFiles();
            if (existingFiles.Length > 0 && TryParseFileOrder(existingFiles[^1], out var lastTimestamp, out var lastSequence))
            {
                var currentMilliseconds = createdAtUtc.UtcDateTime.Ticks / TimeSpan.TicksPerMillisecond;
                var lastMilliseconds = lastTimestamp.Ticks / TimeSpan.TicksPerMillisecond;
                if (currentMilliseconds <= lastMilliseconds)
                {
                    createdAtUtc = new DateTimeOffset(lastTimestamp, TimeSpan.Zero);
                    sequence = checked(lastSequence + 1);
                }
            }

            var envelope = new OutboxEnvelope(1, safeEvent, createdAtUtc);
            var timestamp = createdAtUtc.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff'Z'",
                System.Globalization.CultureInfo.InvariantCulture);
            var fileName = $"{timestamp}_{sequence:D10}_{safeEvent.EventId:N}.json";
            if (!await EnforceCapacityAsync(safeEvent.Severity, cancellationToken).ConfigureAwait(false))
                return false;

            var targetPath = Path.Combine(_directory, fileName);
            temporaryPath = Path.Combine(_directory, $".{fileName}.{Guid.NewGuid():N}.tmp");
            await using (var output = new FileStream(
                temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                16 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(output, envelope, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, targetPath, overwrite: false);
            temporaryPath = null;
            return true;
        }
        finally
        {
            try
            {
                if (temporaryPath is not null && File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    /// <summary>Returns the oldest valid event, quarantining malformed JSON rather than blocking FIFO.</summary>
    public async ValueTask<OutboxRecord?> ReadOldestAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(_directory))
                return null;

            foreach (var path in GetQueueFiles())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    OutboxEnvelope? envelope;
                    await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.Read, 16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        envelope = await JsonSerializer.DeserializeAsync<OutboxEnvelope>(
                            input, JsonOptions, cancellationToken).ConfigureAwait(false);
                    }
                    if (envelope is null || envelope.SchemaVersion != 1 || envelope.Event is null ||
                        envelope.Event.EventId == Guid.Empty)
                        throw new JsonException("Outbox record has an invalid envelope.");
                    if (envelope.Event.EventCode == "OsBootSummary" &&
                        HasDeliveredBootSummary(envelope.Event.EventId))
                    {
                        File.Delete(path);
                        continue;
                    }
                    return new OutboxRecord(Path.GetFileName(path), envelope.Event, envelope.EnqueuedAtUtc);
                }
                catch (JsonException)
                {
                    Quarantine(path);
                }
                catch (NotSupportedException)
                {
                    Quarantine(path);
                }
            }

            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Deletes a record only after its delivery has been positively acknowledged.</summary>
    public async ValueTask AcknowledgeDeliveredAsync(string fileName, CancellationToken cancellationToken)
    {
        ValidateFileName(fileName);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = Path.Combine(_directory, fileName);
            if (File.Exists(path))
            {
                OutboxEnvelope? envelope;
                await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    envelope = await JsonSerializer.DeserializeAsync<OutboxEnvelope>(
                        input, JsonOptions, cancellationToken).ConfigureAwait(false);
                }
                if (envelope?.Event?.EventCode == "OsBootSummary")
                {
                    // The receipt is authoritative once Telegram has acknowledged the
                    // message. A stale queue-file cleanup failure must not trigger resend.
                    WriteBootSummaryReceipt(envelope.Event.EventId);
                    try { File.Delete(path); }
                    catch (IOException) { /* ReadOldestAsync will skip this record by receipt. */ }
                    catch (UnauthorizedAccessException) { /* Receipt still prevents duplicate delivery. */ }
                }
                else
                {
                    File.Delete(path);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<int> CountAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return Directory.Exists(_directory) ? GetQueueFiles().Length : 0; }
        finally { _gate.Release(); }
    }

    private async ValueTask<bool> HasQueuedEventAsync(Guid eventId, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_directory))
            return false;

        foreach (var path in Directory.GetFiles(_directory, $"*_{eventId:N}.json", SearchOption.TopDirectoryOnly))
        {
            OutboxEnvelope? envelope;
            try
            {
                await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    envelope = await JsonSerializer.DeserializeAsync<OutboxEnvelope>(
                        input, JsonOptions, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (JsonException)
            {
                Quarantine(path);
                continue;
            }
            catch (NotSupportedException)
            {
                Quarantine(path);
                continue;
            }

            if (envelope is null || envelope.SchemaVersion != 1 || envelope.Event is null ||
                envelope.Event.EventId != eventId)
            {
                Quarantine(path);
                continue;
            }

            return true;
        }

        return false;
    }

    private bool HasDeliveredBootSummary(Guid eventId) =>
        File.Exists(Path.Combine(_deliveredDirectory, $"{eventId:N}.receipt"));

    private void WriteBootSummaryReceipt(Guid eventId)
    {
        Directory.CreateDirectory(_deliveredDirectory);
        var receiptPath = Path.Combine(_deliveredDirectory, $"{eventId:N}.receipt");
        if (File.Exists(receiptPath))
            return;

        var temporaryPath = Path.Combine(_deliveredDirectory, $".{eventId:N}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1, FileOptions.WriteThrough))
            {
                output.WriteByte(1);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, receiptPath, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private async ValueTask<bool> EnforceCapacityAsync(
        OrchestratorEventSeverity incomingSeverity, CancellationToken cancellationToken)
    {
        var files = GetQueueFiles();
        while (files.Length >= _maximumFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? victim = null;
            foreach (var path in files)
            {
                try
                {
                    await using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var envelope = await JsonSerializer.DeserializeAsync<OutboxEnvelope>(
                        input, JsonOptions, cancellationToken).ConfigureAwait(false);
                    if (envelope?.Event?.Severity != OrchestratorEventSeverity.Critical &&
                        envelope?.Event?.EventCode != "OsBootSummary")
                    {
                        victim = path;
                        break;
                    }
                }
                catch (JsonException)
                {
                    victim = path;
                    break;
                }
                catch (NotSupportedException)
                {
                    victim = path;
                    break;
                }
            }

            if (victim is null)
            {
                // Critical alerts and the one-time OS boot summary are never evicted to satisfy the soft cap.
                return incomingSeverity == OrchestratorEventSeverity.Critical;
            }

            File.Delete(victim);
            files = GetQueueFiles();
        }

        return true;
    }

    private string[] GetQueueFiles() => Directory.Exists(_directory)
        ? Directory.GetFiles(_directory, "*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToArray()
        : [];

    private static bool TryParseFileOrder(string path, out DateTime timestamp, out long sequence)
    {
        timestamp = default;
        sequence = 0;
        var parts = Path.GetFileName(path).Split('_');
        return parts.Length >= 3 &&
               DateTime.TryParseExact(parts[0], "yyyyMMdd'T'HHmmssfff'Z'",
                   System.Globalization.CultureInfo.InvariantCulture,
                   System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                   out timestamp) &&
               long.TryParse(parts[1], System.Globalization.NumberStyles.None,
                   System.Globalization.CultureInfo.InvariantCulture, out sequence);
    }

    private void Quarantine(string sourcePath)
    {
        Directory.CreateDirectory(_corruptedDirectory);
        var target = Path.Combine(_corruptedDirectory,
            $"{Path.GetFileNameWithoutExtension(sourcePath)}_{Guid.NewGuid():N}.corrupt");
        File.Move(sourcePath, target, overwrite: false);
        _corruptionReporter?.Invoke($"Corrupted outbox record quarantined: {Path.GetFileName(sourcePath)}.");
    }

    private static void ValidateFileName(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal) ||
            !fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Outbox acknowledgement must use a queue JSON file name.", nameof(fileName));
    }

    private sealed record OutboxEnvelope(int SchemaVersion, OrchestratorEvent Event, DateTimeOffset EnqueuedAtUtc);
}

public sealed record OutboxRecord(string FileName, OrchestratorEvent Event, DateTimeOffset EnqueuedAtUtc);

public sealed class OutboxCapacityException(string message) : IOException(message);
