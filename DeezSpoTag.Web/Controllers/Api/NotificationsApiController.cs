using DeezSpoTag.Web.Services.Notifications;
using DeezSpoTag.Web.Filters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DeezSpoTag.Web.Controllers.Api;

[ApiController]
[Route("api/notifications")]
[Authorize]
[ApiTokenAwareValidateAntiforgery]
public sealed class NotificationsApiController : ControllerBase
{
    private readonly NotificationStore _store;
    private readonly NotificationService _service;
    private readonly ILogger<NotificationsApiController> _logger;

    public NotificationsApiController(
        NotificationStore store,
        NotificationService service,
        ILogger<NotificationsApiController> logger)
    {
        _store = store;
        _service = service;
        _logger = logger;
    }

    [HttpGet]
    public async Task<IActionResult> GetNotifications([FromQuery] bool unreadOnly = false, [FromQuery] int limit = 50)
    {
        var entries = await _store.GetAsync(unreadOnly, limit);
        return Ok(new
        {
            unreadCount = await _store.GetUnreadCountAsync(),
            notifications = entries.Select(entry => new
            {
                entry.Id,
                entry.Kind,
                severity = entry.Severity.ToString(),
                entry.Title,
                entry.Body,
                entry.Link,
                entry.EntityType,
                entry.EntityId,
                entry.OccurrenceCount,
                entry.CreatedUtc,
                entry.LastSeenUtc,
                isRead = entry.IsRead
            })
        });
    }

    [HttpPost("read")]
    public async Task<IActionResult> MarkRead([FromBody] MarkReadRequest request)
    {
        if (request?.Ids is not { Count: > 0 })
        {
            return BadRequest(new { error = "At least one notification id is required." });
        }

        var updated = await _store.MarkReadAsync(request.Ids);
        _service.NotifyChanged();
        return Ok(new
        {
            updated,
            unreadCount = await _store.GetUnreadCountAsync()
        });
    }

    [HttpPost("read-all")]
    public async Task<IActionResult> MarkAllRead()
    {
        var updated = await _store.MarkAllReadAsync();
        _service.NotifyChanged();
        return Ok(new { updated, unreadCount = await _store.GetUnreadCountAsync() });
    }

    [HttpPost("clear")]
    public async Task<IActionResult> Clear([FromBody] MarkReadRequest? request)
    {
        var removed = request?.Ids is { Count: > 0 }
            ? await _store.RemoveAsync(request.Ids)
            : await _store.ClearAsync();
        _service.NotifyChanged();
        return Ok(new { removed, unreadCount = await _store.GetUnreadCountAsync() });
    }

    [HttpGet("event-catalog")]
    public IActionResult GetEventCatalog()
        => Ok(NotificationEventCatalog.All.Select(descriptor => new
        {
            kind = descriptor.Kind,
            label = descriptor.Label,
            description = descriptor.Description,
            severity = descriptor.DefaultSeverity.ToString(),
            inApp = descriptor.DefaultInApp,
            webhook = descriptor.DefaultWebhook,
            sticky = descriptor.Sticky,
            reopenAfterHours = descriptor.ReopenAfter == Timeout.InfiniteTimeSpan
                ? (int?)null
                : (int)descriptor.ReopenAfter.TotalHours
        }));

    [HttpGet("deliveries")]
    public async Task<IActionResult> GetDeliveries([FromQuery] int offset = 0)
    {
        offset = Math.Max(0, offset);
        var status = await _store.GetDeliveryStatusAsync(offset);
        return Ok(new
        {
            status.Pending,
            status.Processing,
            status.Failed,
            status.Dead,
            status.Delivered,
            status.Cancelled,
            hasMore = (long)offset + status.Items.Count < (long)status.Pending + status.Processing
                + status.Failed + status.Dead + status.Delivered + status.Cancelled,
            items = status.Items.Select(item => new
            {
                item.Id,
                item.EntryId,
                item.Kind,
                item.Status,
                item.Attempts,
                item.NextAttemptUtc,
                item.LastError,
                item.DeliveredUtc,
                item.DuplicateRisk,
                item.AcceptedParts,
                item.LastAttemptUtc,
                item.LastHttpStatus,
                canRetry = item.Status == "dead" && item.ProtectedDestination is not null
            })
        });
    }

    [HttpPost("deliveries/{id}/retry")]
    public async Task<IActionResult> RetryDelivery([FromRoute] string id, [FromQuery] bool confirmDuplicateRisk = false)
    {
        if (!await _store.RetryDeliveryAsync(id, confirmDuplicateRisk))
        {
            return NotFound(new { error = "This delivery cannot be retried using its original destination. Check its status and any duplicate-risk confirmation." });
        }

        _service.WakeDelivery();
        _service.NotifyChanged();
        return Ok(new { retried = true });
    }

    [HttpPost("preferences/openwa/disconnect")]
    public async Task<IActionResult> DisconnectOpenWa()
    {
        await _store.DisconnectOpenWaAsync();
        _service.NotifyChanged();
        return Ok(new { removed = true });
    }

    [HttpPost("deliveries/{id}/cancel")]
    public async Task<IActionResult> CancelDelivery([FromRoute] string id)
        => await _store.CancelDeliveryAsync(id)
            ? Ok(new { cancelled = true })
            : Conflict(new { error = "This delivery cannot be cancelled in its current state." });

    [HttpPost("deliveries/{id}/reassign")]
    public async Task<IActionResult> ReassignDelivery([FromRoute] string id, [FromQuery] bool confirmDuplicateRisk = false)
    {
        try
        {
            if (!await _store.ReassignDeliveryAsync(id, confirmDuplicateRisk))
                return Conflict(new { error = "This delivery cannot be reassigned without review or confirmation." });
            _service.WakeDelivery();
            return Ok(new { reassigned = true });
        }
        catch (InvalidOperationException)
        {
            return Conflict(new { error = "A saved destination and retained notification are required." });
        }
    }

    [HttpGet("preferences")]
    public async Task<IActionResult> GetPreferences()
    {
        var preferences = await _store.LoadPreferencesAsync();
        return Ok(BuildPreferencesResponse(preferences));
    }

    [HttpPost("preferences")]
    public async Task<IActionResult> SavePreferences([FromBody] NotificationPreferencesRequest request)
    {
        if (request is null)
        {
            return BadRequest(new { error = "A preferences payload is required." });
        }

        var unknownKinds = request.Events?
            .Where(pair => !NotificationKinds.IsKnown(pair.Key))
            .Select(pair => pair.Key)
            .ToList();
        if (unknownKinds is { Count: > 0 })
        {
            return BadRequest(new { error = $"Unknown notification event kinds: {string.Join(", ", unknownKinds)}." });
        }

        // Read, modify and save under one store critical section, so concurrent partial updates
        // cannot overwrite each other's fields with stale copies.
        NotificationPreferences saved;
        try
        {
            saved = await _store.PatchPreferencesAsync(ApplyPatch);
        }
        catch (Exception ex) when (ex is InvalidOpenWaSettings or ArgumentException)
        {
            return BadRequest(new { error = ex.Message });
        }

        _service.NotifyChanged();
        _service.WakeDelivery();
        return Ok(BuildPreferencesResponse(saved));

        NotificationPreferences ApplyPatch(NotificationPreferences preferences)
        {
            if (request.QuietHours is not null) preferences.QuietHours = request.QuietHours;
            if (request.Events is not null)
            {
                foreach (var pair in request.Events.Where(pair => NotificationKinds.IsKnown(pair.Key)))
                {
                    preferences.Events[pair.Key] = new NotificationChannelPreference
                    {
                        InApp = pair.Value?.InApp ?? true,
                        Webhook = pair.Value?.Webhook ?? false
                    };
                }
            }

            if (request.WebhookUrl is not null)
            {
                preferences.WebhookUrl = request.WebhookUrl.Trim();
            }

            if (request.Provider is not null)
            {
                preferences.Provider = NotificationTransportAdapter.ParseProvider(
                    request.Provider,
                    preferences.ResolvedProvider);
            }

            if (request.ApprisePayloadMode is not null)
            {
                preferences.AppriseMode = NotificationTransportAdapter.ParsePayloadMode(
                    request.ApprisePayloadMode,
                    preferences.ResolvedApprisePayloadMode);
            }

            if (request.RetentionDays is { } retention)
            {
                preferences.RetentionDays = Math.Clamp(retention, 1, 365);
            }

            if (request.OutageGraceMinutes is { } outageGrace)
            {
                if (outageGrace is < 0 or > 1440)
                    throw new InvalidOpenWaSettings("The API outage grace must be between 0 and 1440 minutes.");
                preferences.OutageGraceMinutes = outageGrace;
            }

            if (request.RecoveryStabilityMinutes is { } recoveryStability)
            {
                if (recoveryStability is < 0 or > 1440)
                    throw new InvalidOpenWaSettings("The recovery stability must be between 0 and 1440 minutes.");
                preferences.RecoveryStabilityMinutes = recoveryStability;
            }

            if (request.OpenWaBaseUrl is not null)
                preferences.OpenWaBaseUrl = request.OpenWaBaseUrl.Trim();
            if (request.OpenWaSessionId is not null)
                preferences.OpenWaSessionId = request.OpenWaSessionId.Trim();
            if (!string.IsNullOrWhiteSpace(request.OpenWaChatId))
                preferences.OpenWaChatId = request.OpenWaChatId.Trim();
            if (!string.IsNullOrWhiteSpace(request.OpenWaApiKey))
            {
                var key = request.OpenWaApiKey.Trim();
                if (key.Length > 1024 || key.Any(c => c <= 32 || c >= 127))
                    throw new InvalidOpenWaSettings("The OpenWA API key is invalid.");
                preferences.ProtectedOpenWaApiKey = _store.ProtectOpenWaApiKey(key);
            }
            if (preferences.ResolvedProvider == NotificationTransportProvider.OpenWa &&
                (preferences.OpenWaBaseUrl.Length > 0 || preferences.OpenWaSessionId.Length > 0
                    || preferences.OpenWaChatId.Length > 0 || preferences.ProtectedOpenWaApiKey is not null))
            {
                // Reject partial connections atomically with the exact missing parts; the
                // surrounding transaction leaves the previously saved preferences untouched.
                // A fully disconnected connection (every field empty) remains valid above.
                var missing = new List<string>();
                if (NotificationTransportAdapter.OpenWaEndpoint(preferences) is null)
                    missing.Add("a valid OpenWA base URL and session ID");
                if (preferences.OpenWaSessionId.Length > 256)
                    missing.Add("a session ID of at most 256 characters");
                if (preferences.OpenWaChatId.Length is 0 or > 256 || preferences.OpenWaChatId.Any(char.IsWhiteSpace))
                    missing.Add("a chat destination");
                switch (_store.GetOpenWaApiKeyStatus(preferences))
                {
                    case NotificationStore.OpenWaApiKeyStatus.Missing:
                        missing.Add("an OpenWA API key");
                        break;
                    case NotificationStore.OpenWaApiKeyStatus.Unreadable:
                        missing.Add("a replacement OpenWA API key (the saved key cannot be read)");
                        break;
                }
                if (missing.Count > 0)
                    throw new InvalidOpenWaSettings(
                        $"OpenWA connection is incomplete: missing {string.Join(", ", missing)}. Complete every field or disconnect OpenWA.");
            }

            return preferences;
        }
    }

    [HttpPost("webhook-test")]
    public async Task<IActionResult> TestWebhook(CancellationToken cancellationToken)
    {
        var preferences = await _store.LoadPreferencesAsync();
        if (string.IsNullOrWhiteSpace(preferences.OutboundEndpoint))
        {
            return BadRequest(new { error = "Save a webhook URL before sending a test." });
        }

        try
        {
            var result = await _service.SendProviderTestAsync(
                preferences.OutboundEndpoint, preferences, cancellationToken);
            if (result.QueuedUntilUtc is { } resume)
                return Ok(new { accepted = false, queued = true, resumeAtUtc = resume });
            return result.Accepted
                ? Ok(new { accepted = true })
                : StatusCode(502, new { error = result.Reason, providerStatus = result.HttpStatus });
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Notification provider test failed ({ErrorType}).", ex.GetType().Name);
            return StatusCode(502, new { error = "Failed to reach the webhook endpoint." });
        }
    }

    private object BuildPreferencesResponse(NotificationPreferences preferences)
        => new
        {
            events = NotificationKinds.All.ToDictionary(
                kind => kind,
                kind => new
                {
                    inApp = preferences.Resolve(kind).InApp,
                    webhook = preferences.Resolve(kind).Webhook
                }),
            provider = NotificationTransportAdapter.ResolveProviderValue(preferences.ResolvedProvider),
            apprisePayloadMode = NotificationTransportAdapter.ResolvePayloadModeValue(preferences.ResolvedApprisePayloadMode),
            hasWebhookUrl = !string.IsNullOrWhiteSpace(preferences.WebhookUrl),
            webhookPreview = preferences.BuildWebhookPreview(),
            openWaBaseUrl = preferences.OpenWaBaseUrl,
            openWaSessionId = preferences.OpenWaSessionId,
            hasOpenWaChatId = !string.IsNullOrWhiteSpace(preferences.OpenWaChatId),
            hasOpenWaApiKey = _store.GetOpenWaApiKeyStatus(preferences) == NotificationStore.OpenWaApiKeyStatus.Configured,
            openWaApiKeyStatus = _store.GetOpenWaApiKeyStatus(preferences).ToString().ToLowerInvariant(),
            openWaConfigured = _store.IsOpenWaConnectionConfigured(preferences),
            preferences.RetentionDays,
            preferences.OutageGraceMinutes,
            preferences.RecoveryStabilityMinutes,
            quietHours = preferences.QuietHours,
            quietHoursActive = preferences.QuietHours.ResumeUtc(_store.UtcNow) is not null,
            quietHoursResumeAtUtc = preferences.QuietHours.ResumeUtc(_store.UtcNow)
        };

    private sealed class InvalidOpenWaSettings(string message) : Exception(message);
    public sealed record MarkReadRequest(List<string>? Ids);
    public sealed record NotificationChannelRequest(bool? InApp, bool? Webhook);
    public sealed record NotificationPreferencesRequest(
        Dictionary<string, NotificationChannelRequest>? Events,
        string? WebhookUrl,
        string? Provider,
        string? ApprisePayloadMode,
        int? RetentionDays,
        string? OpenWaBaseUrl = null,
        string? OpenWaSessionId = null,
        string? OpenWaChatId = null,
        string? OpenWaApiKey = null,
        NotificationQuietHours? QuietHours = null,
        int? OutageGraceMinutes = null,
        int? RecoveryStabilityMinutes = null);
}
