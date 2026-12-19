using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Download.Shared.Advanced;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.SoundCloud;
using DeezSpoTag.Services.Download.Soulseek;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Runtime;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Services.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Services.Download.Shared;

/// <summary>
/// Service registration extensions for deezspotag queue system
/// Phase 4 Implementation: Advanced features and performance optimization
/// </summary>
public static class DeezSpoTagServiceExtensions
{
    /// <summary>
    /// Add deezspotag queue services to the service collection
    /// </summary>
    public static IServiceCollection AddDeezSpoTagQueue(this IServiceCollection services)
    {
        services.TryAddSingleton<BackgroundWorkCoordinator>();
        services.AddSingleton<DownloadQueueWakeSignal>();
        services.AddSingleton<DownloadQueueRepository>();
        services.AddSingleton<DownloadStagingCleanupService>();
        services.AddSingleton<DownloadQueueRecoveryRuntime>();
        services.AddSingleton<DownloadQueueRecoveryService>();
        services.TryAddSingleton<IDownloadTagSettingsResolver, NullDownloadTagSettingsResolver>();
        services.AddSingleton<PostDownloadTaskScheduler>();
        services.AddSingleton<IPostDownloadTaskScheduler>(sp => sp.GetRequiredService<PostDownloadTaskScheduler>());

        // Settings service
        // PHASE 3: Enhanced settings service with complete deezspotag configuration
        //
        // The genre-normalization preferences are supplied by Genre Intelligence, so
        // the settings service is constructed with that provider when one is
        // registered. It is resolved lazily because this extension method also runs
        // in hosts that do not register a library database.
        services.AddSingleton<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>(provider =>
        {
            var logger = provider.GetRequiredService<ILogger<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>>();
            var genreNormalization = provider.GetService<DeezSpoTag.Services.Genre.GenreNormalizationProvider>();
            var dataProtectionProvider = provider.GetService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
            return new DeezSpoTag.Services.Settings.DeezSpoTagSettingsService(logger, genreNormalization, dataProtectionProvider);
        });
        services.AddSingleton<ISettingsService>(provider => provider.GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>());

        // Concurrency limit service for account-based download limits
        services.AddSingleton<ConcurrencyLimitService>();

        // Core deezspotag services - singleton to keep a single shared queue processor
        services.AddSingleton<IDeezSpoTagAppFactory, DeezSpoTagAppFactory>();
        services.AddSingleton<DeezSpoTagApp>(provider =>
        {
            var factory = provider.GetRequiredService<IDeezSpoTagAppFactory>();
            return factory.CreateDeezSpoTagApp(provider);
        });

        // Bitrate selection service (moved to Download.Utils)
        services.AddScoped<DeezSpoTag.Services.Download.Utils.BitrateSelector>();
        services.AddSingleton<EngineProcessorCommonDependencies>();

        services.AddScoped<CommandExecutionService>();
        services.AddScoped<DeezSpoTagLoggingService>();

        // Phase 4: Advanced features and performance optimization
        // PHASE 4: Advanced features and performance optimization - COMPLETED
        services.AddSingleton<DeezSpoTag.Services.Download.Shared.Advanced.AdvancedConcurrencyManager>();
        services.AddSingleton<DeezSpoTag.Services.Download.Shared.Performance.PerformanceOptimizationService>();
        services.AddScoped<DeezSpoTag.Services.Download.Shared.Validation.DeezSpoTagIntegrationValidator>();
        services.AddScoped<EnhancedQueuePersistenceService>(provider =>
        {
            var logger = provider.GetRequiredService<ILogger<EnhancedQueuePersistenceService>>();
            var configFolder = Path.Join(
                AppDataPathResolver.ResolveDataRootOrDefault(AppDataPathResolver.GetDefaultWorkersDataDir()),
                "deezspotag");
            return new EnhancedQueuePersistenceService(logger, configFolder);
        });
        // Async queue processor factory
        services.AddTransient(typeof(AsyncQueueProcessor<>));

        // CRITICAL FIX: Use basic listener here - SignalR listener will be registered in Web project
        // NOTE: IDeezSpoTagListener is registered in the Web project as SignalRDeezSpoTagListener

        // Unified queue processor is the single download path.

        // Unified queue processor handles all engines.
        services.AddScoped<DeezSpoTag.Services.Download.Deezer.DeezerEngineProcessor>();
        services.AddScoped<IQueueEngineProcessor, DeezSpoTag.Services.Download.Deezer.DeezerEngineProcessor>();
        services.AddScoped<IQueueEngineProcessor, DeezSpoTag.Services.Download.Apple.AppleEngineProcessor>();
        services.AddScoped<IQueueEngineProcessor, DeezSpoTag.Services.Download.Qobuz.QobuzEngineProcessor>();
        services.AddScoped<IQueueEngineProcessor, DeezSpoTag.Services.Download.Tidal.TidalEngineProcessor>();
        services.AddScoped<IQueueEngineProcessor, DeezSpoTag.Services.Download.Amazon.AmazonEngineProcessor>();

        // The Soulseek services are registered here, next to the processor that needs them, so that every host
        // calling AddDeezSpoTagQueue can satisfy it. A host that owns the slskd credential store overrides the
        // credential provider and the realtime publisher afterwards.
        services.AddSoulseekDownloadEngine();
        services.AddScoped<IQueueEngineProcessor, DeezSpoTag.Services.Download.Soulseek.SoulseekEngineProcessor>();

        // SoundCloud is registered the same way, for the same reason: every host that runs the queue has to be
        // able to resolve it. A host that owns the protected credential store overrides the credential
        // provider afterwards; without one it keeps public-only operation.
        services.AddSoundCloudDownloadEngine();
        services.AddScoped<IQueueEngineProcessor, DeezSpoTag.Services.Download.SoundCloud.SoundCloudEngineProcessor>();

        return services;
    }
}


/// <summary>
/// Background service for deezspotag queue processing
/// </summary>
public class DeezSpoTagQueueBackgroundService : Microsoft.Extensions.Hosting.BackgroundService
{
    private static readonly TimeSpan RecoveryPollInterval = TimeSpan.FromMinutes(1);
    private readonly ILogger<DeezSpoTagQueueBackgroundService> _logger;
    private readonly DeezSpoTagApp _deezSpoTagApp;
    private readonly DownloadQueueRecoveryService _recoveryService;
    private readonly BackgroundWorkCoordinator _workCoordinator;
    private readonly IDownloadQueueExecutionGate _executionGate;
    private readonly DownloadQueueWakeSignal _queueWakeSignal;
    private readonly IReadOnlyList<IQueueMaintenanceTask> _maintenanceTasks;
    private string? _lastGateReasonCode;

    public DeezSpoTagQueueBackgroundService(
        DeezSpoTagApp deezSpoTagApp,
        DownloadQueueRecoveryService recoveryService,
        BackgroundWorkCoordinator workCoordinator,
        IDownloadQueueExecutionGate executionGate,
        DownloadQueueWakeSignal queueWakeSignal,
        IEnumerable<IQueueMaintenanceTask> maintenanceTasks,
        ILogger<DeezSpoTagQueueBackgroundService> logger)
    {
        _deezSpoTagApp = deezSpoTagApp;
        _recoveryService = recoveryService;
        _workCoordinator = workCoordinator;
        _executionGate = executionGate;
        _queueWakeSignal = queueWakeSignal;
        _maintenanceTasks = maintenanceTasks.ToList();
        _logger = logger;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        return QueueProcessingLoop.RunAsync(
            "DeezSpoTag",
            async token =>
            {
                await _workCoordinator.WaitForStartupGraceAsync(token);

                // Reclaiming abandoned rows is housekeeping, not new work, so it runs whether or not the app
                // has decided to start another download. It used to sit behind the gate, and that coupling is
                // what let a stall outlive the code that could clear it: the only thing that can mark a
                // stalled item is this sweep, and the sweep was skipped for exactly as long as the reason the
                // app was not downloading held. An enrichment job that never finished therefore froze every
                // stalled transfer in the queue at its last reported progress, with no row and no history.
                await _recoveryService.RecoverStaleRunningTasksAsync(token);

                var gateDecision = await _executionGate.EvaluateDownloadExecutionAsync(token);
                if (!gateDecision.Allowed)
                {
                    LogGateTransition(gateDecision, queuedCount: null);
                    return;
                }

                // Engine housekeeping rides the existing loop rather than a per-engine worker, so an engine can
                // prune its own stale state without adding a hosted service.
                await RunMaintenanceTasksAsync(token);

                var queuedCount = await _deezSpoTagApp.GetQueuedCountAsync();
                LogGateTransition(gateDecision, queuedCount);
                if (queuedCount > 0)
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("Background service checking queue - {QueueCount} items pending", queuedCount);                    }
                    try
                    {
                        await _deezSpoTagApp.EnsureQueueProcessorRunningAsync();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogError(ex, "Error starting queue processor from background service");
                    }
                }
            },
            _logger,
            RecoveryPollInterval,
            _queueWakeSignal,
            stoppingToken);
    }

    private async Task RunMaintenanceTasksAsync(CancellationToken cancellationToken)
    {
        foreach (var task in _maintenanceTasks)
        {
            try
            {
                await task.RunAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Housekeeping must never be able to stop downloads from being processed.
                _logger.LogWarning(ex, "Queue maintenance task for {Engine} failed.", task.Engine);
            }
        }
    }

    private void LogGateTransition(DownloadQueueExecutionDecision decision, int? queuedCount)
    {
        if (string.Equals(_lastGateReasonCode, decision.ReasonCode, StringComparison.Ordinal))
        {
            return;
        }

        var previousReasonCode = _lastGateReasonCode;
        _lastGateReasonCode = decision.ReasonCode;
        if (!decision.Allowed)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Download queue gate closed. reason={ReasonCode}, message={Message}",
                    decision.ReasonCode,
                    decision.Message);
            }

            return;
        }

        if (!string.IsNullOrWhiteSpace(previousReasonCode) && _logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Download queue gate opened. previousReason={PreviousReasonCode}, queued={QueuedCount}",
                previousReasonCode,
                queuedCount ?? 0);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Skipping queue clear on shutdown; queue persists until user clears it");
        await base.StopAsync(cancellationToken);
    }
}

/// <summary>
/// Factory interface for creating DeezSpoTagApp instances
/// </summary>
public interface IDeezSpoTagAppFactory
{
    DeezSpoTagApp CreateDeezSpoTagApp(IServiceProvider serviceProvider);
}

/// <summary>
/// Factory implementation for creating DeezSpoTagApp instances with proper service provider handling
/// </summary>
public class DeezSpoTagAppFactory : IDeezSpoTagAppFactory
{
    private readonly IServiceProvider _rootServiceProvider;

    public DeezSpoTagAppFactory(IServiceProvider rootServiceProvider)
    {
        _rootServiceProvider = rootServiceProvider;
    }

    public DeezSpoTagApp CreateDeezSpoTagApp(IServiceProvider serviceProvider)
    {
        var logger = serviceProvider.GetRequiredService<ILogger<DeezSpoTagApp>>();
        var settingsService = serviceProvider.GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>();
        var listener = serviceProvider.GetRequiredService<IDeezSpoTagListener>();
        var retryScheduler = serviceProvider.GetRequiredService<Queue.DownloadRetryScheduler>();
        var queueRepository = serviceProvider.GetRequiredService<DownloadQueueRepository>();
        var cancellationRegistry = serviceProvider.GetRequiredService<DownloadCancellationRegistry>();
        var executionGate = serviceProvider.GetRequiredService<IDownloadQueueExecutionGate>();
        var wakeSignal = serviceProvider.GetRequiredService<DownloadQueueWakeSignal>();
        var dependencies = new DeezSpoTagApp.Dependencies(
            settingsService,
            listener,
            retryScheduler,
            queueRepository,
            cancellationRegistry,
            executionGate,
            wakeSignal);

        // Use the root service provider to avoid disposal issues when creating new scopes
        return new DeezSpoTagApp(
            logger,
            dependencies,
            _rootServiceProvider);
    }
}
