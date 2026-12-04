using System.Net;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Probes;

namespace ServerStartupOrchestrator.Worker.Probes;

public sealed class HttpEndpointProbe(HttpClient client, Uri endpoint, int expectedStatusCode = 200, string probeId = "http-health")
    : TimedReadinessProbe(probeId)
{
    protected override async Task<(ReadinessStatus, ProbeFailureKind, bool, string)> ExecuteCoreAsync(
        ProbeContext context, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        return (response.StatusCode == (HttpStatusCode)expectedStatusCode
            ? (ReadinessStatus.Ready, ProbeFailureKind.None, false, $"HTTP endpoint returned {(int)response.StatusCode}.")
            : (ReadinessStatus.NotReady, ProbeFailureKind.ApplicationUnhealthy, true,
                $"HTTP endpoint returned {(int)response.StatusCode}; expected {expectedStatusCode}."));
    }
}
