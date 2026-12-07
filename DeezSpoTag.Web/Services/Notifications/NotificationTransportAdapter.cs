using System.Text.Json.Serialization;

namespace DeezSpoTag.Web.Services.Notifications;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NotificationTransportProvider
{
    [JsonStringEnumMemberName("apprise")]
    Apprise = 0,

    [JsonStringEnumMemberName("genericWebhook")]
    GenericWebhook = 1,

    [JsonStringEnumMemberName("openwa")]
    OpenWa = 2
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ApprisePayloadMode
{
    [JsonStringEnumMemberName("universalCompatibility")]
    UniversalCompatibility = 0,

    [JsonStringEnumMemberName("nativeTitleBody")]
    NativeTitleBody = 1
}

public static class NotificationTransportAdapter
{
    public const string AppriseProviderValue = "apprise";
    public const string GenericWebhookProviderValue = "genericWebhook";
    public const string OpenWaProviderValue = "openwa";
    public const string UniversalCompatibilityModeValue = "universalCompatibility";
    public const string NativeTitleBodyModeValue = "nativeTitleBody";

    public static object BuildPayload(NotificationEntry entry, NotificationPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return BuildPayload(entry, preferences.ResolvedProvider, preferences.ResolvedApprisePayloadMode);
    }

    /// <summary>Builds a payload for a saved destination snapshot rather than current preferences.</summary>
    public static object BuildPayload(NotificationEntry entry, NotificationTransportProvider provider,
        ApprisePayloadMode appriseMode)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var type = ResolveType(entry);
        var body = ResolveBody(entry);
        if (provider == NotificationTransportProvider.Apprise)
        {
            // WhatsApp (and any Apprise service with title_maxlen=0) only delivers `body`.
            // A separate title is ignored, and a non-empty title plus body can fail template
            // substitution. Always render title into body; native mode also sends type.
            var merged = RenderUniversalBody(entry.Title, entry.Body);
            if (appriseMode == ApprisePayloadMode.NativeTitleBody)
            {
                return new
                {
                    body = merged,
                    type
                };
            }

            return new
            {
                body = merged
            };
        }

        return new
        {
            title = entry.Title,
            body,
            type,
            id = entry.Id,
            kind = entry.Kind,
            severity = entry.Severity.ToString(),
            entityType = entry.EntityType,
            entityId = entry.EntityId,
            link = entry.Link,
            occurrenceCount = entry.OccurrenceCount,
            timestamp = entry.LastSeenUtc
        };
    }

    public static string RenderUniversalBody(string? title, string? body)
    {
        var trimmedTitle = (title ?? string.Empty).Trim();
        var trimmedBody = (body ?? string.Empty).Trim();
        var boldTitle = string.IsNullOrEmpty(trimmedTitle) ? string.Empty : $"*{trimmedTitle}*";
        if (string.IsNullOrEmpty(trimmedBody) || string.Equals(trimmedBody, trimmedTitle, StringComparison.Ordinal))
        {
            return boldTitle;
        }

        if (string.IsNullOrEmpty(boldTitle))
        {
            return trimmedBody;
        }

        return $"{boldTitle} {trimmedBody}";
    }

    public static string ResolveType(NotificationEntry entry)
    {
        if (string.Equals(entry.Kind, NotificationKinds.DownloadFailed, StringComparison.OrdinalIgnoreCase))
        {
            return "failure";
        }

        if (entry.Severity != NotificationSeverity.Info)
        {
            return "warning";
        }

        if (string.Equals(entry.Kind, NotificationKinds.RunCompleted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Kind, NotificationKinds.ProviderRecovered, StringComparison.OrdinalIgnoreCase))
        {
            return "success";
        }

        return entry.Severity switch
        {
            NotificationSeverity.Warning => "warning",
            NotificationSeverity.ActionRequired => "warning",
            _ => "info"
        };
    }

    public static string ResolveProviderValue(NotificationTransportProvider provider)
        => provider switch
        {
            NotificationTransportProvider.OpenWa => OpenWaProviderValue,
            NotificationTransportProvider.GenericWebhook => GenericWebhookProviderValue,
            _ => AppriseProviderValue
        };

    public static string ResolvePayloadModeValue(ApprisePayloadMode mode)
        => mode == ApprisePayloadMode.NativeTitleBody
            ? NativeTitleBodyModeValue
            : UniversalCompatibilityModeValue;

    public static NotificationTransportProvider ParseProvider(string? value, NotificationTransportProvider fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var token = value.Trim().Replace("-", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal);
        if (token.Equals(OpenWaProviderValue, StringComparison.OrdinalIgnoreCase))
            return NotificationTransportProvider.OpenWa;

        if (token.Equals("apprise", StringComparison.OrdinalIgnoreCase))
        {
            return NotificationTransportProvider.Apprise;
        }

        if (token.Equals("genericwebhook", StringComparison.OrdinalIgnoreCase)
            || token.Equals("generic", StringComparison.OrdinalIgnoreCase)
            || token.Equals("webhook", StringComparison.OrdinalIgnoreCase))
        {
            return NotificationTransportProvider.GenericWebhook;
        }

        return fallback;
    }

    public static ApprisePayloadMode ParsePayloadMode(string? value, ApprisePayloadMode fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var token = value.Trim().Replace("-", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal);
        if (token.Equals("nativetitlebody", StringComparison.OrdinalIgnoreCase)
            || token.Equals("native", StringComparison.OrdinalIgnoreCase))
        {
            return ApprisePayloadMode.NativeTitleBody;
        }

        if (token.Equals("universalcompatibility", StringComparison.OrdinalIgnoreCase)
            || token.Equals("universal", StringComparison.OrdinalIgnoreCase)
            || token.Equals("compatibility", StringComparison.OrdinalIgnoreCase))
        {
            return ApprisePayloadMode.UniversalCompatibility;
        }

        return fallback;
    }

    private static string ResolveBody(NotificationEntry entry)
        => string.IsNullOrWhiteSpace(entry.Body) ? entry.Title : entry.Body;

    internal static string ResolveOpenWaTemplateName(string kind)
        => kind.Trim().ToLowerInvariant() switch
        {
            NotificationKinds.VerificationRequired => "deezspotag_verification_required",
            NotificationKinds.ArtistNewRelease => "deezspotag_artist_new_release",
            NotificationKinds.PlaylistUpdated => "deezspotag_playlist_updated",
            NotificationKinds.DownloadFailed => "deezspotag_download_failed",
            NotificationKinds.DownloadBlocked => "deezspotag_download_blocked",
            NotificationKinds.ProviderUnhealthy => "deezspotag_provider_unhealthy",
            NotificationKinds.RunPaused => "deezspotag_run_paused",
            NotificationKinds.RunResumed => "deezspotag_run_resumed",
            NotificationKinds.RunCompleted => "deezspotag_run_completed",
            NotificationKinds.ProviderRecovered => "deezspotag_provider_recovered",
            NotificationKinds.AppUpdateAvailable => "deezspotag_app_update_available",
            NotificationKinds.PublicApiUpdateAvailable => "deezspotag_public_api_update_available",
            NotificationKinds.GenreReviewRequired => "deezspotag_genre_review_required",
            _ => throw new ArgumentOutOfRangeException(nameof(kind),
                "No OpenWA template is configured for this notification event.")
        };

    internal static string? OpenWaEndpoint(NotificationPreferences preferences)
    {
        if (!Uri.TryCreate(preferences.OpenWaBaseUrl, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || string.IsNullOrWhiteSpace(preferences.OpenWaSessionId)
            || preferences.OpenWaSessionId is "." or "..")
            return null;

        var session = Uri.EscapeDataString(preferences.OpenWaSessionId);
        return $"{uri.AbsoluteUri.TrimEnd('/')}/api/sessions/{session}/messages/send-template";
    }

    internal static IReadOnlyList<string> BuildOpenWaPayloads(NotificationEntry entry, string chatId)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(chatId))
            throw new ArgumentException("An OpenWA destination chat is required.", nameof(chatId));

        var templateName = ResolveOpenWaTemplateName(entry.Kind);
        var title = entry.Title.Trim();
        var body = entry.Body.Trim();
        if (title.Length > 256)
        {
            // Preserve long titles in the body without letting them exhaust the template budget.
            body = string.IsNullOrEmpty(body) || string.Equals(body, title, StringComparison.Ordinal)
                ? title
                : $"{title}\n\n{body}";
            title = NotificationEventCatalog.Find(entry.Kind)?.Label ?? "Notification";
        }
        else
        {
            if (string.Equals(body, title, StringComparison.Ordinal))
                body = string.Empty;
            if (string.IsNullOrEmpty(title))
                title = NotificationEventCatalog.Find(entry.Kind)?.Label ?? "Notification";
        }

        // Reserve room in the 4096-character message for the template header, title and numbering.
        var parts = SplitOpenWaTemplateBody(body, maximumLength: 3500);
        var payloads = new List<string>(parts.Count);
        for (var index = 0; index < parts.Count; index++)
        {
            var partTitle = parts.Count == 1 ? title : $"{title} [{index + 1}/{parts.Count}]";
            payloads.Add(System.Text.Json.JsonSerializer.Serialize(new
            {
                chatId,
                templateName,
                vars = new { title = partTitle, body = parts[index] },
                linkPreview = false
            }));
        }
        return payloads;
    }

    private static IReadOnlyList<string> SplitOpenWaTemplateBody(string body, int maximumLength)
    {
        if (body.Length == 0)
            return [string.Empty];

        var parts = new List<string>();
        for (var start = 0; start < body.Length;)
        {
            var end = Math.Min(body.Length, start + maximumLength);
            if (end < body.Length && char.IsHighSurrogate(body[end - 1]) && char.IsLowSurrogate(body[end]))
                end--;
            parts.Add(body[start..end]);
            start = end;
        }
        return parts;
    }
}
