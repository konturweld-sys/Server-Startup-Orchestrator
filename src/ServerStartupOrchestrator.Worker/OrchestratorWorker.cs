using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ServerStartupOrchestrator.Core.Configuration;
using ServerStartupOrchestrator.Core.Commands;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Notifications;
using ServerStartupOrchestrator.Core.Persistence;
using ServerStartupOrchestrator.Core.Runtime;
using ServerStartupOrchestrator.Core.Scheduling;
using ServerStartupOrchestrator.Worker.Load;
using ServerStartupOrchestrator.Worker.Notifications;
using ServerStartupOrchestrator.Worker.Probes;
using ServerStartupOrchestrator.Worker.Security;
using ServerStartupOrchestrator.Worker.Services;
using Telegram.Bot;

namespace ServerStartupOrchestrator.Worker;

/// <summary>Loads validated configuration, secures storage, and runs the complete watchdog lifecycle.</summary>
public sealed class OrchestratorWorker(
    IServiceProvider services,
    ILogger<OrchestratorWorker> logger,
    ILoggerFactory loggerFactory,
    string? configurationPathOverride = null) : BackgroundService
{
    private const string DefaultConfigurationPath =
        @"C:\ProgramData\ServerStartupOrchestrator\ServerStartupOrchestrator.ini";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var configurationPath = configurationPathOverride is null
            ? ResolveConfigurationPath(Environment.GetCommandLineArgs())
            : Path.GetFullPath(configurationPathOverride);
        var configurationDirectory = Path.GetDirectoryName(configurationPath)
            ?? throw new InvalidOperationException("Configuration path must include a directory.");
        WindowsEventLogSink? eventLog = null;

        try
        {
            // Protect the configuration directory before reading secret-bearing values.
            DirectoryAclGuard.ApplyAndVerify([configurationDirectory]);
            if (!File.Exists(configurationPath))
                throw new FileNotFoundException("The orchestrator INI configuration file does not exist.", configurationPath);
            DirectoryAclGuard.ApplyAndVerifyFile(configurationPath);

            var source = await File.ReadAllTextAsync(configurationPath, Encoding.UTF8, stoppingToken)
                .ConfigureAwait(false);
            var loaded = IniConfigurationLoader.Load(source);
            if (!loaded.IsValid || loaded.Configuration is null)
                throw new InvalidDataException("INI configuration validation failed: " +
                    string.Join(" ", loaded.Errors.Select(DiagnosticSecretRedactor.Redact)));

            var configuration = ResolveConfigurationPaths(loaded.Configuration, configurationDirectory);
            DirectoryAclGuard.ApplyAndVerify(
            [
                configuration.General.StateDirectory,
                configuration.Telegram.QueueDirectory,
                configuration.Logging.LogDirectory
            ]);

            eventLog = new WindowsEventLogSink(
                loggerFactory.CreateLogger<WindowsEventLogSink>(),
                configuration.Logging.WindowsEventLogEnabled);
            eventLog.TryWriteLifecycle("Server Startup Orchestrator is starting.", EventLogEntryType.Information);

            await RunConfiguredRuntimeAsync(configuration, eventLog, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("Server Startup Orchestrator shutdown was requested.");
        }
        catch (Exception exception)
        {
            Environment.ExitCode = 1;
            logger.LogCritical("Server Startup Orchestrator failed closed ({FailureType}).",
                exception.GetType().Name);
            TryWriteStartupFailure(exception);
            throw;
        }
        finally
        {
            eventLog?.TryWriteLifecycle("Server Startup Orchestrator stopped.", EventLogEntryType.Information);
        }
    }

    private async Task RunConfiguredRuntimeAsync(
        OrchestratorConfiguration configuration,
        WindowsEventLogSink eventLog,
        CancellationToken stoppingToken)
    {
        if (!configuration.General.Enabled)
        {
            eventLog.TryWriteLifecycle("Monitoring is disabled by configuration; no runtime loop was started.", EventLogEntryType.Warning);
            return;
        }

        var stateStore = new JsonFileRecoveryStateStore(
            Path.Combine(configuration.General.StateDirectory, "recovery-state.json"));
        var outbox = new FileSystemOutboxStore(
            configuration.Telegram.QueueDirectory,
            maximumFiles: 2000,
            corruptionReporter: message => eventLog.TryWriteLifecycle(message, EventLogEntryType.Warning));

        var maintenanceManager = new MaintenanceManager(
            new JsonFileMaintenanceStateStore(Path.Combine(
                configuration.General.StateDirectory, "maintenance-state.json")),
            configuration.Components.Select(component => component.Id));
        await maintenanceManager.InitializeAsync(stoppingToken).ConfigureAwait(false);

        var loadProvider = services.GetRequiredService<WindowsPerformanceLoadProvider>();
        var stateInitialization = stateStore.LoadStateAsync(stoppingToken).AsTask();
        var outboxInitialization = outbox.CountAsync(stoppingToken).AsTask();
        var loadWarmUp = loadProvider.GetWindowAsync(
            TimeSpan.FromSeconds(configuration.General.LoadStabilityWindowSeconds), stoppingToken).AsTask();
        await Task.WhenAll(stateInitialization, outboxInitialization, loadWarmUp).ConfigureAwait(false);

        if (stateInitialization.Result.Status is StateLoadStatus.Corrupted or StateLoadStatus.StorageError)
            throw new RecoveryStateCorruptException(
                "Durable recovery state could not be initialized: " + stateInitialization.Result.ErrorDiagnostic);

        var controllerFactory = services.GetRequiredService<IServiceControllerClientFactory>();
        var probeFactory = services.GetRequiredService<ReadinessProbeFactory>();
        var observerAndExecutor = new WindowsServiceExecutorAndObserver(
            configuration.Components, controllerFactory, probeFactory);

        var retryPolicy = new RecoveryAttemptPolicy(
            configuration.General.MaxStartAttempts,
            TimeSpan.FromSeconds(configuration.General.RecoveryDelaySeconds));
        var recovery = new RecoveryStateCoordinator(stateStore);
        var bootCoordinator = new BootReconciliationCoordinator(stateStore);
        var requiredDependencies = configuration.Components.ToDictionary(
            component => component.Id,
            component => (IReadOnlyCollection<string>)component.RequiredDependencies,
            StringComparer.OrdinalIgnoreCase);
        var startup = new StartupReconciliationPipeline(
            bootCoordinator, recovery, observerAndExecutor, retryPolicy, requiredDependencies);

        var sampleInterval = TimeSpan.FromSeconds(configuration.General.LoadSampleIntervalSeconds);
        var stabilityWindow = TimeSpan.FromSeconds(configuration.General.LoadStabilityWindowSeconds);
        var loadPolicy = new LoadStabilityPolicy(
            stabilityWindow,
            Math.Max(2, (int)Math.Ceiling(stabilityWindow.TotalSeconds / sampleInterval.TotalSeconds)),
            configuration.General.CpuThresholdPercent,
            configuration.General.DiskQueueThreshold,
            stabilityWindow + sampleInterval);
        var scheduler = new DagLaunchScheduler(
            recovery, loadProvider, observerAndExecutor, retryPolicy, loadPolicy);

        // Network delivery is decoupled from the Core notification consumer.
        var notificationPolicy = new DiagnosticNotificationPolicy(
            TimeSpan.FromMinutes(configuration.Telegram.RepeatNotificationCooldownMinutes),
            configuration.Telegram.NotificationQueueCapacity,
            int.MaxValue,
            TimeSpan.FromSeconds(5));
        var sink = new DurableDiagnosticEventSink(outbox, eventLog);
        var dispatcher = new DiagnosticNotificationDispatcher(sink, notificationPolicy);
        using var consumerCancellation = new CancellationTokenSource();
        var consumerTask = dispatcher.RunAsync(consumerCancellation.Token);

        using var telegramHttp = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(configuration.Telegram.RequestTimeoutSeconds)
        })
        {
            // Avoid HttpClientFactory URI logging: the Telegram endpoint contains the bot token.
            Timeout = Timeout.InfiniteTimeSpan
        };

        TelegramOutboxSender? telegramSender = null;
        TelegramCommandListener? commandListener = null;
        ITelegramBotClient? telegramClient = null;
        var statusPublisher = services.GetRequiredService<RuntimeStatusSnapshotProvider>();
        var orchestratorStartedAtUtc = DateTimeOffset.UtcNow;
        try
        {
            if (configuration.Telegram.Enabled)
            {
                var token = UnprotectBotToken(configuration.Telegram.EncryptedBotToken!);
                var telegramOptions = new TelegramBotClientOptions(token)
                {
                    RetryThreshold = 0,
                    RetryCount = 1
                };
                // One client instance is shared by durable notification delivery and interactive polling.
                telegramClient = new TelegramBotClient(telegramOptions, telegramHttp);
                telegramSender = new TelegramOutboxSender(
                    outbox,
                    telegramClient,
                    configuration.Telegram.AdminChatId!,
                    TimeSpan.FromSeconds(configuration.Telegram.RequestTimeoutSeconds),
                    loggerFactory.CreateLogger<TelegramOutboxSender>());
                await telegramSender.StartAsync(stoppingToken).ConfigureAwait(false);
            }

            if (configuration.Telegram.EnableInteractiveCommands)
            {
                if (telegramClient is null ||
                    !long.TryParse(configuration.Telegram.AdminChatId, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var adminChatId))
                    throw new InvalidOperationException("Interactive Telegram commands require an enabled bot and numeric AdminChatId.");

                var commandOptions = new BotCommandOptions(
                    adminChatId,
                    new HashSet<long>(configuration.Telegram.AllowedUserIds),
                    configuration.Telegram.CommandRateLimitSeconds,
                    configuration.Telegram.MaxCommandAgeSeconds,
                    configuration.Telegram.MaxRebootMarkerMinutes,
                    configuration.General.DryRun,
                    configuration.General.ActionsEnabled);
                var commandHandler = new BotCommandRouter(
                    commandOptions,
                    statusPublisher,
                    new RebootMarkerCoordinator(stateStore, configuration.Telegram.MaxRebootMarkerMinutes),
                    stateStore,
                    orchestratorStartedAtUtc,
                    maintenanceManager: maintenanceManager);
                commandListener = new TelegramCommandListener(
                    telegramClient,
                    commandHandler,
                    enabled: true,
                    responseTimeout: TimeSpan.FromSeconds(10),
                    pollingErrorSink: message => eventLog.TryWriteLifecycle(message, EventLogEntryType.Warning),
                    loggerFactory.CreateLogger<TelegramCommandListener>());
                await commandListener.StartAsync(stoppingToken).ConfigureAwait(false);
            }

            var runtime = new OrchestratorRuntimeLoop(
                configuration,
                startup,
                services.GetRequiredService<ISystemBootSnapshotProvider>(),
                observerAndExecutor,
                recovery,
                scheduler,
                dispatcher,
                statusPublisher: statusPublisher,
                latestLoadSnapshot: loadProvider.GetLatestSnapshot,
                maintenanceManager: maintenanceManager);

            using var samplerCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var samplerTask = SampleLoadContinuouslyAsync(
                loadProvider,
                TimeSpan.FromSeconds(configuration.General.LoadSampleIntervalSeconds),
                stabilityWindow,
                samplerCancellation.Token);
            try
            {
                await runtime.RunAsync(stoppingToken).ConfigureAwait(false);
            }
            finally
            {
                samplerCancellation.Cancel();
                try { await samplerTask.ConfigureAwait(false); }
                catch (OperationCanceledException) when (samplerCancellation.IsCancellationRequested) { }
            }
        }
        finally
        {
            if (commandListener is not null)
            {
                using var listenerStop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await commandListener.StopAsync(listenerStop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                finally { commandListener.Dispose(); }
            }

            if (telegramSender is not null)
            {
                using var senderStop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await telegramSender.StopAsync(senderStop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                finally { telegramSender.Dispose(); }
            }

            await dispatcher.DisposeAsync().ConfigureAwait(false);
            try
            {
                await consumerTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                consumerCancellation.Cancel();
                try { await consumerTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                logger.LogError("Notification consumer did not drain within the graceful-shutdown window; pending in-memory events may be lost.");
            }
        }
    }

    private static async Task SampleLoadContinuouslyAsync(
        WindowsPerformanceLoadProvider provider,
        TimeSpan sampleInterval,
        TimeSpan sampleWindow,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            _ = await provider.GetWindowAsync(sampleWindow, cancellationToken).ConfigureAwait(false);
            await Task.Delay(sampleInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private static OrchestratorConfiguration ResolveConfigurationPaths(
        OrchestratorConfiguration configuration, string baseDirectory)
    {
        string Resolve(string path) => Path.GetFullPath(
            Path.IsPathRooted(path) ? path : Path.Combine(baseDirectory, path));

        return configuration with
        {
            General = configuration.General with
            {
                StateDirectory = Resolve(configuration.General.StateDirectory)
            },
            Telegram = configuration.Telegram with
            {
                QueueDirectory = Resolve(configuration.Telegram.QueueDirectory)
            },
            Logging = configuration.Logging with
            {
                LogDirectory = Resolve(configuration.Logging.LogDirectory)
            }
        };
    }

    private static string ResolveConfigurationPath(string[] arguments)
    {
        for (var index = 0; index < arguments.Length; index++)
        {
            if (arguments[index].Equals("--config", StringComparison.OrdinalIgnoreCase))
            {
                if (index + 1 >= arguments.Length || string.IsNullOrWhiteSpace(arguments[index + 1]))
                    throw new ArgumentException("--config requires a file path.");
                return Path.GetFullPath(arguments[index + 1]);
            }
        }

        return DefaultConfigurationPath;
    }

    private static string UnprotectBotToken(string encryptedToken)
    {
        try
        {
            var protectedBytes = Convert.FromBase64String(encryptedToken);
            var clearBytes = ProtectedData.Unprotect(
                protectedBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
            try
            {
                var token = Encoding.UTF8.GetString(clearBytes);
                if (string.IsNullOrWhiteSpace(token))
                    throw new CryptographicException("DPAPI decrypted an empty Telegram token.");
                return token;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clearBytes);
            }
        }
        catch (FormatException exception)
        {
            throw new CryptographicException("EncryptedBotToken must contain Base64 DPAPI ciphertext.", exception);
        }
    }

    private void TryWriteStartupFailure(Exception exception)
    {
        var message = DiagnosticSecretRedactor.Redact(
            "Server Startup Orchestrator failed closed: " + exception.Message);
        try { EventLog.WriteEntry("ServerStartupOrchestrator", message, EventLogEntryType.Error, 9001); }
        catch
        {
            try { EventLog.WriteEntry(".NET Runtime", message, EventLogEntryType.Error, 9001); }
            catch { /* Startup failure is also written through the host logger. */ }
        }
    }
}
