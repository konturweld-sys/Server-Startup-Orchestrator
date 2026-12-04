using System.ServiceProcess;
using ServerStartupOrchestrator.Core.Domain;

namespace ServerStartupOrchestrator.Worker.Services;

public sealed class WindowsServiceControllerClientFactory : IServiceControllerClientFactory
{
    public IServiceControllerClient Create(string serviceName) =>
        new WindowsServiceControllerClient(serviceName);
}

internal sealed class WindowsServiceControllerClient : IServiceControllerClient
{
    private readonly ServiceController _controller;

    public WindowsServiceControllerClient(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        _controller = new ServiceController(serviceName);
    }

    public ServiceStatus Status
    {
        get
        {
            _controller.Refresh();
            return _controller.Status switch
            {
                ServiceControllerStatus.Stopped => ServiceStatus.Stopped,
                ServiceControllerStatus.StartPending => ServiceStatus.StartPending,
                ServiceControllerStatus.StopPending => ServiceStatus.StopPending,
                ServiceControllerStatus.Running => ServiceStatus.Running,
                ServiceControllerStatus.ContinuePending => ServiceStatus.ContinuePending,
                ServiceControllerStatus.PausePending => ServiceStatus.PausePending,
                ServiceControllerStatus.Paused => ServiceStatus.Paused,
                _ => ServiceStatus.Unknown
            };
        }
    }

    public void Start() => _controller.Start();

    public void Dispose() => _controller.Dispose();
}
