using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ServerStartupOrchestrator.Core.Runtime;
using ServerStartupOrchestrator.Core.Commands;
using ServerStartupOrchestrator.Core.Scheduling;
using ServerStartupOrchestrator.Worker;
using ServerStartupOrchestrator.Worker.Boot;
using ServerStartupOrchestrator.Worker.Load;
using ServerStartupOrchestrator.Worker.Notifications;
using ServerStartupOrchestrator.Worker.Probes;
using ServerStartupOrchestrator.Worker.Services;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "ServerStartupOrchestrator";
});
builder.Services.AddSingleton<ISystemBootSnapshotProvider, WindowsBootInfoProvider>();
builder.Services.AddSingleton<RuntimeStatusSnapshotProvider>();
builder.Services.AddSingleton<IRuntimeStatusProvider>(services => services.GetRequiredService<RuntimeStatusSnapshotProvider>());
builder.Services.AddSingleton<IServiceControllerClientFactory, WindowsServiceControllerClientFactory>();
builder.Services.AddHttpClient("readiness");
builder.Services.AddSingleton<ReadinessProbeFactory>();
builder.Services.AddSingleton<WindowsPerformanceLoadProvider>();
builder.Services.AddSingleton<IServerLoadProvider>(services =>
    services.GetRequiredService<WindowsPerformanceLoadProvider>());
builder.Services.AddHostedService<OrchestratorWorker>();

using var host = builder.Build();

if (args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
{
    await WindowsAdapterSelfTests.RunAsync();
    await WindowsServiceAdapterSelfTests.RunAsync();
    await WindowsOutboxSelfTests.RunAsync(host.Services, host.Services.GetRequiredService<ILoggerFactory>());
    var hostedServices = host.Services.GetServices<IHostedService>();
    if (!hostedServices.Any(service => service is OrchestratorWorker))
        throw new InvalidOperationException("The Windows Worker Service was not registered.");

    var statusProvider = host.Services.GetRequiredService<IRuntimeStatusProvider>();
    if (!ReferenceEquals(statusProvider, host.Services.GetRequiredService<RuntimeStatusSnapshotProvider>()))
        throw new InvalidOperationException("Runtime status provider must be registered as a singleton.");
    if (new RuntimeStatusSnapshotProvider().GetCurrentSnapshot() is not null)
        throw new InvalidOperationException("A new runtime status provider must start without a published tick.");

    using (var disabledListener = new TelegramCommandListener(
        null, null, false, TimeSpan.FromSeconds(10), null,
        host.Services.GetRequiredService<ILogger<TelegramCommandListener>>()))
    {
        await disabledListener.StartAsync(CancellationToken.None);
        await disabledListener.StopAsync(CancellationToken.None);
    }

    if (typeof(OrchestratorRuntimeLoop).Assembly.GetName().Name != "ServerStartupOrchestrator.Core")
        throw new InvalidOperationException("The platform-neutral Core assembly is not referenced.");

    var boot = host.Services.GetRequiredService<ISystemBootSnapshotProvider>();
    var bootSnapshot = await boot.GetSnapshotAsync(CancellationToken.None);
    if (!bootSnapshot.IsReliable || string.IsNullOrWhiteSpace(bootSnapshot.CurrentBootId) ||
        bootSnapshot.CurrentBootTimeUtc is null ||
        bootSnapshot.CurrentBootTimeUtc > bootSnapshot.CurrentUtcNow)
        throw new InvalidOperationException("Windows boot evidence did not pass the fail-closed smoke test.");

    var loadProvider = host.Services.GetRequiredService<IServerLoadProvider>();
    var samples = await loadProvider.GetWindowAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
    if (samples.Count == 0)
        throw new InvalidOperationException("Windows performance provider did not return a sample or Unknown result.");

    Console.WriteLine("Worker host, Windows boot/load adapters, Windows service adapter, readiness probes, runtime status DI, disabled Telegram listener, durable Outbox, redaction, quarantine, and Telegram acknowledgement smoke tests passed.");
    return;
}

await host.RunAsync();
