using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Probes;

namespace ServerStartupOrchestrator.Worker.Probes;

/// <summary>
/// Confirms that the configured process owns at least one listening IPv4 TCP
/// socket in the configured inclusive port range.
/// </summary>
public sealed class ProcessPortCorrelationProbe(
    string processName,
    int minimumPort,
    int maximumPort,
    string probeId) : TimedReadinessProbe(probeId)
{
    private readonly string _processName = Path.GetFileNameWithoutExtension(processName);

    protected override Task<(ReadinessStatus, ProbeFailureKind, bool, string)> ExecuteCoreAsync(
        ProbeContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (minimumPort is < 1 or > 65535 || maximumPort < minimumPort || maximumPort > 65535)
            return Task.FromResult((ReadinessStatus.Unknown, ProbeFailureKind.ConfigurationInvalid, false,
                "TCP port range is invalid."));

        var processes = Process.GetProcessesByName(_processName);
        try
        {
            var processIds = processes.Where(process => !process.HasExited)
                .Select(process => (uint)process.Id)
                .ToHashSet();
            if (processIds.Count == 0)
                return Task.FromResult((ReadinessStatus.NotReady, ProbeFailureKind.ExecutableMissing, true,
                    $"Process '{_processName}' is not running."));

            var listeners = ReadListeningTcpRows();
            var match = listeners.Any(row => row.State == TcpStateListen &&
                processIds.Contains(row.OwningPid) &&
                DecodePort(row.LocalPort) >= minimumPort &&
                DecodePort(row.LocalPort) <= maximumPort);

            return Task.FromResult(match
                ? (ReadinessStatus.Ready, ProbeFailureKind.None, false,
                    $"Process '{_processName}' owns a TCP listener in port range {minimumPort}-{maximumPort}.")
                : (ReadinessStatus.NotReady, ProbeFailureKind.EndpointUnreachable, true,
                    $"Process '{_processName}' has no TCP listener in port range {minimumPort}-{maximumPort}."));
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    private static IReadOnlyList<MibTcpRowOwnerPid> ReadListeningTcpRows()
    {
        const int addressFamilyIpv4 = 2;
        const int tcpTableOwnerPidAll = 5;
        const uint insufficientBuffer = 122;
        var size = 0;
        var result = GetExtendedTcpTable(IntPtr.Zero, ref size, true,
            addressFamilyIpv4, tcpTableOwnerPidAll, 0);
        if (result != insufficientBuffer && result != 0)
            throw new Win32Exception((int)result);

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            result = GetExtendedTcpTable(buffer, ref size, true,
                addressFamilyIpv4, tcpTableOwnerPidAll, 0);
            if (result != 0)
                throw new Win32Exception((int)result);

            var count = Marshal.ReadInt32(buffer);
            var rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            var rows = new List<MibTcpRowOwnerPid>(count);
            for (var index = 0; index < count; index++)
            {
                var rowPointer = IntPtr.Add(buffer, sizeof(uint) + index * rowSize);
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPointer);
                if (row.State == TcpStateListen)
                    rows.Add(row);
            }
            return rows;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static int DecodePort(uint networkOrderPort)
    {
        var value = (ushort)(networkOrderPort & 0xFFFF);
        return BitConverter.IsLittleEndian ? System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(value) : value;
    }

    private const uint TcpStateListen = 2;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr tcpTable,
        ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool order,
        int addressFamily,
        int tableClass,
        uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddress;
        public uint LocalPort;
        public uint RemoteAddress;
        public uint RemotePort;
        public uint OwningPid;
    }
}
