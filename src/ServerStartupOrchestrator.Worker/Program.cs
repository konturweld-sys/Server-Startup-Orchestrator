using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ServerStartupOrchestrator.Core.Runtime;
using ServerStartupOrchestrator.Core.Scheduling;
using ServerStartupOrchestrator.Worker;
using ServerStartupOrchestrator.Worker.Boot;
using ServerStartupOrchestrator.Worker.Load;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "ServerStartupOrchestrator";
});
builder.Services.AddSingleton<ISystemBootSnapshotProvider, WindowsBootInfoProvider>();
builder.Services.AddSingleton<WindowsPerformanceLoadProvider>();
builder.Services.AddSingleton<IServerLoadProvider>(services =>
    services.GetRequiredService<WindowsPerformanceLoadProvider>());
builder.Services.AddHostedService<OrchestratorWorker>();

using var host = builder.Build();

if (args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
{
    await WindowsAdapterSelfTests.RunAsync();
    var hostedServices = host.Services.GetServices<IHostedService>();
    if (!hostedServices.Any(service => service is OrchestratorWorker))
        throw new InvalidOperationException("The Windows Worker Service was not registered.");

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

    Console.WriteLine("Worker host, Windows boot provider, and performance load provider smoke tests passed.");
    return;
}

await host.RunAsync();
