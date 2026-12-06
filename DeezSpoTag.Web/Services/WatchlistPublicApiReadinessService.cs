using DeezSpoTag.Integrations.Amazon;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Services.Settings;

namespace DeezSpoTag.Web.Services;

public sealed record WatchlistPublicApiReadiness(
    bool Usable,
    string? Message,
    IReadOnlyList<string> UnavailableSources)
{
    public static WatchlistPublicApiReadiness Ready()
        => new(true, null, Array.Empty<string>());
}

public sealed class WatchlistPublicApiReadinessService
{
    private static readonly HashSet<string> PublicApiSources =
        new(["amazon", "qobuz", "tidal"], StringComparer.OrdinalIgnoreCase);

    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly IAmazonPublicProviderRegistry _amazonProviders;
    private readonly IQobuzPublicProviderRegistry _qobuzProviders;
    private readonly ITidalPublicProviderRegistry _tidalProviders;
    private readonly IAmazonDownloadService _amazonDownloads;
    private readonly IQobuzDownloadService _qobuzDownloads;
    private readonly TidalDownloadService _tidalDownloads;
    private readonly ILogger _logger;

    public WatchlistPublicApiReadinessService(
        DeezSpoTagSettingsService settingsService,
        IAmazonPublicProviderRegistry amazonProviders,
        IQobuzPublicProviderRegistry qobuzProviders,
        ITidalPublicProviderRegistry tidalProviders,
        IAmazonDownloadService amazonDownloads,
        IQobuzDownloadService qobuzDownloads,
        TidalDownloadService tidalDownloads,
        DeezSpoTag.Services.Download.Shared.Models.INotificationSink? notifications = null,
        ILogger<WatchlistPublicApiReadinessService>? logger = null,
        DeezSpoTag.Services.Download.Shared.IPostDownloadTaskScheduler? postDownloadScheduler = null)
    {
        _notifications = notifications ?? DeezSpoTag.Services.Download.Shared.Models.NullNotificationSink.Instance;
        _logger = logger ?? (ILogger)Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        _postDownloadScheduler = postDownloadScheduler;
        _settingsService = settingsService;
        _amazonProviders = amazonProviders;
        _qobuzProviders = qobuzProviders;
        _tidalProviders = tidalProviders;
        _amazonDownloads = amazonDownloads;
        _qobuzDownloads = qobuzDownloads;
        _tidalDownloads = tidalDownloads;
    }

    public async Task<IReadOnlyList<string>> GetUsablePublicSourcesAsync(CancellationToken cancellationToken)
    {
        var sources = new List<string>();
        if (await HasUsableQobuzProviderAsync(cancellationToken)) sources.Add("qobuz");
        if (await HasUsableTidalProviderAsync(cancellationToken)) sources.Add("tidal");
        if (await HasUsableAmazonProviderAsync(cancellationToken)) sources.Add("amazon");
        return sources;
    }

    public async Task<WatchlistPublicApiReadiness> EvaluateAsync(
        CancellationToken cancellationToken)
    {
        var settings = _settingsService.LoadSettings();
        var configuredSources = DownloadSourceOrder.ResolveAutoSources(settings, includeDeezer: true)
            .Select(DownloadSourceOrder.DecodeAutoSource)
            .Select(static step => step.Source)
            .Where(static source => !string.IsNullOrWhiteSpace(source))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var unavailable = new List<string>();
        foreach (var source in configuredSources.Where(source => PublicApiSources.Contains(source)))
        {
            var usable = source.ToLowerInvariant() switch
            {
                "amazon" => await HasUsableAmazonProviderAsync(cancellationToken),
                "qobuz" => await HasUsableQobuzProviderAsync(cancellationToken),
                "tidal" => await HasUsableTidalProviderAsync(cancellationToken),
                _ => true
            };
            if (!usable)
            {
                unavailable.Add(source);
            }
        }

        if (configuredSources.Length == 0
            || configuredSources.Any(source => !PublicApiSources.Contains(source))
            || unavailable.Count < configuredSources.Length)
        {
            return WatchlistPublicApiReadiness.Ready();
        }

        return new WatchlistPublicApiReadiness(
            false,
            "Waiting for an enabled download API.",
            unavailable);
    }

    private async Task<bool> HasUsableAmazonProviderAsync(CancellationToken cancellationToken)
    {
        var providers = (await _amazonProviders.GetProvidersAsync(cancellationToken))
            .Where(static provider => provider.Enabled)
            .ToArray();
        if (providers.Length == 0)
        {
            return false;
        }

        var requiresVerification = providers.Any(static provider => provider.RequiresVerification);
        var status = await _amazonDownloads.GetPublicDownloadSessionStatusAsync(cancellationToken);
        var eligible = providers.Any(provider => DeezSpoTag.Services.Download.Shared.ZarzSignedSessionContract
            .IsPublicRouteEligible(provider.Enabled, provider.RequiresVerification,
                status.Authenticated, provider.CooldownUntil, DateTimeOffset.UtcNow));
        QueueVerificationNotification("Amazon Music", "amazon", requiresVerification, status.Authenticated);
        return eligible;
    }

    private async Task<bool> HasUsableQobuzProviderAsync(CancellationToken cancellationToken)
    {
        var providers = (await _qobuzProviders.GetProvidersAsync(cancellationToken))
            .Where(static provider => provider.Enabled)
            .ToArray();
        if (providers.Length == 0)
        {
            return false;
        }

        var requiresVerification = providers.Any(static provider => provider.RequiresVerification);
        var status = await _qobuzDownloads.GetPublicDownloadSessionStatusAsync(cancellationToken);
        var eligible = providers.Any(provider => DeezSpoTag.Services.Download.Shared.ZarzSignedSessionContract
            .IsPublicRouteEligible(provider.Enabled, provider.RequiresVerification,
                status.Authenticated, provider.CooldownUntil, DateTimeOffset.UtcNow));
        QueueVerificationNotification("Qobuz", "qobuz", requiresVerification, status.Authenticated);
        return eligible;
    }

    private async Task<bool> HasUsableTidalProviderAsync(CancellationToken cancellationToken)
    {
        var providers = (await _tidalProviders.GetProvidersAsync(cancellationToken))
            .Where(static provider => provider.Enabled)
            .ToArray();
        if (providers.Length == 0)
        {
            return false;
        }

        var requiresVerification = providers.Any(static provider => provider.RequiresVerification);
        var status = await _tidalDownloads.GetPublicDownloadSessionStatusAsync(cancellationToken);
        var eligible = providers.Any(provider => DeezSpoTag.Services.Download.Shared.ZarzSignedSessionContract
            .IsPublicRouteEligible(provider.Enabled, provider.RequiresVerification,
                status.Authenticated, provider.CooldownUntil, DateTimeOffset.UtcNow));
        QueueVerificationNotification("Tidal", "tidal", requiresVerification, status.Authenticated);
        return eligible;
    }

    private readonly DeezSpoTag.Services.Download.Shared.Models.INotificationSink _notifications;
    private readonly DeezSpoTag.Services.Download.Shared.IPostDownloadTaskScheduler? _postDownloadScheduler;
    private readonly HashSet<string> _pendingVerificationNotifications = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _pendingVerificationNotificationsLock = new();

    private void QueueVerificationNotification(string platform, string slug, bool anyRequiresVerification, bool sessionValid)
    {
        // Bounded, coalesced housekeeping: repeated readiness evaluations while the
        // sink is stalled must not pile up unbounded detached tasks. One pending
        // item per (provider, state) covers the latest observation; the bounded
        // scheduler logs failures and owns shutdown. Hosts without the scheduler
        // keep the previous detached continuation.
        var coalesceKey = $"{slug}|{anyRequiresVerification}|{sessionValid}";
        lock (_pendingVerificationNotificationsLock)
        {
            if (!_pendingVerificationNotifications.Add(coalesceKey))
            {
                return;
            }
        }

        Func<IServiceProvider, CancellationToken, Task> work = async (_, _) =>
        {
            try
            {
                await NotifyVerificationRequired(platform, slug, anyRequiresVerification, sessionValid);
            }
            finally
            {
                lock (_pendingVerificationNotificationsLock)
                {
                    _pendingVerificationNotifications.Remove(coalesceKey);
                }
            }
        };

        if (_postDownloadScheduler is not null
            && _postDownloadScheduler.TryEnqueue($"verification-notification:{slug}", slug, work))
        {
            return;
        }

        // No detached fallback: drop observably and clear the coalescing marker
        // so the next readiness evaluation can schedule again.
        lock (_pendingVerificationNotificationsLock)
        {
            _pendingVerificationNotifications.Remove(coalesceKey);
        }

        _logger.LogWarning(
            "Post-download scheduler unavailable or full for verification notification {Slug}; notification housekeeping dropped until the next readiness evaluation.",
            slug);
    }

    private async ValueTask NotifyVerificationRequired(string platform, string slug, bool anyRequiresVerification, bool sessionValid)
    {
        var key = $"verification_required:{slug}";
        if (!anyRequiresVerification || sessionValid)
        {
            if (sessionValid)
            {
                // Housekeeping must never change a readiness answer.
                try
                {
                    await PublicApiVerificationRetry.ResolveVerificationNotificationAsync(_notifications, _logger, slug, platform);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Verification notification resolution failed during readiness for {Slug}.", slug);
                }
            }

            return;
        }

        await _notifications.TryRaiseAsync(new NotificationRaiseContext(
            "verification_required",
            $"{platform} public API needs verification",
            $"Downloads and watchlist runs using the {platform} public API are blocked until the session is verified in Settings.")
        {
            Severity = "ActionRequired",
            DedupeKey = key,
            EntityType = "platform",
            EntityId = slug
        }, _logger);
    }

    internal static bool IsProviderUsable(
        bool enabled,
        string? healthStatus,
        bool requiresVerification,
        bool verificationValid)
        => enabled && (!requiresVerification || verificationValid);
}
