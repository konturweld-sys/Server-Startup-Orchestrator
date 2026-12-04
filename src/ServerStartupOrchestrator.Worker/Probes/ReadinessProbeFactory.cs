using System.Net.Http;
using ServerStartupOrchestrator.Core.Configuration;
using ServerStartupOrchestrator.Core.Probes;
using ServerStartupOrchestrator.Worker.Services;

namespace ServerStartupOrchestrator.Worker.Probes;

/// <summary>Maps validated, code-owned ProbeSet identifiers to concrete probes.</summary>
public sealed class ReadinessProbeFactory(
    IServiceControllerClientFactory controllers,
    IHttpClientFactory httpClientFactory)
{
    public IReadOnlyList<IReadinessProbe> Create(ComponentConfiguration component)
    {
        var probes = new List<IReadinessProbe>();
        foreach (var id in component.ProbeSet)
        {
            switch (id)
            {
                case "service-running" when component.ServiceName is not null:
                    probes.Add(new ServiceRunningOnlyProbe(controllers, component.ServiceName));
                    break;
                case "process-present" when component.ProcessName is not null:
                    probes.Add(new ProcessExistsProbe(component.ProcessName));
                    break;
                case var processPortId when component.ProcessName is not null &&
                    TryGetProcessPortRange(processPortId, out var minimumPort, out var maximumPort):
                    probes.Add(new ProcessPortCorrelationProbe(
                        component.ProcessName, minimumPort, maximumPort, processPortId));
                    break;
                case "rabbitmq-check-running" when component.TcpHost is not null && component.TcpPort.HasValue:
                    probes.Add(new TcpPortProbe(component.TcpHost, component.TcpPort.Value, id));
                    break;
                case "sql-query" when component.SqlConnectionString is not null || (component.SqlServer is not null && component.SqlDatabase is not null):
                case "sql-dynamic-port" when component.SqlConnectionString is not null || (component.SqlServer is not null && component.SqlInstance is not null):
                    var dataSource = component.SqlInstance is null
                        ? component.SqlServer!
                        : $@"{component.SqlServer}\{component.SqlInstance}";
                    var connectionString = component.SqlConnectionString;
                    if (string.IsNullOrWhiteSpace(connectionString))
                    {
                        var connection = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder
                        {
                            DataSource = dataSource,
                            InitialCatalog = component.SqlDatabase ?? "master",
                            IntegratedSecurity = true,
                            Encrypt = false,
                            TrustServerCertificate = true,
                            ConnectTimeout = 5
                        };
                        connectionString = connection.ConnectionString;
                    }
                    var targetDatabase = component.SqlDatabase ??
                        new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString).InitialCatalog;
                    probes.Add(new SqlQueryProbe(connectionString, targetDatabase, id));
                    break;
                case "http-health" when component.HttpUrl is not null:
                    probes.Add(new HttpEndpointProbe(httpClientFactory.CreateClient("readiness"),
                        new Uri(component.HttpUrl), component.ExpectedHttpStatusCode ?? 200, id));
                    break;
                default:
                    if (TryGetPort(id, out var port))
                        probes.Add(new TcpPortProbe(component.TcpHost ?? "127.0.0.1", port, id));
                    else
                        probes.Add(new UnsupportedProbe(id, $"Probe identifier '{id}' has no registered implementation or required settings."));
                    break;
            }
        }
        return probes;
    }

    private static bool TryGetProcessPortRange(string id, out int minimumPort, out int maximumPort)
    {
        minimumPort = 0;
        maximumPort = 0;
        const string prefix = "process-port-correlation-";
        if (!id.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        var range = id.AsSpan(prefix.Length);
        var separator = range.IndexOf('-');
        if (separator <= 0 || separator == range.Length - 1 ||
            !int.TryParse(range[..separator], out minimumPort) ||
            !int.TryParse(range[(separator + 1)..], out maximumPort))
            return false;

        return minimumPort is > 0 and <= 65535 &&
               maximumPort >= minimumPort && maximumPort <= 65535;
    }

    private static bool TryGetPort(string id, out int port)
    {
        port = 0;
        const string prefix = "tcp-";
        return id.StartsWith(prefix, StringComparison.Ordinal) &&
               int.TryParse(id.AsSpan(prefix.Length), out port) && port is > 0 and <= 65535;
    }

    private sealed class UnsupportedProbe(string id, string reason) : TimedReadinessProbe(id)
    {
        protected override Task<(ServerStartupOrchestrator.Core.Domain.ReadinessStatus,
            ServerStartupOrchestrator.Core.Probes.ProbeFailureKind, bool, string)> ExecuteCoreAsync(
            ProbeContext context, CancellationToken cancellationToken) =>
            Task.FromResult((ServerStartupOrchestrator.Core.Domain.ReadinessStatus.Unknown,
                ServerStartupOrchestrator.Core.Probes.ProbeFailureKind.ConfigurationInvalid, false, reason));
    }
}
