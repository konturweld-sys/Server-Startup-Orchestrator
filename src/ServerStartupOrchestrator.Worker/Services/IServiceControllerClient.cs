using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Worker.Services;

public interface IServiceControllerClient : IDisposable
{
    ServiceStatus Status { get; }
    void Start();
}

public interface IServiceControllerClientFactory
{
    IServiceControllerClient Create(string serviceName);
}
