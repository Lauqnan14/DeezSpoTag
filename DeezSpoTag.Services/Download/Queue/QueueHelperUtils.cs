using System.Text.Json;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Utils;
using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Services.Download.Queue;

internal static class QueueHelperUtils
{
    public sealed record PayloadUpdateMutators<TQueueItem>(
        Action<TQueueItem, string> SetFilePath,
        Action<TQueueItem, double> SetTotalSize,
        Action<TQueueItem, double> SetProgress,
        Action<TQueueItem, int> SetDownloaded);

    public sealed record UpdatePayloadRequest<TQueueItem>(
        DownloadQueueRepository QueueRepository,
        string QueueUuid,
        TQueueItem Payload,
        string FilePath,
        double FileSizeMb,
        int ItemSize,
        PayloadUpdateMutators<TQueueItem> Mutators);

    public sealed record FinalDestinationMutators<TQueueItem>(
        Func<TQueueItem, Dictionary<string, string>> GetFinalDestinations,
        Action<TQueueItem, Dictionary<string, string>> SetFinalDestinations,
        PayloadUpdateMutators<TQueueItem> PayloadMutators);

    public sealed record UpdateFinalDestinationPayloadRequest<TQueueItem>(
        DownloadQueueRepository QueueRepository,
        string QueueUuid,
        TQueueItem Payload,
        string FilePath,
        double FileSizeMb,
        int ItemSize,
        List<Dictionary<string, object>> Files,
        FinalDestinationMutators<TQueueItem> Mutators);

    public static TQueueItem? DeserializeQueueItem<TQueueItem>(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<TQueueItem>(payloadJson);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return default;
        }
    }

    public static async Task UpdateFinalDestinationPayloadAsync<TQueueItem>(
        UpdateFinalDestinationPayloadRequest<TQueueItem> request,
        CancellationToken cancellationToken)
    {
        var normalizedPath = DownloadPathResolver.NormalizeDisplayPath(request.FilePath);
        request.Mutators.PayloadMutators.SetFilePath(request.Payload, normalizedPath);
        var finalDestinations = FinalDestinationTracker.EnsureMap(request.Mutators.GetFinalDestinations(request.Payload));
        request.Mutators.SetFinalDestinations(request.Payload, finalDestinations);
        FinalDestinationTracker.SeedIdentityEntries(finalDestinations, normalizedPath, request.Files);
        request.Mutators.PayloadMutators.SetTotalSize(request.Payload, request.FileSizeMb);
        request.Mutators.PayloadMutators.SetProgress(request.Payload, 100);
        request.Mutators.PayloadMutators.SetDownloaded(request.Payload, Math.Max(request.ItemSize, 1));
        var json = JsonSerializer.Serialize(request.Payload);
        var finalDestinationsJson = FinalDestinationTracker.Serialize(finalDestinations);
        await request.QueueRepository.UpdateFinalDestinationsAsync(request.QueueUuid, finalDestinationsJson, json, cancellationToken);
    }

    public static async Task UpdatePayloadAsync<TQueueItem>(
        UpdatePayloadRequest<TQueueItem> request,
        CancellationToken cancellationToken)
    {
        request.Mutators.SetFilePath(request.Payload, DownloadPathResolver.NormalizeDisplayPath(request.FilePath));
        request.Mutators.SetTotalSize(request.Payload, request.FileSizeMb);
        request.Mutators.SetProgress(request.Payload, 100);
        request.Mutators.SetDownloaded(request.Payload, Math.Max(request.ItemSize, 1));
        var json = JsonSerializer.Serialize(request.Payload);
        await request.QueueRepository.UpdatePayloadAsync(request.QueueUuid, json, cancellationToken);
    }

    public static async Task UpdatePayloadAsync<TQueueItem>(
        DownloadQueueRepository queueRepository,
        string queueUuid,
        TQueueItem payload,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(payload);
        await queueRepository.UpdatePayloadAsync(queueUuid, json, cancellationToken);
    }

    public static async Task PersistExpectedStagingPathAsync<TQueueItem>(
        DownloadQueueRepository queueRepository,
        string queueUuid,
        TQueueItem payload,
        string filePath,
        CancellationToken cancellationToken)
        where TQueueItem : EngineQueueItemBase
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        var normalizedPath = DownloadPathResolver.NormalizeDisplayPath(filePath);
        payload.FilePath = normalizedPath;
        if (!payload.Files.Any(file => HasMatchingPath(file, normalizedPath)))
        {
            payload.Files.Add(new Dictionary<string, object> { ["path"] = normalizedPath });
        }

        var json = JsonSerializer.Serialize(payload);
        await queueRepository.UpdatePayloadAsync(queueUuid, json, cancellationToken);
    }

    private static bool HasMatchingPath(IReadOnlyDictionary<string, object> file, string path)
    {
        return TryPathEquals(file, "path", path)
               || TryPathEquals(file, "Path", path)
               || TryPathEquals(file, "filePath", path)
               || TryPathEquals(file, "FilePath", path)
               || TryPathEquals(file, "outputPath", path)
               || TryPathEquals(file, "OutputPath", path);
    }

    private static bool TryPathEquals(IReadOnlyDictionary<string, object> file, string key, string path)
    {
        return file.TryGetValue(key, out var value)
               && value is string candidate
               && string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase);
    }

    public static double TryGetFileSizeMb(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return 0;
        }

        var ioPath = DownloadPathResolver.ResolveIoPath(filePath);
        if (!File.Exists(ioPath))
        {
            return 0;
        }

        try
        {
            var info = new FileInfo(ioPath);
            return info.Length / 1024d / 1024d;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return 0;
        }
    }

    public static bool OutputExists(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var ioPath = DownloadPathResolver.ResolveIoPath(filePath);
        return File.Exists(ioPath);
    }

    public static async Task SendRunningStartedAsync(
        DownloadQueueRepository queueRepository,
        IDeezSpoTagListener listener,
        string queueUuid,
        int downloaded,
        int failed,
        long progressGeneration,
        CancellationToken cancellationToken)
    {
        await queueRepository.UpdateStatusAsync(
            queueUuid,
            "running",
            downloaded: downloaded,
            failed: failed,
            progress: 0,
            cancellationToken: cancellationToken);

        listener.SendStartDownload(queueUuid);
        listener.Send("updateQueue", new
        {
            uuid = queueUuid,
            status = "running",
            progress = 0,
            progressGeneration,
            downloaded,
            failed
        });
    }

    public static Func<double, double, Task> CreateProgressReporter(
        DownloadQueueRepository queueRepository,
        IDeezSpoTagListener listener,
        string queueUuid,
        long progressGeneration,
        ILogger logger,
        string logMessage,
        CancellationToken cancellationToken)
    {
        var lastProgress = -1d;
        var lastUpdate = DateTimeOffset.UtcNow;
        var gate = new object();
        const double MinProgressDelta = 0.25d;

        return async (progress, speedMbps) =>
        {
            var safeSpeedMbps = Math.Max(0, speedMbps);
            DeezSpoTagSpeedTracker.ReportSpeed(queueUuid, safeSpeedMbps * 1024d * 1024d / 8d);

            var normalized = Math.Clamp(progress, 0, 95);
            var now = DateTimeOffset.UtcNow;
            var shouldSend = false;
            var progressToSend = 0d;

            lock (gate)
            {
                var baseline = lastProgress < 0 ? 0 : lastProgress;
                if (normalized < baseline)
                {
                    normalized = baseline;
                }

                var shouldEmitSnapshot = (now - lastUpdate).TotalSeconds >= 1 && normalized > lastProgress;
                if (lastProgress < 0
                    || normalized >= 100
                    || normalized - lastProgress >= MinProgressDelta
                    || shouldEmitSnapshot)
                {
                    lastProgress = normalized;
                    lastUpdate = now;
                    shouldSend = true;
                    progressToSend = normalized;
                }
            }

            if (!shouldSend)
            {
                return;
            }

            try
            {
                var applied = await queueRepository.UpdateProgressForGenerationAsync(
                    queueUuid, progressToSend, downloaded: null, failed: null, progressGeneration, cancellationToken);
                if (!applied)
                {
                    // A newer attempt owns this row now; a late callback from this attempt
                    // must neither persist nor broadcast its percentage.
                    return;
                }

                listener.Send("updateQueue", new
                {
                    uuid = queueUuid,
                    progress = progressToSend,
                    progressGeneration,
                    speedMbps = safeSpeedMbps
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug(ex, "{Context} (queue {QueueUuid})", logMessage, queueUuid);                }
            }
        };
    }
}
