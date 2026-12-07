using System.Text;

namespace DeezSpoTag.Web.Services.Notifications;

/// <summary>
/// The single source of truth for a notification kind. It carries the presentation and routing
/// defaults that used to be duplicated between the C# kind list and the settings page JavaScript,
/// plus the incident policy that previously lived as special cases in the store.
/// </summary>
/// <param name="AnnouncementInterval">Minimum time between announcements of this kind, independent of inbox history.</param>
public sealed record NotificationEventDescriptor(
    string Kind,
    string Label,
    string Description,
    NotificationSeverity DefaultSeverity,
    bool DefaultInApp,
    bool DefaultWebhook,
    bool Sticky,
    TimeSpan ReopenAfter,
    TimeSpan? AnnouncementInterval = null);

public static class NotificationEventCatalog
{
    /// <summary>
    /// A condition that is still open this long after its last sighting is closed lazily on the
    /// next raise, so a producer that crashes before calling Resolve cannot silence a kind forever.
    /// Sticky kinds are announced once per open incident and require an explicit resolution.
    /// </summary>
    public static readonly TimeSpan DefaultReopenAfter = TimeSpan.FromHours(12);

    private static readonly IReadOnlyList<NotificationEventDescriptor> Descriptors =
    [
        new(NotificationKinds.VerificationRequired, "Public API requires verification",
            "A public download provider needs a one-time verification in Settings.",
            NotificationSeverity.ActionRequired, true, false, true, Timeout.InfiniteTimeSpan),
        new(NotificationKinds.ArtistNewRelease, "Monitored artist has a new release",
            "An artist on your watchlist published something new.",
            NotificationSeverity.Info, true, false, false, DefaultReopenAfter),
        new(NotificationKinds.PlaylistUpdated, "Monitored playlist changed",
            "A playlist on your watchlist gained or lost tracks.",
            NotificationSeverity.Info, true, false, false, DefaultReopenAfter),
        new(NotificationKinds.DownloadFailed, "Download failed after all sources",
            "Every enabled source was tried and none could deliver the track.",
            NotificationSeverity.Warning, true, false, false, DefaultReopenAfter),
        new(NotificationKinds.DownloadBlocked, "Download parked (staging missing)",
            "A completed download lost its staging artifact and needs attention.",
            NotificationSeverity.Warning, true, false, false, DefaultReopenAfter),
        new(NotificationKinds.ProviderUnhealthy, "Public API provider unhealthy",
            "A public provider is unavailable and downloads are routing around it.",
            NotificationSeverity.Warning, true, false, true, Timeout.InfiniteTimeSpan),
        new(NotificationKinds.RunPaused, "Run paused or interrupted",
            "A background run stopped before it could finish.",
            NotificationSeverity.Warning, true, false, false, DefaultReopenAfter),
        new(NotificationKinds.RunResumed, "Run resumed",
            "A previously paused background run started again.",
            NotificationSeverity.Info, true, false, false, DefaultReopenAfter),
        new(NotificationKinds.RunCompleted, "Run completed",
            "A background run finished successfully.",
            NotificationSeverity.Info, true, false, false, DefaultReopenAfter),
        new(NotificationKinds.ProviderRecovered, "Public API provider recovered",
            "A previously unhealthy public provider is available again.",
            NotificationSeverity.Info, true, false, false, DefaultReopenAfter),
        new(NotificationKinds.AppUpdateAvailable, "A new DeezSpoTag version was released",
            "A newer release was published on the running branch.",
            NotificationSeverity.Info, true, false, false, DefaultReopenAfter, AnnouncementInterval: TimeSpan.FromHours(48)),
        new(NotificationKinds.PublicApiUpdateAvailable, "A public download API update was published",
            "A newer public download API definition (app version / endpoints) is available in Settings.",
            NotificationSeverity.Info, true, false, false, DefaultReopenAfter, AnnouncementInterval: TimeSpan.FromHours(48)),
        new(NotificationKinds.GenreReviewRequired, "Genres/styles need review",
            "Combined or unrecognised genre/style values are waiting for a decision in Genre Intelligence.",
            NotificationSeverity.Info, true, false, false, DefaultReopenAfter)
    ];

    public static IReadOnlyList<NotificationEventDescriptor> All => Descriptors;

    public static NotificationEventDescriptor? Find(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return null;
        }

        var token = kind.Trim();
        return Descriptors.FirstOrDefault(descriptor =>
            string.Equals(descriptor.Kind, token, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsKnown(string? kind) => Find(kind) is not null;

    public static NotificationChannelPreference DefaultChannels(string kind)
    {
        var descriptor = Find(kind);
        return descriptor is null
            ? new NotificationChannelPreference { InApp = true, Webhook = false }
            : new NotificationChannelPreference { InApp = descriptor.DefaultInApp, Webhook = descriptor.DefaultWebhook };
    }

    /// <summary>
    /// Builds a stable dedupe key for callers that do not supply one explicitly. Keeping the format
    /// here prevents producers from inventing subtly different keys for the same condition.
    /// </summary>
    public static string BuildKey(string kind, string? entityType = null, string? entityId = null, string? scope = null)
    {
        var builder = new StringBuilder(kind.Trim());
        foreach (var part in new[] { scope, entityType, entityId })
        {
            if (!string.IsNullOrWhiteSpace(part))
            {
                builder.Append(':').Append(part.Trim());
            }
        }

        return builder.ToString();
    }
}
