using System.Net.Sockets;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Probes;

namespace ServerStartupOrchestrator.Worker.Probes;

public sealed class TcpPortProbe(string host, int port, string probeId) : TimedReadinessProbe(probeId)
{
    protected override async Task<(ReadinessStatus, ProbeFailureKind, bool, string)> ExecuteCoreAsync(
        ProbeContext context, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
        return (ReadinessStatus.Ready, ProbeFailureKind.None, false, $"TCP endpoint {host}:{port} accepted a connection.");
    }
}
