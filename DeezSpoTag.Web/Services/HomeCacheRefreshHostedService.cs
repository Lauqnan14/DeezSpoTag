using DeezSpoTag.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// Revalidates every recently used homepage cache scope once it is older than eight
/// hours, so the page is served from a warm server snapshot instead of waiting for
/// Deezer. A failed refresh keeps the retained payload and retries with a backoff.
/// </summary>
public sealed class HomeCacheRefreshHostedService(
    IServiceScopeFactory scopes,
    ILogger<HomeCacheRefreshHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan TrackingRetention = TimeSpan.FromDays(7);
    private readonly Dictionary<string, DateTimeOffset> _retryAt = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var expired in _retryAt.Where(pair => pair.Value < now).Select(pair => pair.Key).ToArray())
                {
                    _retryAt.Remove(expired);
                }

                foreach (var request in ApiController.HomeRefreshRegistry.Snapshot())
                {
                    if (_retryAt.TryGetValue(request.CacheKey, out var retryAt) && retryAt > now)
                    {
                        continue;
                    }
                    if (ApiController.TryGetHomeCacheAge(request.CacheKey, out var age) && age < ApiController.HomeFreshFor)
                    {
                        continue;
                    }

                    try
                    {
                        await RefreshAsync(request, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                    catch (Exception exception) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(exception) || exception is OperationCanceledException)
                    {
                        // One bad scope must not skip the remaining tracked scopes.
                        _retryAt[request.CacheKey] = DateTimeOffset.UtcNow + RetryAfterFailure;
                        logger.LogWarning(exception, "Homepage cache refresh failed for {CacheKey}.", request.CacheKey);
                        continue;
                    }

                    if (ApiController.TryGetHomeCacheAge(request.CacheKey, out var refreshed) && refreshed < ApiController.HomeFreshFor)
                    {
                        _retryAt.Remove(request.CacheKey);
                    }
                    else
                    {
                        _retryAt[request.CacheKey] = DateTimeOffset.UtcNow + RetryAfterFailure;
                    }
                }

                ApiController.HomeRefreshRegistry.Prune(DateTimeOffset.UtcNow - TrackingRetention);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(exception) || exception is OperationCanceledException)
            {
                logger.LogWarning(exception, "Homepage cache background refresh failed.");
            }

            try { await Task.Delay(ScanInterval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task RefreshAsync(HomeCacheRefreshRequest request, CancellationToken stoppingToken)
    {
        using var scope = scopes.CreateScope();
        var dependencies = scope.ServiceProvider.GetRequiredService<ApiController.ApiControllerDependencies>();
        // The refresh path never reads User or the connection: the tracked scope is passed
        // explicitly, so a synthetic HttpContext is enough for the controller machinery.
        var controller = new ApiController(dependencies)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        deadline.CancelAfter(RefreshTimeout);
        await controller.RefreshHomeCacheAsync(request, deadline.Token);
    }
}
