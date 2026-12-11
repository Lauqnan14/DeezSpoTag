using System.Text.Json.Serialization;

namespace DeezSpoTag.Web.Services.Notifications;

public enum NotificationSendOutcome { Accepted, TransientFailure, PermanentFailure, Uncertain }

public sealed record NotificationSendResult(
    NotificationSendOutcome Outcome, int? HttpStatus = null, string? Reason = null,
    TimeSpan? RetryAfter = null, string? AcceptanceId = null, bool Hold = false, DateTimeOffset? QueuedUntilUtc = null)
{
    public bool Accepted => Outcome == NotificationSendOutcome.Accepted && QueuedUntilUtc is null;
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NotificationSeverity
{
    Info = 0,
    Warning = 1,
    ActionRequired = 2
}

public static class NotificationKinds
{
    public const string VerificationRequired = "verification_required";
    public const string ArtistNewRelease = "artist_new_release";
    public const string PlaylistUpdated = "playlist_updated";
    public const string DownloadFailed = "download_failed";
    public const string ProviderUnhealthy = "provider_unhealthy";
    public const string RunPaused = "run_paused";
    public const string RunResumed = "run_resumed";
    public const string RunCompleted = "run_completed";
    public const string ProviderRecovered = "provider_recovered";
    public const string DownloadBlocked = "download_blocked";
    public const string AppUpdateAvailable = "app_update_available";
    public const string PublicApiUpdateAvailable = "public_api_update_available";
    public const string GenreReviewRequired = "genre_review_required";

    /// <summary>
    /// The identifiers are kept as constants so producers and tests can reference them, but the
    /// authoritative list (with labels, defaults and incident policy) lives in the catalog.
    /// </summary>
    public static IReadOnlyList<string> All => NotificationEventCatalog.All.Select(entry => entry.Kind).ToList();

    public static bool IsKnown(string? kind) => NotificationEventCatalog.IsKnown(kind);
}

/// <summary>
/// One original incident a generated API summary was built from. Kept verbatim so a summary can
/// be revalidated and rebuilt even after its original incident has been resolved or pruned.
/// Legacy snapshots without an IncidentId cannot qualify an incident for outbound delivery.
/// </summary>
public sealed record NotificationIncidentSnapshot(
    string Key, string Title, string Body, string Kind, string? IncidentId = null);

public sealed record NotificationEntry
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string DedupeKey { get; init; }
    public NotificationSeverity Severity { get; init; } = NotificationSeverity.Info;
    public required string Title { get; init; }
    public string Body { get; init; } = string.Empty;
    public string? EntityType { get; init; }
    public string? EntityId { get; init; }
    public string? Link { get; init; }
    public int OccurrenceCount { get; init; } = 1;
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ReadUtc { get; init; }
    public DateTimeOffset? DismissedUtc { get; init; }
    public DateTimeOffset? ResolvedUtc { get; init; }
    public bool ManuallyResolved { get; init; }

    public bool WebhookPending { get; init; }
    public int WebhookAttempts { get; init; }
    public DateTimeOffset? WebhookNextAttemptUtc { get; init; }
    public DateTimeOffset? WebhookDeliveredUtc { get; init; }

    /// <summary>Original incidents behind a generated public-API summary; null for ordinary entries.</summary>
    [JsonIgnore]
    public IReadOnlyList<NotificationIncidentSnapshot>? SourceItems { get; init; }

    [JsonIgnore]
    public bool IsRead => ReadUtc.HasValue;

    /// <summary>
    /// An incident stays open until the condition clears, the user acts on it, or the user reviews
    /// it. Repeats of an open incident are counted, never re-announced.
    /// </summary>
    [JsonIgnore]
    public bool IsOpen => !ResolvedUtc.HasValue;
}

public sealed record NotificationRequest(
    string Kind,
    string Title,
    string Body,
    NotificationSeverity Severity = NotificationSeverity.Info,
    string? DedupeKey = null,
    string? EntityType = null,
    string? EntityId = null,
    string? Link = null,
    bool SuppressGenreRecap = false,
    IReadOnlyList<NotificationIncidentSnapshot>? SourceItems = null,
    string? Platform = null);

public sealed class NotificationChannelPreference
{
    public bool InApp { get; set; } = true;
    public bool Webhook { get; set; }
}

public sealed class NotificationPreferences
{
    public Dictionary<string, NotificationChannelPreference> Events { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string WebhookUrl { get; set; } = string.Empty;
    public Guid ConfigurationRevision { get; set; }
    public string OpenWaBaseUrl { get; set; } = string.Empty;
    public string OpenWaSessionId { get; set; } = string.Empty;
    public string OpenWaChatId { get; set; } = string.Empty;
    public string? ProtectedOpenWaApiKey { get; set; }

    [JsonIgnore]
    internal string? OutboundEndpoint => ResolvedProvider == NotificationTransportProvider.OpenWa
        ? NotificationTransportAdapter.OpenWaEndpoint(this)
        : WebhookUrl;
    public NotificationTransportProvider? Provider { get; set; }
    public ApprisePayloadMode? AppriseMode { get; set; }
    public int RetentionDays { get; set; } = 30;
    public NotificationQuietHours QuietHours { get; set; } = new();

    /// <summary>Minutes a verified-session provider outage must persist, with confirming failed
    /// observations, before an alert is announced. Zero announces on the second failed observation.</summary>
    public int OutageGraceMinutes { get; set; } = 5;

    /// <summary>Minutes of stable healthy evidence required before an announced outage is
    /// reported recovered. Zero recovers on the first healthy observation after the alert.</summary>
    public int RecoveryStabilityMinutes { get; set; } = 2;

    [JsonIgnore]
    public NotificationTransportProvider ResolvedProvider
        => Provider
           ?? (LooksLikeAppriseEndpoint(WebhookUrl) || string.IsNullOrWhiteSpace(WebhookUrl)
               ? NotificationTransportProvider.Apprise
               : NotificationTransportProvider.GenericWebhook);

    [JsonIgnore]
    public ApprisePayloadMode ResolvedApprisePayloadMode
        => AppriseMode ?? ApprisePayloadMode.UniversalCompatibility;

    public static NotificationPreferences CreateDefault()
    {
        var preferences = new NotificationPreferences();
        preferences.EnsureDefaults();
        return preferences;
    }

    public void EnsureDefaults()
    {
        QuietHours ??= new NotificationQuietHours();
        if (string.IsNullOrWhiteSpace(QuietHours.Start)) QuietHours.Start = "21:00";
        if (string.IsNullOrWhiteSpace(QuietHours.End)) QuietHours.End = "08:00";
        Events ??= new Dictionary<string, NotificationChannelPreference>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in NotificationEventCatalog.All.Where(entry => !Events.ContainsKey(entry.Kind)))
        {
            Events[descriptor.Kind] = new NotificationChannelPreference
            {
                InApp = descriptor.DefaultInApp,
                Webhook = descriptor.DefaultWebhook
            };
        }

        foreach (var key in Events.Keys.Where(key => !NotificationKinds.IsKnown(key)).ToList())
        {
            Events.Remove(key);
        }

        if (RetentionDays <= 0)
        {
            RetentionDays = 30;
        }

        OutageGraceMinutes = Math.Clamp(OutageGraceMinutes, 0, 1440);
        RecoveryStabilityMinutes = Math.Clamp(RecoveryStabilityMinutes, 0, 1440);

        Provider ??= LooksLikeAppriseEndpoint(WebhookUrl)
            ? NotificationTransportProvider.Apprise
            : string.IsNullOrWhiteSpace(WebhookUrl)
                ? NotificationTransportProvider.Apprise
                : NotificationTransportProvider.GenericWebhook;
        AppriseMode ??= ApprisePayloadMode.UniversalCompatibility;
    }

    public NotificationChannelPreference Resolve(string kind)
        => Events.TryGetValue(kind, out var preference)
            ? preference
            : NotificationEventCatalog.DefaultChannels(kind);

    internal static bool LooksLikeAppriseEndpoint(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return path.Equals("/notify", StringComparison.OrdinalIgnoreCase)
               || path.StartsWith("/notify/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A redacted stand-in for the saved webhook URL, safe to send back to the browser: enough to
    /// recognise which endpoint is configured (scheme, host, and whether it has a path) without
    /// exposing a token or topic name that's often embedded in the path itself.
    /// </summary>
    public string? BuildWebhookPreview()
    {
        if (string.IsNullOrWhiteSpace(WebhookUrl))
        {
            return null;
        }

        if (!Uri.TryCreate(WebhookUrl, UriKind.Absolute, out var uri))
        {
            return "••••••••";
        }

        var hasPath = uri.PathAndQuery is { Length: > 1 };
        return hasPath ? $"{uri.Scheme}://{uri.Host}/••••" : $"{uri.Scheme}://{uri.Host}";
    }
}


/// <summary>A daily wall-clock window evaluated in the container/system timezone.</summary>
public sealed class NotificationQuietHours
{
    public bool Enabled { get; set; }
    public string Start { get; set; } = "21:00";
    public string End { get; set; } = "08:00";

    public void Validate()
    {
        if (!Enabled) return;
        if (!TimeOnly.TryParseExact(Start, "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var start)
            || !TimeOnly.TryParseExact(End, "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var end) || start == end)
            throw new ArgumentException("Quiet hours need different start and end times in HH:mm format.");

    }

    public DateTimeOffset? ResumeUtc(DateTimeOffset now) => ResumeUtc(now, TimeZoneInfo.Local);

    internal DateTimeOffset? ResumeUtc(DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!Enabled) return null;
        Validate();
        var localDate = TimeZoneInfo.ConvertTime(now, zone).Date;
        var start = TimeOnly.ParseExact(Start, "HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var end = TimeOnly.ParseExact(End, "HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var date in new[] { localDate.AddDays(-1), localDate })
        {
            var from = Boundary(date + start.ToTimeSpan(), earliest: true);
            var until = Boundary(date.AddDays(start > end ? 1 : 0) + end.ToTimeSpan(), earliest: false);
            if (now >= from && now < until) return until;
        }
        return null;

        DateTimeOffset Boundary(DateTime wall, bool earliest)
        {
            wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
            while (zone.IsInvalidTime(wall)) wall = wall.AddMinutes(1);
            if (zone.IsAmbiguousTime(wall))
            {
                var candidates = zone.GetAmbiguousTimeOffsets(wall).Select(offset => new DateTimeOffset(wall, offset));
                return (earliest ? candidates.Min() : candidates.Max()).ToUniversalTime();
            }
            return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(wall, zone), TimeSpan.Zero);
        }
    }
}
