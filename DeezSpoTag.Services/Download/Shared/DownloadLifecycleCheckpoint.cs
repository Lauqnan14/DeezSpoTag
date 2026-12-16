using System.Text.Json;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Utils;

namespace DeezSpoTag.Services.Download.Shared;

internal static class DownloadLifecycleCheckpoint
{
    private const string PendingStage = "pending";
    private const string CompletedStage = "completed";

    public static bool TryResume(EngineQueueItemBase payload, out string audioPath)
    {
        audioPath = string.Empty;
        if (!payload.AudioAcquired || string.IsNullOrWhiteSpace(payload.AcquiredAudioPath))
        {
            return false;
        }

        var ioPath = DownloadPathResolver.ResolveIoPath(payload.AcquiredAudioPath);
        try
        {
            var file = new FileInfo(ioPath);
            if (!file.Exists || file.Length <= 0)
            {
                ClearAcquisition(payload);
                return false;
            }

            var validation = DeliveredAudioQualityGuard.Validate(payload, ioPath);
            if (!validation.Success)
            {
                ClearAcquisition(payload);
                return false;
            }

            audioPath = ioPath;
            payload.AcquiredFileSizeBytes = file.Length;
            payload.AcquiredDeliveredQuality = validation.DeliveredQuality;
            payload.FinalizationStage = PendingStage;
            return true;
        }
        catch (IOException)
        {
            ClearAcquisition(payload);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            ClearAcquisition(payload);
            return false;
        }
    }

    public static bool TryAdoptExistingAudio(EngineQueueItemBase payload)
    {
        if (payload.AudioAcquired || string.IsNullOrWhiteSpace(payload.FilePath))
        {
            return false;
        }

        return TryAdoptExistingAudioAtPath(payload, payload.FilePath);
    }

    public static bool TryAdoptExistingAudioAtPath(EngineQueueItemBase payload, string audioPath)
    {
        if (payload.AudioAcquired || string.IsNullOrWhiteSpace(audioPath))
        {
            return false;
        }

        var ioPath = DownloadPathResolver.ResolveIoPath(audioPath);
        try
        {
            var file = new FileInfo(ioPath);
            if (!file.Exists || file.Length <= 0)
            {
                return false;
            }

            var validation = DeliveredAudioQualityGuard.Validate(payload, ioPath);
            if (!validation.Success)
            {
                return false;
            }

            payload.RequestedQuality = validation.RequestedQuality;
            payload.DeliveredQuality = validation.DeliveredQuality;
            payload.AudioAcquired = true;
            payload.AcquiredAudioPath = DownloadPathResolver.NormalizeDisplayPath(ioPath);
            payload.AcquiredRequestedQuality = validation.RequestedQuality;
            payload.AcquiredDeliveredQuality = validation.DeliveredQuality;
            payload.AcquiredEngine = payload.Engine;
            payload.AcquiredFileSizeBytes = file.Length;
            payload.FinalizationStage = PendingStage;
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static async Task PersistAcquiredAsync(
        DownloadQueueRepository repository,
        string queueUuid,
        EngineQueueItemBase payload,
        string audioPath,
        CancellationToken cancellationToken)
    {
        var ioPath = DownloadPathResolver.ResolveIoPath(audioPath);
        var file = new FileInfo(ioPath);
        if (!file.Exists || file.Length <= 0)
        {
            throw new InvalidOperationException($"Downloaded file missing or empty: {audioPath}");
        }

        payload.AudioAcquired = true;
        payload.AcquiredAudioPath = DownloadPathResolver.NormalizeDisplayPath(audioPath);
        payload.AcquiredRequestedQuality = payload.RequestedQuality;
        payload.AcquiredDeliveredQuality = payload.DeliveredQuality;
        payload.AcquiredEngine = payload.Engine;
        payload.AcquiredFileSizeBytes = file.Length;
        payload.FinalizationStage = PendingStage;
        payload.FinalizationError = string.Empty;
        payload.FinalizationInnerError = string.Empty;
        payload.FinalizationRetryAtUtc = null;
        await repository.UpdatePayloadAsync(queueUuid, JsonSerializer.Serialize(payload), cancellationToken);
    }

    internal sealed record DownloadFinalizationFailureContext(
        DownloadQueueRepository Repository,
        DownloadRetryScheduler RetryScheduler,
        IDeezSpoTagListener Listener,
        string QueueUuid,
        string Engine,
        EngineQueueItemBase Payload,
        DownloadFinalizationException Failure);

    public static async Task PersistFinalizationFailureAsync(
        DownloadFinalizationFailureContext context,
        CancellationToken cancellationToken)
    {
        var retryAt = DateTimeOffset.UtcNow.AddSeconds(15);
        context.Payload.FinalizationStage = context.Failure.Stage;
        context.Payload.FinalizationError = context.Failure.OriginalMessage;
        context.Payload.FinalizationInnerError = context.Failure.GetBaseException().Message;
        context.Payload.FinalizationRetryAtUtc = retryAt;
        if (string.Equals(context.Failure.Stage, DownloadFinalizationStage.ArtworkPrefetch, StringComparison.Ordinal))
        {
            // Keep the artwork operation's immediate context while the general finalization
            // fields retain the underlying cause used for diagnostics and resume decisions.
            context.Payload.PrefetchedArtworkError = context.Failure.Message;
        }

        await context.Repository.UpdatePayloadAsync(context.QueueUuid, JsonSerializer.Serialize(context.Payload), cancellationToken);
        // A finalization failure with budget remaining returns straight to the queued state;
        // refusal (budget spent) marks the final failure instead.
        var scheduled = await context.RetryScheduler.ScheduleRetryAsync(context.QueueUuid, context.Engine, context.Failure.UserMessage, cancellationToken);
        if (!scheduled)
        {
            await context.Repository.UpdateStatusAsync(
                context.QueueUuid,
                "failed",
                context.Failure.UserMessage,
                cancellationToken: cancellationToken);
        }
        var current = await context.Repository.GetByUuidAsync(context.QueueUuid, cancellationToken);
        context.Listener.Send("updateQueue", new
        {
            uuid = context.QueueUuid,
            status = scheduled ? "queued" : "failed",
            progress = scheduled ? (double?)0 : null,
            progressGeneration = current?.ProgressGeneration,
            error = context.Failure.UserMessage,
            audioAcquired = context.Payload.AudioAcquired,
            finalizationStage = context.Failure.Stage,
            finalizationRetryAtUtc = retryAt
        });
    }

    public static void MarkCompleted(EngineQueueItemBase payload)
    {
        payload.FinalizationStage = CompletedStage;
        payload.FinalizationError = string.Empty;
        payload.FinalizationInnerError = string.Empty;
        payload.FinalizationRetryAtUtc = null;
    }

    public static void ClearAcquisition(EngineQueueItemBase payload)
    {
        payload.AudioAcquired = false;
        payload.AcquiredAudioPath = string.Empty;
        payload.AcquiredRequestedQuality = string.Empty;
        payload.AcquiredDeliveredQuality = string.Empty;
        payload.AcquiredEngine = string.Empty;
        payload.AcquiredFileSizeBytes = 0;
        payload.FinalizationStage = string.Empty;
        payload.FinalizationError = string.Empty;
        payload.FinalizationInnerError = string.Empty;
        payload.FinalizationRetryAtUtc = null;
    }
}

internal static class DownloadFinalizationStage
{
    public const string AudioConversion = "audio_conversion";
    public const string ArtworkPrefetch = "artwork_prefetch";
    public const string TagWriting = "tag_writing";
    public const string ArtworkEmbedding = "artwork_embedding";
    public const string FinalVerification = "final_verification";
}

internal sealed class DownloadFinalizationException : InvalidOperationException
{
    public DownloadFinalizationException(string stage, string userMessage, Exception cause)
        : base(cause.Message, cause)
    {
        Stage = stage;
        UserMessage = userMessage;
        OriginalMessage = cause.GetBaseException().Message;
    }

    public string Stage { get; }
    public string UserMessage { get; }
    public string OriginalMessage { get; }
}
