using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ServerStartupOrchestrator.Core.Notifications;

namespace ServerStartupOrchestrator.Worker.Notifications;

/// <summary>Writes Warning/Critical incidents to the Windows Application log without creating sources.</summary>
public sealed class WindowsEventLogSink(ILogger<WindowsEventLogSink> logger, bool enabled = true)
{
    private const string Source = "ServerStartupOrchestrator";
    private const string FallbackSource = ".NET Runtime";

    public void TryWrite(OrchestratorEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!enabled || item.Severity == OrchestratorEventSeverity.Information)
            return;

        var type = item.Severity == OrchestratorEventSeverity.Critical
            ? EventLogEntryType.Error
            : EventLogEntryType.Warning;
        var message = DiagnosticSecretRedactor.Redact(
            $"[{item.EventCode}] component={item.ComponentId}; state={item.State}; {item.Reason}");

        try
        {
            EventLog.WriteEntry(Source, message, type, item.Severity == OrchestratorEventSeverity.Critical ? 9001 : 9002);
        }
        catch (Exception primaryException)
        {
            try
            {
                EventLog.WriteEntry(FallbackSource, message, type, item.Severity == OrchestratorEventSeverity.Critical ? 9001 : 9002);
            }
            catch (Exception fallbackException)
            {
                logger.LogError("Windows Event Log write failed for {EventCode}; primary={PrimaryType}; fallback={FallbackType}",
                    item.EventCode, primaryException.GetType().Name, fallbackException.GetType().Name);
            }
        }
    }

    public void TryWriteLifecycle(string message, EventLogEntryType type)
    {
        if (!enabled)
            return;
        var safeMessage = DiagnosticSecretRedactor.Redact(message);
        try
        {
            EventLog.WriteEntry(Source, safeMessage, type, 9000);
        }
        catch (Exception exception)
        {
            try { EventLog.WriteEntry(FallbackSource, safeMessage, type, 9000); }
            catch (Exception fallbackException)
            {
                logger.LogError("Windows Event Log lifecycle write failed; primary={PrimaryType}; fallback={FallbackType}",
                    exception.GetType().Name, fallbackException.GetType().Name);
            }
        }
    }
}
