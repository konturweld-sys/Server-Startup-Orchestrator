using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ServerStartupOrchestrator.Core.Runtime;
using ServerStartupOrchestrator.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "ServerStartupOrchestrator";
});
builder.Services.AddHostedService<OrchestratorWorker>();

using var host = builder.Build();

if (args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
{
    var hostedServices = host.Services.GetServices<IHostedService>();
    if (!hostedServices.Any(service => service is OrchestratorWorker))
        throw new InvalidOperationException("The Windows Worker Service was not registered.");

    if (typeof(OrchestratorRuntimeLoop).Assembly.GetName().Name != "ServerStartupOrchestrator.Core")
        throw new InvalidOperationException("The platform-neutral Core assembly is not referenced.");

    Console.WriteLine("Worker host smoke test passed.");
    return;
}

await host.RunAsync();
