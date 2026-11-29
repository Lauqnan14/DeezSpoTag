using System.Text;
using System.Text.Json;

namespace DeezSpoTag.Web.Services.Notifications;

/// <summary>
/// Shared outbound webhook posting for durable deliveries and the settings-page test button.
/// Redirects are disabled and the connection target is re-validated so an accepted endpoint cannot
/// bounce a request at an address the outbound URL guard rejected.
/// </summary>
public sealed class NotificationWebhookSender(IHttpClientFactory httpClientFactory, ILogger logger)
{
    private static readonly JsonSerializerOptions PayloadOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public Task<NotificationSendResult> PostEntryAsync(
        string url,
        NotificationEntry entry,
        NotificationPreferences preferences,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(NotificationTransportAdapter.BuildPayload(entry, preferences), PayloadOptions);
        return PostAsync(url, payload, null, cancellationToken);
    }

    public async Task<NotificationSendResult> PostAsync(
        string url,
        string payloadJson,
        string? idempotencyKey,
        CancellationToken cancellationToken,
        string? apiKey = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var webhookUri)
            || !await OutboundUrlGuard.IsAllowedRemoteUriAsync(
                webhookUri,
                logger: null,
                cancellationToken,
                allowPrivateLan: true).ConfigureAwait(false))
        {
            logger.LogWarning("Rejected notification webhook URL by remote host policy.");
            return new(NotificationSendOutcome.PermanentFailure, Reason: "Destination is invalid or blocked by the outbound URL policy.");
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, webhookUri)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
            }
            if (!string.IsNullOrEmpty(apiKey))
                request.Headers.Add("X-API-Key", apiKey);

            using var client = httpClientFactory.CreateClient(NotificationService.WebhookHttpClientName);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            var (code, acceptanceId, retryAfterSeconds) = apiKey is null
                ? (null, null, null)
                : await ReadOpenWaResultAsync(response, deadline.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var retryAfter = response.Headers.RetryAfter;
            var delay = retryAfter?.Delta ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null)
                ?? retryAfterSeconds;
            if (code is "IDEMPOTENCY_OUTCOME_UNKNOWN")
                return new(NotificationSendOutcome.Uncertain, status, "OpenWA could not determine whether it accepted the message.", Hold: true);
            if (code is "IDEMPOTENCY_KEY_IN_PROGRESS" or "IDEMPOTENCY_IN_PROGRESS" or "SESSION_NOT_READY" or "ENGINE_PAGE_RELOADING")
                return new(NotificationSendOutcome.TransientFailure, status, code switch
                {
                    "SESSION_NOT_READY" => "The OpenWA session is not ready.",
                    "ENGINE_PAGE_RELOADING" => "The OpenWA session is reloading.",
                    _ => "OpenWA is still processing this request."
                }, delay);
            if (code is "INVALID_DESTINATION" or "INVALID_CHAT_ID" or "CHAT_NOT_FOUND")
                return new(NotificationSendOutcome.PermanentFailure, status, "OpenWA rejected the chat destination.");

            if (response.IsSuccessStatusCode)
            {
                return new(NotificationSendOutcome.Accepted, status, AcceptanceId: acceptanceId);
            }

            // OpenWA can return a bare 409 after the session disconnects mid-send. Neither
            // an unknown code nor an unreadable body proves the message was never sent.
            if (apiKey is not null && (status == 409 || code == "IDEMPOTENCY_KEY_REUSED"))
                return new(NotificationSendOutcome.Uncertain, status,
                    "OpenWA did not confirm the send outcome. Check the chat before retrying.", Hold: true);

            return status switch
            {
                401 or 403 => new(NotificationSendOutcome.PermanentFailure, status, "Provider refused authentication. Check its credentials and permissions."),
                408 or 429 or >= 500 => new(NotificationSendOutcome.TransientFailure, status, $"Provider returned HTTP {status}.", delay),
                _ => new(NotificationSendOutcome.PermanentFailure, status, $"Provider rejected the request (HTTP {status}). Check its configuration.")
            };
        }
        catch (Exception ex) when ((ex is HttpRequestException or IOException or OperationCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            return new(NotificationSendOutcome.Uncertain, Reason: "No provider acknowledgement was received. The request may have been accepted.");
        }
    }

    private static async Task<(string? Code, string? Id, TimeSpan? RetryAfter)> ReadOpenWaResultAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        const int maximumBytes = 16384;
        if (response.Content.Headers.ContentLength > maximumBytes)
            return default;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[maximumBytes + 1];
        var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken)
            .ConfigureAwait(false);
        if (read == 0 || read > maximumBytes)
            return default;

        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, read));
            var root = document.RootElement;
            var error = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var nested)
                ? nested : root;
            var data = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var result)
                ? result : root;
            var id = ReadString(data, "messageId") ?? ReadString(data, "id");
            var retryAfter = ReadRetryAfter(root) ?? ReadRetryAfter(error);
            return (ReadString(error, "code") ?? ReadString(root, "code"), id is { Length: <= 256 } ? id : null, retryAfter);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static TimeSpan? ReadRetryAfter(JsonElement element)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty("retryAfterSeconds", out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : null;

    private static string? ReadString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
