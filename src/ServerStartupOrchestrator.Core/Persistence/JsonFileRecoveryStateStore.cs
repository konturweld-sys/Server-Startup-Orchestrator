using System.Text.Json;

namespace ServerStartupOrchestrator.Core.Persistence;

/// <summary>
/// Platform-neutral durable JSON store. It uses a same-directory temporary
/// file, write-through/flush, atomic replacement, and a process/file lock.
/// Windows ACL provisioning remains the host's responsibility.
/// </summary>
public sealed class JsonFileRecoveryStateStore : IRecoveryStateStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly string _stateFilePath;
    private readonly string _directoryPath;
    private readonly string _lockFilePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonFileRecoveryStateStore(string stateFilePath)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath))
            throw new ArgumentException("State file path cannot be empty.", nameof(stateFilePath));

        _stateFilePath = Path.GetFullPath(stateFilePath);
        _directoryPath = Path.GetDirectoryName(_stateFilePath)
            ?? throw new ArgumentException("State file path must include a directory.", nameof(stateFilePath));
        _lockFilePath = _stateFilePath + ".lock";
    }

    public async ValueTask<RecoveryStateSnapshot?> LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return await ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    public async ValueTask<StateLoadResult> LoadStateAsync(CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
            return snapshot is null ? StateLoadResult.NotFound() : StateLoadResult.Found(snapshot);
        }
        catch (RecoveryStateCorruptException exception)
        {
            return StateLoadResult.Corrupted(exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return StateLoadResult.StorageError(exception.Message);
        }
    }

    public async ValueTask SaveAsync(
        RecoveryStateSnapshot snapshot,
        long expectedGeneration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var validation = RecoveryStateSnapshotValidator.Validate(snapshot);
        if (!validation.IsValid)
            throw new RecoveryStateCorruptException(
                "Refusing to save an invalid recovery snapshot: " + string.Join(" ", validation.Errors));

        if (expectedGeneration < 0)
            throw new ArgumentOutOfRangeException(nameof(expectedGeneration));

        if (snapshot.Generation != checked(expectedGeneration + 1))
            throw new InvalidOperationException("Snapshot generation must be exactly expectedGeneration + 1.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? temporaryPath = null;

        try
        {
            Directory.CreateDirectory(_directoryPath);

            await using var processLock = new FileStream(
                _lockFilePath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.WriteThrough);

            RecoveryStateSnapshot? current;
            try
            {
                current = await ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                current = null;
            }

            var actualGeneration = current?.Generation ?? 0;
            if (actualGeneration != expectedGeneration)
                throw new RecoveryStateConcurrencyException(expectedGeneration, actualGeneration);

            temporaryPath = Path.Combine(
                _directoryPath,
                $".{Path.GetFileName(_stateFilePath)}.{Guid.NewGuid():N}.tmp");

            await using (var output = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 16 * 1024,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(
                    output, snapshot, SerializerOptions, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (File.Exists(_stateFilePath))
            {
                File.Replace(temporaryPath, _stateFilePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temporaryPath, _stateFilePath);
            }

            temporaryPath = null;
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

    private async ValueTask<RecoveryStateSnapshot?> ReadSnapshotAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var input = new FileStream(
                _stateFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 16 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            using var document = await JsonDocument.ParseAsync(input, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("SchemaVersion", out var schemaElement) ||
                !schemaElement.TryGetInt32(out var schemaVersion) ||
                schemaVersion < 1 || schemaVersion > RecoveryStateSnapshot.CurrentSchemaVersion)
            {
                throw new RecoveryStateCorruptException("Recovery state file has a missing or unsupported schema version.");
            }

            var snapshot = JsonSerializer.Deserialize<RecoveryStateSnapshot>(
                document.RootElement.GetRawText(), SerializerOptions);
            if (snapshot is null)
                throw new RecoveryStateCorruptException("Recovery state file contains an empty JSON document.");

            if (schemaVersion == 1)
            {
                snapshot = new RecoveryStateSnapshot(
                    RecoveryStateSnapshot.CurrentSchemaVersion,
                    snapshot.Generation,
                    snapshot.SavedAtUtc,
                    snapshot.Incidents,
                    snapshot.PendingActions,
                    bootBaseline: null,
                    activeRebootMarker: null,
                    lastBootSession: null)
                {
                    WasMigratedFromV1 = true
                };
            }

            var validation = RecoveryStateSnapshotValidator.Validate(snapshot);
            if (!validation.IsValid)
                throw new RecoveryStateCorruptException(
                    "Recovery state file failed invariant validation: " + string.Join(" ", validation.Errors));

            return snapshot;
        }
        catch (RecoveryStateCorruptException)
        {
            throw;
        }
        catch (JsonException exception)
        {
            throw new RecoveryStateCorruptException("Recovery state file contains invalid JSON.", exception);
        }
        catch (NotSupportedException exception)
        {
            throw new RecoveryStateCorruptException("Recovery state file uses an unsupported serialization shape.", exception);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            throw new RecoveryStateCorruptException("Recovery state file contains an invalid object structure.", exception);
        }
    }
}
