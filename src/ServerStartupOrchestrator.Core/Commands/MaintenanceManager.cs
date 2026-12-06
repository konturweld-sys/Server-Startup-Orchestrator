using System.Text.Json;

namespace ServerStartupOrchestrator.Core.Commands;

public sealed record MaintenanceEntry(
    string ComponentId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed record MaintenanceStateSnapshot(
    int SchemaVersion,
    long Generation,
    DateTimeOffset SavedAtUtc,
    IReadOnlyDictionary<string, MaintenanceEntry> Entries)
{
    public const int CurrentSchemaVersion = 1;

    public static MaintenanceStateSnapshot Empty(DateTimeOffset nowUtc) =>
        new(CurrentSchemaVersion, 0, nowUtc,
            new Dictionary<string, MaintenanceEntry>(StringComparer.OrdinalIgnoreCase));
}

public sealed record MaintenanceOperationResult(bool Succeeded, string Message, long? Generation);

public interface IMaintenanceStateStore
{
    ValueTask<MaintenanceStateSnapshot?> LoadAsync(CancellationToken cancellationToken);
    ValueTask SaveAsync(
        MaintenanceStateSnapshot snapshot,
        long expectedGeneration,
        CancellationToken cancellationToken);
}

/// <summary>
/// Durable maintenance overrides, stored separately from recovery incidents.
/// Writes use generation checks and same-directory atomic replacement.
/// </summary>
public sealed class JsonFileMaintenanceStateStore : IMaintenanceStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly string _path;
    private readonly string _directory;
    private readonly string _lockPath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonFileMaintenanceStateStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _directory = Path.GetDirectoryName(_path)
            ?? throw new ArgumentException("State path must include a directory.", nameof(path));
        _lockPath = _path + ".lock";
    }

    public async ValueTask<MaintenanceStateSnapshot?> LoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await ReadAsync(cancellationToken).ConfigureAwait(false);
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

    public async ValueTask SaveAsync(
        MaintenanceStateSnapshot snapshot,
        long expectedGeneration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (expectedGeneration < 0 || snapshot.Generation != checked(expectedGeneration + 1))
            throw new ArgumentOutOfRangeException(nameof(expectedGeneration));
        Validate(snapshot);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? temporaryPath = null;
        try
        {
            Directory.CreateDirectory(_directory);
            await using var processLock = new FileStream(
                _lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 1, FileOptions.WriteThrough);

            MaintenanceStateSnapshot? current;
            try { current = await ReadAsync(cancellationToken).ConfigureAwait(false); }
            catch (FileNotFoundException) { current = null; }
            catch (DirectoryNotFoundException) { current = null; }

            var actualGeneration = current?.Generation ?? 0;
            if (actualGeneration != expectedGeneration)
                throw new InvalidOperationException(
                    $"Maintenance state generation conflict: expected {expectedGeneration}, actual {actualGeneration}.");

            temporaryPath = Path.Combine(_directory,
                $".{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
            await using (var output = new FileStream(
                temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                16 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(output, snapshot, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(_path))
                File.Replace(temporaryPath, _path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else
                File.Move(temporaryPath, _path);
            temporaryPath = null;
        }
        finally
        {
            try
            {
                if (temporaryPath is not null && File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            finally { _gate.Release(); }
        }
    }

    private async ValueTask<MaintenanceStateSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var input = new FileStream(
                _path, FileMode.Open, FileAccess.Read, FileShare.Read,
                16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var snapshot = await JsonSerializer.DeserializeAsync<MaintenanceStateSnapshot>(
                input, JsonOptions, cancellationToken).ConfigureAwait(false);
            if (snapshot is null)
                throw new InvalidDataException("Maintenance state file is empty.");
            Validate(snapshot);
            return snapshot;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Maintenance state file contains invalid JSON.", exception);
        }
    }

    internal static void Validate(MaintenanceStateSnapshot snapshot)
    {
        if (snapshot.SchemaVersion != MaintenanceStateSnapshot.CurrentSchemaVersion ||
            snapshot.Generation < 0 || snapshot.SavedAtUtc.Offset != TimeSpan.Zero ||
            snapshot.Entries is null)
            throw new InvalidDataException("Maintenance state header is invalid.");

        foreach (var (key, entry) in snapshot.Entries)
        {
            if (!RecoveryComponentIdIsValid(key) || entry is null ||
                !string.Equals(key, entry.ComponentId, StringComparison.OrdinalIgnoreCase) ||
                entry.StartedAtUtc.Offset != TimeSpan.Zero ||
                entry.ExpiresAtUtc.Offset != TimeSpan.Zero ||
                entry.ExpiresAtUtc <= entry.StartedAtUtc ||
                entry.StartedAtUtc > snapshot.SavedAtUtc)
                throw new InvalidDataException($"Maintenance state entry '{key}' is invalid.");
        }
    }

    private static bool RecoveryComponentIdIsValid(string id)
    {
        if (string.IsNullOrEmpty(id) || id[0] == '-' || id[^1] == '-') return false;
        var previousSeparator = false;
        foreach (var character in id)
        {
            var separator = character == '-';
            if (!separator && !((character >= 'a' && character <= 'z') || (character >= '0' && character <= '9')))
                return false;
            if (separator && previousSeparator) return false;
            previousSeparator = separator;
        }
        return true;
    }
}

/// <summary>
/// Coordinates time-limited maintenance overrides. The durable write completes
/// before a new state is published to the watchdog and Telegram command handler.
/// </summary>
public sealed class MaintenanceManager
{
    public const int DefaultMaximumDurationMinutes = 1440;

    private readonly IMaintenanceStateStore _store;
    private readonly HashSet<string> _componentIds;
    private readonly int _maximumDurationMinutes;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private MaintenanceStateSnapshot? _state;

    public MaintenanceManager(
        IMaintenanceStateStore store,
        IEnumerable<string> componentIds,
        int maximumDurationMinutes = DefaultMaximumDurationMinutes,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentNullException.ThrowIfNull(componentIds);
        _componentIds = new HashSet<string>(componentIds, StringComparer.OrdinalIgnoreCase);
        if (_componentIds.Count == 0 || _componentIds.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("At least one valid component ID is required.", nameof(componentIds));
        if (maximumDurationMinutes < 1 || maximumDurationMinutes > 10080)
            throw new ArgumentOutOfRangeException(nameof(maximumDurationMinutes));
        _maximumDurationMinutes = maximumDurationMinutes;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        var loaded = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (loaded is null)
        {
            var now = _timeProvider.GetUtcNow().ToUniversalTime();
            Volatile.Write(ref _state, MaintenanceStateSnapshot.Empty(now));
            return;
        }

        JsonFileMaintenanceStateStore.Validate(loaded);
        if (loaded.Entries.Keys.Any(id => !_componentIds.Contains(id)))
            throw new InvalidDataException("Maintenance state references a component absent from the current registry.");
        Volatile.Write(ref _state, loaded);
    }

    public IReadOnlyList<MaintenanceEntry> GetActiveEntries()
    {
        var state = Volatile.Read(ref _state)
            ?? throw new InvalidOperationException("Maintenance manager has not been initialized.");
        var now = _timeProvider.GetUtcNow().ToUniversalTime();
        return state.Entries.Values
            .Where(entry => entry.ExpiresAtUtc > now)
            .OrderBy(entry => entry.ComponentId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlySet<string> GetActiveComponentIds() =>
        new HashSet<string>(GetActiveEntries().Select(entry => entry.ComponentId),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Serializes a potential SCM start against maintenance changes. If this method
    /// enters first, the maintenance command is not acknowledged until the start
    /// attempt finishes; if maintenance enters first, the action is suppressed.
    /// </summary>
    public async ValueTask<bool> ExecuteIfNotActiveAsync(
        string componentId,
        Func<CancellationToken, ValueTask> action,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(componentId);
        ArgumentNullException.ThrowIfNull(action);
        if (!_componentIds.Contains(componentId))
            throw new ArgumentException("Unknown component ID.", nameof(componentId));

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = Volatile.Read(ref _state)
                ?? throw new InvalidOperationException("Maintenance manager has not been initialized.");
            var now = _timeProvider.GetUtcNow().ToUniversalTime();
            if (state.Entries.TryGetValue(componentId, out var entry) && entry.ExpiresAtUtc > now)
                return false;

            await action(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally { _writeGate.Release(); }
    }

    public async ValueTask<MaintenanceOperationResult> EnableAsync(
        IReadOnlyCollection<string> componentIds,
        int minutes,
        CancellationToken cancellationToken)
    {
        if (minutes < 1 || minutes > _maximumDurationMinutes)
            return Failure($"Допустимая продолжительность обслуживания: от 1 до {_maximumDurationMinutes} минут.");
        var ids = ValidateIds(componentIds);
        if (ids is null) return Failure("Указан неизвестный компонент. Используйте /maintenance list.");

        return await UpdateAsync(current =>
        {
            var now = _timeProvider.GetUtcNow().ToUniversalTime();
            if (now < current.SavedAtUtc) now = current.SavedAtUtc;
            var entries = current.Entries.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
                entries[id] = new MaintenanceEntry(id, now, now.AddMinutes(minutes));
            return new MaintenanceStateSnapshot(
                MaintenanceStateSnapshot.CurrentSchemaVersion,
                checked(current.Generation + 1), now, entries);
        }, $"Режим обслуживания включён на {minutes} мин. Компоненты: {string.Join(", ", ids)}.",
        cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<MaintenanceOperationResult> DisableAsync(
        IReadOnlyCollection<string> componentIds,
        CancellationToken cancellationToken)
    {
        var ids = ValidateIds(componentIds);
        if (ids is null) return Failure("Указан неизвестный компонент. Используйте /maintenance list.");

        return await UpdateAsync(current =>
        {
            var entries = current.Entries.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            var removed = ids.Any(entries.Remove);
            if (!removed) return current;
            var now = _timeProvider.GetUtcNow().ToUniversalTime();
            if (now < current.SavedAtUtc) now = current.SavedAtUtc;
            return new MaintenanceStateSnapshot(
                MaintenanceStateSnapshot.CurrentSchemaVersion,
                checked(current.Generation + 1), now, entries);
        }, $"Режим обслуживания завершён для: {string.Join(", ", ids)}.",
        cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<string> GetAllComponentIds() =>
        _componentIds.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray();

    private async ValueTask<MaintenanceOperationResult> UpdateAsync(
        Func<MaintenanceStateSnapshot, MaintenanceStateSnapshot> update,
        string successMessage,
        CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = Volatile.Read(ref _state);
            if (current is null) return Failure("Хранилище обслуживания ещё не инициализировано.");
            var next = update(current);
            if (ReferenceEquals(next, current))
                return new MaintenanceOperationResult(true, "Активное обслуживание для указанных компонентов отсутствует.", current.Generation);

            JsonFileMaintenanceStateStore.Validate(next);
            try
            {
                await _store.SaveAsync(next, current.Generation, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return Failure("Не удалось сохранить режим обслуживания; состояние не изменено. " + exception.Message);
            }

            Volatile.Write(ref _state, next);
            return new MaintenanceOperationResult(true, successMessage, next.Generation);
        }
        finally { _writeGate.Release(); }
    }

    private string[]? ValidateIds(IReadOnlyCollection<string> ids)
    {
        if (ids is null || ids.Count == 0) return null;
        var normalized = ids.Select(id => id?.Trim() ?? string.Empty).ToArray();
        if (normalized.Any(id => !_componentIds.Contains(id))) return null;
        return normalized.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static MaintenanceOperationResult Failure(string message) => new(false, message, null);
}
