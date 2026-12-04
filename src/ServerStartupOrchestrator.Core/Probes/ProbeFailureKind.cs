namespace ServerStartupOrchestrator.Core.Probes;

public enum ProbeFailureKind
{
    None = 0,
    ServiceStopped = 1,
    ServicePending = 2,
    EndpointRefused = 3,
    EndpointUnreachable = 4,
    ApplicationUnhealthy = 5,
    AuthenticationFailed = 6,
    AuthorizationDenied = 7,
    Timeout = 8,
    ExecutableMissing = 9,
    InvalidResponse = 10,
    ConfigurationInvalid = 11,
    DependencyUnavailable = 12,
    ProbeError = 13
}
