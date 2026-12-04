using System.Collections.Concurrent;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Scheduling;

namespace ServerStartupOrchestrator.Worker.Load;

/// <summary>
/// Samples Windows CPU and physical-disk counters. A new counter pair is warmed
/// before any value is published; any invalid/failed metric makes the whole
/// snapshot Unknown (null values).
/// </summary>
public sealed class WindowsPerformanceLoadProvider : IServerLoadProvider, IDisposable
{
    private static readonly TimeSpan WarmUpDelay = TimeSpan.FromMilliseconds(500);
    private const int MaximumSamples = 4096;

    private readonly Func<IPerformanceCounterReader> _readerFactory;
    private readonly ConcurrentQueue<ServerLoadSnapshot> _samples = new();
    private readonly SemaphoreSlim _sampleLock = new(1, 1);
    private IPerformanceCounterReader? _reader;
    private bool _warmedUp;
    private bool _disposed;

    public WindowsPerformanceLoadProvider()
        : this(() => new WindowsPerformanceCounterReader())
    {
    }

    public WindowsPerformanceLoadProvider(Func<IPerformanceCounterReader> readerFactory)
    {
        _readerFactory = readerFactory ?? throw new ArgumentNullException(nameof(readerFactory));
    }

    public async ValueTask<IReadOnlyList<ServerLoadSnapshot>> GetWindowAsync(
        TimeSpan window,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (window <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(window));

        await _sampleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var now = DateTimeOffset.UtcNow;
            try
            {
                EnsureReader();
                if (!_warmedUp)
                {
                    _ = _reader!.ReadCpuUtilityPercent();
                    _ = _reader.ReadDiskQueueLength();
                    await Task.Delay(WarmUpDelay, cancellationToken).ConfigureAwait(false);
                    var cpuWarm = _reader.ReadCpuUtilityPercent();
                    var diskWarm = _reader.ReadDiskQueueLength();
                    if (!IsValid(cpuWarm, 100) || !IsValid(diskWarm))
                    {
                        ResetReader();
                        AddUnknown(now);
                    }
                    else
                    {
                        _warmedUp = true;
                        AddSample(cpuWarm, diskWarm, now);
                    }
                }
                else
                {
                    var cpu = _reader!.ReadCpuUtilityPercent();
                    var disk = _reader.ReadDiskQueueLength();
                    if (IsValid(cpu, 100) && IsValid(disk))
                        AddSample(cpu, disk, now);
                    else
                    {
                        ResetReader();
                        AddUnknown(now);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is InvalidOperationException or
                UnauthorizedAccessException or System.ComponentModel.Win32Exception or
                IOException or ArgumentException or ObjectDisposedException)
            {
                ResetReader();
                AddUnknown(now);
            }

            var cutoff = DateTimeOffset.UtcNow - window;
            return _samples.Where(sample => sample.TimestampUtc >= cutoff).ToArray();
        }
        finally
        {
            _sampleLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _reader?.Dispose();
        _reader = null;
        _sampleLock.Dispose();
    }

    private void EnsureReader() => _reader ??= _readerFactory();

    private void ResetReader()
    {
        _reader?.Dispose();
        _reader = null;
        _warmedUp = false;
    }

    private void AddSample(float cpu, float disk, DateTimeOffset timestamp) =>
        Add(new ServerLoadSnapshot(cpu, disk, timestamp));

    private void AddUnknown(DateTimeOffset timestamp) =>
        Add(new ServerLoadSnapshot(null, null, timestamp));

    private void Add(ServerLoadSnapshot sample)
    {
        _samples.Enqueue(sample);
        while (_samples.Count > MaximumSamples)
            _samples.TryDequeue(out _);
    }

    private static bool IsValid(float value, float? maximum = null) =>
        float.IsFinite(value) && value >= 0 &&
        (!maximum.HasValue || value <= maximum.Value);
}
