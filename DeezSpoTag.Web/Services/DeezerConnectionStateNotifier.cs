using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Web.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

namespace DeezSpoTag.Web.Services;

public sealed class DeezerConnectionStateNotifier : IHostedService
{
    public const string EventName = "deezerConnectionStateChanged";
    public const string PublicDownloadSessionEventName = "publicDownloadSessionStateChanged";

    private readonly DeezerSessionManager _sessionManager;
    private readonly ZarzSignedSessionCoordinator _zarzSessions;
    private readonly IHubContext<CrossDeviceSyncHub> _hubContext;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<DeezerConnectionStateNotifier> _logger;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _pendingRecovery =
        new(StringComparer.OrdinalIgnoreCase);

    public DeezerConnectionStateNotifier(
        DeezerSessionManager sessionManager,
        ZarzSignedSessionCoordinator zarzSessions,
        IHubContext<CrossDeviceSyncHub> hubContext,
        IServiceProvider serviceProvider,
        ILogger<DeezerConnectionStateNotifier> logger)
    {
        _sessionManager = sessionManager;
        _zarzSessions = zarzSessions;
        _hubContext = hubContext;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.ConnectionStateChanged += HandleConnectionStateChanged;
        _zarzSessions.StateChanged += HandlePublicDownloadSessionStateChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.ConnectionStateChanged -= HandleConnectionStateChanged;
        _zarzSessions.StateChanged -= HandlePublicDownloadSessionStateChanged;
        return Task.CompletedTask;
    }

    private void HandleConnectionStateChanged(
        object? sender,
        DeezerConnectionStateChangedEventArgs eventArgs)
    {
        _ = PublishAsync(eventArgs.State);
    }

    private void HandlePublicDownloadSessionStateChanged(
        object? sender,
        ZarzSessionStateChangedEventArgs eventArgs)
    {
        _ = PublishPublicDownloadSessionAsync(eventArgs);
        // The event fires only on usable <-> not-usable transitions. A transition back to
        // usable means the gateway reissued or refreshed the session (silent keep-alive
        // recovery or a completed verification): release the failed rows that were waiting
        // on exactly this provider, without user action. Explicit verifications already
        // release through the controllers; a repeat sweep is idempotent.
        if (eventArgs.IsUsable)
        {
            ScheduleVerificationRecovery(eventArgs.Provider);
        }
    }

    private void ScheduleVerificationRecovery(string provider)
    {
        if (string.IsNullOrWhiteSpace(provider)
            || !DeezSpoTag.Services.Download.PublicApiSessionVerificationStore.TryNormalizeSlug(provider, out _)
            || !_pendingRecovery.TryAdd(provider, 0))
        {
            return;
        }

        _ = RunVerificationRecoveryAsync(provider);
    }

    /// <summary>Test observation for the per-provider coalescing marker; never used in production paths.</summary>
    internal bool RecoveryPendingForTest(string provider) => _pendingRecovery.ContainsKey(provider);

    private async Task RunVerificationRecoveryAsync(string provider)
    {
        try
        {
            await Task.Yield();
            await PublicApiVerificationRetry.OnVerifiedDetailedAsync(
                provider, _serviceProvider, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Public download session recovery sweep failed for {Provider}; the verification epoch is durable and a later sweep resumes it.",
                provider);
        }
        finally
        {
            _pendingRecovery.TryRemove(provider, out _);
        }
    }

    private async Task PublishAsync(DeezerConnectionState state)
    {
        try
        {
            await _hubContext.Clients.All.SendAsync(EventName, new
            {
                state = state.ToString().ToLowerInvariant()
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to publish Deezer connection state transition.");
        }
    }

    private async Task PublishPublicDownloadSessionAsync(ZarzSessionStateChangedEventArgs state)
    {
        try
        {
            await _hubContext.Clients.All.SendAsync(PublicDownloadSessionEventName, new
            {
                provider = state.Provider,
                connected = state.IsUsable,
                verificationRequired = state.VerificationRequired
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to publish public download session state transition.");
        }
    }
}
