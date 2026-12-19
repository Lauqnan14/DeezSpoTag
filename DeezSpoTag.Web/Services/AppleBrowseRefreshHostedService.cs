using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Settings;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// Keeps the Apple browse snapshots fresh. The homepage refreshes every eight hours and
/// the category strip once a day (or when the storefront changes); each family has its
/// own deadline and timeout so one failure cannot disturb the other.
/// </summary>
public sealed class AppleBrowseRefreshHostedService(
    AppleMusicCatalogService catalog,
    DeezSpoTagSettingsService settingsService,
    ILogger<AppleBrowseRefreshHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StorefrontLookupBudget = TimeSpan.FromSeconds(3);
    private readonly BrowseRefreshSchedule _homeSchedule = new(TimeSpan.FromHours(8), TimeSpan.FromSeconds(30));
    private readonly BrowseRefreshSchedule _categoriesSchedule = new(TimeSpan.FromHours(24), TimeSpan.FromSeconds(30));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? categoriesStorefront = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            if (!_homeSchedule.IsDue(now) && !_categoriesSchedule.IsDue(now))
            {
                var delay = _homeSchedule.DelayUntil(now) < _categoriesSchedule.DelayUntil(now)
                    ? _homeSchedule.DelayUntil(now)
                    : _categoriesSchedule.DelayUntil(now);
                try { await Task.Delay(delay, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                continue;
            }

            if (AppleCatalogJsonHelper.IsAppleDisabledByEnvironment())
            {
                _homeSchedule.MarkSucceeded(now);
                _categoriesSchedule.MarkSucceeded(now);
                continue;
            }

            string? storefront;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(RefreshTimeout);
                var settings = settingsService.LoadSettings();
                storefront = await catalog.ResolveBrowseStorefrontAsync(
                    settings.AppleMusic?.Storefront,
                    settings.DeezerCountry,
                    settings.AppleMusic?.MediaUserToken,
                    deadline.Token,
                    StorefrontLookupBudget);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(exception) || exception is OperationCanceledException)
            {
                logger.LogWarning(exception, "Apple browse storefront resolution failed.");
                if (_homeSchedule.IsDue(DateTimeOffset.UtcNow)) _homeSchedule.MarkFailed(DateTimeOffset.UtcNow);
                if (_categoriesSchedule.IsDue(DateTimeOffset.UtcNow)) _categoriesSchedule.MarkFailed(DateTimeOffset.UtcNow);
                continue;
            }

            if (categoriesStorefront != storefront)
            {
                // A storefront change invalidates the category strip; do not force it every
                // loop while a failed refresh is already following its retry schedule.
                if (categoriesStorefront is not null) _categoriesSchedule.DueNow();
                categoriesStorefront = storefront;
            }

            if (_homeSchedule.IsDue(DateTimeOffset.UtcNow))
            {
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    deadline.CancelAfter(RefreshTimeout);
                    using var home = await catalog.GetBrowsePageAsync(
                        "new", storefront, "en-US", deadline.Token, refresh: true,
                        document => AppleCatalogJsonHelper.HasUsableBrowseContent(document.RootElement, categoriesOnly: false, homeOnly: true));
                    _homeSchedule.MarkSucceeded(DateTimeOffset.UtcNow);
                    logger.LogInformation("Apple browse background cache refreshed for {Storefront}.", storefront);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception exception) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(exception) || exception is OperationCanceledException)
                {
                    _homeSchedule.MarkFailed(DateTimeOffset.UtcNow);
                    logger.LogWarning(exception, "Apple browse background cache refresh failed.");
                }
            }

            if (_categoriesSchedule.IsDue(DateTimeOffset.UtcNow))
            {
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    deadline.CancelAfter(RefreshTimeout);
                    using var categories = await catalog.GetBrowsePageAsync(
                        "search", storefront, "en-US", deadline.Token, refresh: true,
                        document => AppleCatalogJsonHelper.HasUsableBrowseContent(document.RootElement, categoriesOnly: true, homeOnly: false));
                    _categoriesSchedule.MarkSucceeded(DateTimeOffset.UtcNow);
                    logger.LogInformation("Apple browse category cache refreshed for {Storefront}; next refresh in 24 hours.", storefront);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception exception) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(exception) || exception is OperationCanceledException)
                {
                    _categoriesSchedule.MarkFailed(DateTimeOffset.UtcNow);
                    logger.LogWarning(exception, "Apple browse category cache refresh failed.");
                }
            }
        }
    }
}
