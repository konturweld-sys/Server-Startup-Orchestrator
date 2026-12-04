using System.Diagnostics;

namespace ServerStartupOrchestrator.Worker.Load;

/// <summary>Owns the two read-only Windows performance counters.</summary>
public sealed class WindowsPerformanceCounterReader : IPerformanceCounterReader
{
    private PerformanceCounter? _cpu;
    private PerformanceCounter? _disk;
    private bool _disposed;

    public WindowsPerformanceCounterReader()
    {
        ThrowIfDisposed();
        try
        {
            _cpu = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total", readOnly: true);
            _disk = new PerformanceCounter("PhysicalDisk", "Current Disk Queue Length", "_Total", readOnly: true);
        }
        catch
        {
            _cpu?.Dispose();
            _disk?.Dispose();
            _cpu = null;
            _disk = null;
            throw;
        }
    }

    public float ReadCpuUtilityPercent()
    {
        ThrowIfDisposed();
        return (_cpu ?? throw new InvalidOperationException("CPU counter is unavailable.")).NextValue();
    }

    public float ReadDiskQueueLength()
    {
        ThrowIfDisposed();
        return (_disk ?? throw new InvalidOperationException("Disk counter is unavailable.")).NextValue();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cpu?.Dispose();
        _disk?.Dispose();
        _cpu = null;
        _disk = null;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
