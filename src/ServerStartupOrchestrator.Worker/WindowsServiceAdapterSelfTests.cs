using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.ServiceProcess;
using ServerStartupOrchestrator.Core.Configuration;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Persistence;
using ServerStartupOrchestrator.Core.Probes;
using ServerStartupOrchestrator.Worker.Probes;
using ServerStartupOrchestrator.Worker.Services;

namespace ServerStartupOrchestrator.Worker;

internal static class WindowsServiceAdapterSelfTests
{
    public static async Task RunAsync()
    {
        await VerifyRealWindowsServiceReadOnlyAsync().ConfigureAwait(false);
        await VerifyMissingServiceIsUnknownAsync().ConfigureAwait(false);
        await VerifyStartPolicyAllowListAsync().ConfigureAwait(false);
        await VerifyAmbiguousStartTimeoutAsync().ConfigureAwait(false);
        await VerifyStartExceptionIsAmbiguousAsync().ConfigureAwait(false);
        await VerifyTcpProbeAsync().ConfigureAwait(false);
        await VerifyHttpProbeAsync().ConfigureAwait(false);
        await VerifyProcessProbeAsync().ConfigureAwait(false);
    }

    private static async Task VerifyRealWindowsServiceReadOnlyAsync()
    {
        var component = Component("event-log", "EventLog", ManagementPolicy.ObserveOnly, "service-running");
        var controllers = new WindowsServiceControllerClientFactory();
        var http = new TestHttpClientFactory();
        var probes = new ReadinessProbeFactory(controllers, http);
        var observer = new WindowsServiceExecutorAndObserver([component], controllers, probes);
        var fact = await observer.ObserveAsync(component.Id, CancellationToken.None).ConfigureAwait(false);
        if (fact.ServiceStatus != ServiceStatus.Running || fact.Readiness != ReadinessStatus.Ready)
            throw new InvalidOperationException($"EventLog read-only observation failed: {fact.ServiceStatus}/{fact.Readiness}: {fact.Diagnostic}");
    }

    private static async Task VerifyMissingServiceIsUnknownAsync()
    {
        var component = Component("missing-service", "SSO_Service_Does_Not_Exist_93817",
            ManagementPolicy.ObserveOnly, "service-running");
        var controllers = new WindowsServiceControllerClientFactory();
        var observer = new WindowsServiceExecutorAndObserver([component], controllers,
            new ReadinessProbeFactory(controllers, new TestHttpClientFactory()));
        var fact = await observer.ObserveAsync(component.Id, CancellationToken.None).ConfigureAwait(false);
        if (fact.ServiceStatus != ServiceStatus.Unknown)
            throw new InvalidOperationException("Missing Windows service must map to ServiceStatus.Unknown.");
    }

    private static async Task VerifyStartPolicyAllowListAsync()
    {
        var observeOnly = Component("observe-only", "EventLog", ManagementPolicy.ObserveOnly, "service-running");
        var noService = new ComponentConfiguration("process-node", true, ComponentKind.ManagedProcess,
            null, "notepad", [], [], ["process-present"], ManagementPolicy.ObserveOnly,
            null, null, null, null, null, null, null, null, null, null);
        var fake = new FakeControllerFactory(ServiceStatus.Stopped);
        var observer = new WindowsServiceExecutorAndObserver([observeOnly, noService], fake,
            new ReadinessProbeFactory(fake, new TestHttpClientFactory()));

        await ExpectUnauthorizedAsync(() => observer.StartServiceAsync("EventLog", TimeSpan.FromSeconds(1), CancellationToken.None));
        await ExpectUnauthorizedAsync(() => observer.StartServiceAsync("notepad", TimeSpan.FromSeconds(1), CancellationToken.None));
        if (fake.CreateCount != 0)
            throw new InvalidOperationException("Unauthorized Start must be rejected before opening an SCM handle.");
    }

    private static async Task VerifyAmbiguousStartTimeoutAsync()
    {
        var component = Component("authorized", "FakeService", ManagementPolicy.StartIfStopped, "service-running");
        var fake = new FakeControllerFactory(ServiceStatus.Stopped) { StatusAfterStart = ServiceStatus.StartPending };
        var observer = new WindowsServiceExecutorAndObserver([component], fake,
            new ReadinessProbeFactory(fake, new TestHttpClientFactory()));
        try
        {
            await observer.StartServiceAsync("FakeService", TimeSpan.FromMilliseconds(350), CancellationToken.None)
                .ConfigureAwait(false);
            throw new InvalidOperationException("A start that never reaches Running must not be reported as successful.");
        }
        catch (System.TimeoutException)
        {
            if (fake.StartCount != 1 || fake.DisposeCount != 1)
                throw new InvalidOperationException("Ambiguous start timeout did not preserve one Start and dispose its handle.");
        }
    }

    private static async Task VerifyStartExceptionIsAmbiguousAsync()
    {
        var component = Component("authorized-throws", "FakeServiceThrows", ManagementPolicy.StartIfStopped, "service-running");
        var fake = new FakeControllerFactory(ServiceStatus.Stopped) { ThrowOnStart = true };
        var observer = new WindowsServiceExecutorAndObserver([component], fake,
            new ReadinessProbeFactory(fake, new TestHttpClientFactory()));
        try
        {
            await observer.StartServiceAsync("FakeServiceThrows", TimeSpan.FromSeconds(2), CancellationToken.None)
                .ConfigureAwait(false);
            throw new InvalidOperationException("An exception from SCM Start must not be reported as success.");
        }
        catch (System.TimeoutException)
        {
            if (fake.StartCount != 1 || fake.DisposeCount != 1)
                throw new InvalidOperationException("Ambiguous Start exception did not preserve Prepared semantics or dispose the SCM handle.");
        }
    }

    private static async Task VerifyTcpProbeAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        var probe = new TcpPortProbe("127.0.0.1", endpoint.Port, "tcp-smoke");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await probe.ExecuteAsync(new ProbeContext(probe.ProbeId, "tcp-smoke", TimeSpan.FromSeconds(2)), timeout.Token)
            .ConfigureAwait(false);
        if (result.Status != ReadinessStatus.Ready)
            throw new InvalidOperationException("TCP readiness probe failed against a local listener: " + result.Summary);
    }

    private static async Task VerifyHttpProbeAsync()
    {
        using var client = new HttpClient(new FixedStatusHandler(HttpStatusCode.OK));
        var probe = new HttpEndpointProbe(client, new Uri("http://localhost/smoke"), 200);
        var result = await probe.ExecuteAsync(new ProbeContext(probe.ProbeId, "http-smoke", TimeSpan.FromSeconds(2)),
            CancellationToken.None).ConfigureAwait(false);
        if (result.Status != ReadinessStatus.Ready)
            throw new InvalidOperationException("HTTP readiness probe failed against the local test handler.");
    }

    private static async Task VerifyProcessProbeAsync()
    {
        using var child = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -NonInteractive -Command Start-Sleep -Seconds 10",
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not start the process probe fixture.");
        try
        {
            var probe = new ProcessExistsProbe("powershell");
            var result = await probe.ExecuteAsync(new ProbeContext(probe.ProbeId, "process-smoke", TimeSpan.FromSeconds(2)),
                CancellationToken.None).ConfigureAwait(false);
            if (result.Status != ReadinessStatus.Ready)
                throw new InvalidOperationException("ProcessExistsProbe did not find the fixture process: " + result.Summary);
        }
        finally
        {
            if (!child.HasExited)
                child.Kill(entireProcessTree: true);
        }
    }

    private static ComponentConfiguration Component(string id, string service, ManagementPolicy policy, string probe) =>
        new(id, true, ComponentKind.WindowsService, service, null, [], [], [probe], policy,
            5, 5, null, null, null, null, null, null, null, null);

    private static async Task ExpectUnauthorizedAsync(Func<Task> action)
    {
        try { await action().ConfigureAwait(false); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("An unauthorized SCM command was accepted.");
    }

    private sealed class FakeControllerFactory(ServiceStatus initialStatus) : IServiceControllerClientFactory
    {
        public int CreateCount { get; private set; }
        public int StartCount { get; private set; }
        public int DisposeCount { get; private set; }
        public ServiceStatus StatusAfterStart { get; set; } = ServiceStatus.Running;
        public bool ThrowOnStart { get; set; }

        public IServiceControllerClient Create(string serviceName)
        {
            CreateCount++;
            return new FakeController(this, initialStatus);
        }

        private sealed class FakeController(FakeControllerFactory owner, ServiceStatus initial) : IServiceControllerClient
        {
            private ServiceStatus _status = initial;
            public ServiceStatus Status => _status;
            public void Start()
            {
                owner.StartCount++;
                if (owner.ThrowOnStart)
                    throw new InvalidOperationException("Simulated transitional SCM Start exception.");
                _status = owner.StatusAfterStart;
            }
            public void Dispose() => owner.DisposeCount++;
        }
    }

    private sealed class TestHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new FixedStatusHandler(HttpStatusCode.OK));
    }

    private sealed class FixedStatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }
}
