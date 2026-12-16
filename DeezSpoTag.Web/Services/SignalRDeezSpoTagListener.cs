using System.Text.Json;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Web.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace DeezSpoTag.Web.Services;

public sealed class SignalRDeezSpoTagListener : IDeezSpoTagListener
{
    private readonly IHubContext<DeezerQueueHub> _hubContext;
    private readonly DownloadQueueRepository _queueRepository;
    private readonly IHubContext<CrossDeviceSyncHub> _notificationHub;
    private readonly ILogger<SignalRDeezSpoTagListener> _logger;

    public SignalRDeezSpoTagListener(
        IHubContext<DeezerQueueHub> hubContext,
        DownloadQueueRepository queueRepository,
        ILogger<SignalRDeezSpoTagListener> logger,
        IHubContext<CrossDeviceSyncHub> notificationHub)
    {
        _hubContext = hubContext;
        _queueRepository = queueRepository;
        _logger = logger;
        _notificationHub = notificationHub;
    }

    public void Send(string eventName, object? data = null)
    {
        if (data != null)
        {
            Observe(_hubContext.Clients.All.SendAsync(eventName, data), eventName);
            if (eventName is "notificationRaised" or "notificationsChanged" or "toastNotification" or "summaryToast")
            {
                Observe(_notificationHub.Clients.All.SendAsync(eventName, data), eventName);
            }
            if (eventName == "updateQueue" || eventName == "downloadProgress")
            {
                _ = PersistQueueProgressAsync(data);
            }
        }
    }

    private void Observe(Task task, string eventName)
        => _ = task.ContinueWith(send => _logger.LogDebug(
            send.Exception,
            "SignalR event {Event} could not be delivered to all clients.",
            eventName),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private async Task PersistQueueProgressAsync(object data)
    {
        try
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(data));
            var root = doc.RootElement;
            var payload = root.TryGetProperty("updateData", out var updateData) && updateData.ValueKind == JsonValueKind.Object
                ? updateData
                : root;

            var uuid = GetString(payload, "uuid");
            if (string.IsNullOrWhiteSpace(uuid))
            {
                return;
            }

            var progress = GetDouble(payload, "progress");
            var downloaded = GetInt(payload, "downloaded");
            var failed = GetInt(payload, "failed");

            if (progress == null && downloaded == null && failed == null)
            {
                return;
            }

            // Only attempt-versioned events may persist progress/counters. An unversioned
            // (legacy) event carries no proof it belongs to the row's current attempt, so
            // persisting it could resurrect a previous attempt's percentage after a retry.
            var progressGeneration = GetLong(payload, "progressGeneration");
            if (progressGeneration == null)
            {
                return;
            }

            await _queueRepository.UpdateProgressForGenerationAsync(
                uuid,
                progress,
                downloaded,
                failed,
                progressGeneration.Value,
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to persist queue progress update.");
        }
    }

    private static string? GetString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static double? GetDouble(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), out var textNumber))
        {
            return textNumber;
        }

        return null;
    }

    private static long? GetLong(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out var textNumber))
        {
            return textNumber;
        }

        return null;
    }

    private static int? GetInt(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var textNumber))
        {
            return textNumber;
        }

        return null;
    }
}
