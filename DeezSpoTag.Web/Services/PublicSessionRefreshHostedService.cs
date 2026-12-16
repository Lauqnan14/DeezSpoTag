using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Tidal;
using Microsoft.Extensions.DependencyInjection;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// Keeps verified Zarz public download sessions alive without user interaction.
/// Not currently registered in application composition (see Program.cs); retained
/// pending redesign of session renewal and status representation.
///
/// The gateway grants each session a fixed multi-hour TTL and the shared signed-session
/// coordinator only refreshes lazily, inside a signed request, once expiry enters the
/// one-hour refresh skew. Between download batches nothing issues signed requests, so
/// sessions lapsed and the next batch failed verification-required until the user
/// re-verified. This worker ticks the same due-refresh the download path uses: a usable
/// session near expiry is refreshed, an expired verified install is silently
/// re-bootstrapped when the gateway reissues it, and a provider with no stored
/// credentials is left completely alone (no verification challenge is minted for
/// never-verified installs). If the gateway demands a fresh interactive verification,
/// the login panel remains the place to do it.
/// </summary>
public sealed class PublicSessionRefreshHostedService : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(15);

    private readonly IServiceProvider _services;
    private readonly ILogger<PublicSessionRefreshHostedService> _logger;

    public PublicSessionRefreshHostedService(
        IServiceProvider services,
        ILogger<PublicSessionRefreshHostedService> logger)
    {
        _services = services;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        using var timer = new PeriodicTimer(PollInterval);
        do
        {
            await RefreshAllAsync(stoppingToken);
        }
        while (await SafeWaitForNextTickAsync(timer, stoppingToken));
    }

    internal async Task RefreshAllAsync(CancellationToken stoppingToken)
    {
        if (_services.GetService<IAmazonDownloadService>() is { } amazon)
        {
            await RefreshOneAsync("amazon", () => amazon.RefreshPublicDownloadSessionIfDueAsync(stoppingToken), stoppingToken);
        }

        if (_services.GetService<IQobuzDownloadService>() is { } qobuz)
        {
            await RefreshOneAsync("qobuz", () => qobuz.RefreshPublicDownloadSessionIfDueAsync(stoppingToken), stoppingToken);
        }

        if (_services.GetService<TidalDownloadService>() is { } tidal)
        {
            await RefreshOneAsync("tidal", () => tidal.RefreshPublicDownloadSessionIfDueAsync(stoppingToken), stoppingToken);
        }

        if (_services.GetService<IDeezerPublicDownloadService>() is { } deezer)
        {
            await RefreshOneAsync("deezer", () => deezer.RefreshPublicDownloadSessionIfDueAsync(stoppingToken), stoppingToken);
        }
    }

    private async Task RefreshOneAsync(string provider, Func<Task<bool>> refresh, CancellationToken stoppingToken)
    {
        try
        {
            var usable = await refresh();
            if (usable)
            {
                _logger.LogDebug(
                    "Public session keep-alive for {Provider}: usable={Usable}.",
                    provider, usable);
            }
            else
            {
                _logger.LogWarning(
                    "Public session keep-alive for {Provider}: session is not usable; interactive verification may be required.",
                    provider);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogWarning(ex, "Public session keep-alive for {Provider} failed; will retry next tick.", provider);
        }
    }

    private static async Task<bool> SafeWaitForNextTickAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
