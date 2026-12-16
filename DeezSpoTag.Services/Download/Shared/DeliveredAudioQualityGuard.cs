using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Download.SoundCloud;
using DeezSpoTag.Services.Download.Soulseek;

namespace DeezSpoTag.Services.Download.Shared;

internal static class DeliveredAudioQualityGuard
{
    /// <summary>
    ///     Minimum delivered bitrate each lossy plan step will accept. Every step still accepts a lossless
    ///     delivery, because lossless always satisfies a lossy step. Without these floors a step could be
    ///     satisfied by a file from a lower tier and the fallback ladder would stop early on worse audio.
    /// </summary>
    private const int MinHighLossyBitrateKbps = 256;

    private const int MinAacBitrateKbps = 128;
    private const int MinOpusBitrateKbps = 96;
    private const int MinLowLossyBitrateKbps = 96;
    private const int MinLowestLossyBitrateKbps = 64;

    public static async Task EnsurePlanStepSatisfiedAsync(
        EngineQueueItemBase payload,
        string filePath,
        string queueUuid,
        DownloadQueueRepository queueRepository,
        IDeezSpoTagListener listener,
        CancellationToken cancellationToken)
    {
        var result = Validate(payload, filePath);
        payload.RequestedQuality = result.RequestedQuality;
        payload.DeliveredQuality = result.DeliveredQuality;
        if (result.Success)
        {
            return;
        }

        RecordRejectedAttempt(payload, result);
        await QueueHelperUtils.UpdatePayloadAsync(
            queueRepository,
            queueUuid,
            payload,
            cancellationToken);
        listener.Send("updateQueue", new
        {
            uuid = queueUuid,
            status = "running",
            engine = payload.Engine,
            quality = payload.Quality,
            requestedQuality = payload.RequestedQuality,
            deliveredQuality = payload.DeliveredQuality,
            autoIndex = payload.AutoIndex,
            fallbackPlan = payload.FallbackPlan,
            fallbackHistory = payload.FallbackHistory
        });
        throw new DeliveredAudioQualityBelowPlanStepException(result.Message);
    }

    public static DeliveredAudioQualityResult Validate(EngineQueueItemBase payload, string filePath)
    {
        var requestedQuality = ResolveCurrentRequestedQuality(payload);

        // Attempt first, judge the actual bytes: doubt at lookup time never keeps a file,
        // and never discards a candidate before its real quality/identity is known.
        var identity = ValidateEmbeddedIdentity(payload, filePath);
        if (!identity.Success)
        {
            return DeliveredAudioQualityResult.Rejected(
                requestedQuality, "Identity mismatch", identity.Message,
                FallbackFailureClassifier.DeliveredIdentityMismatch);
        }

        var duration = AudioDurationGuard.ValidateAgainstPreview(filePath, payload.DurationSeconds);
        if (!duration.Success)
        {
            return DeliveredAudioQualityResult.Rejected(
                requestedQuality, "Duration mismatch", duration.Message,
                FallbackFailureClassifier.DeliveredIdentityMismatch);
        }

        var actual = ActualDownloadQualityLabel.Inspect(payload, filePath);
        if (actual == null)
        {
            return RequiresConclusiveQuality(payload.Engine, requestedQuality)
                ? DeliveredAudioQualityResult.Rejected(
                    requestedQuality,
                    "Quality unverified",
                    $"Requested {FormatRequestedQuality(payload.Engine, requestedQuality)} but the downloaded file could not be inspected for verified quality.")
                : DeliveredAudioQualityResult.Inconclusive(requestedQuality);
        }

        if (IsDeliveredQualityAccepted(payload.Engine, requestedQuality, actual))
        {
            // Conclusive describes the quality evidence: hi-res tiers may demand verified
            // quality, but missing embedded identity/duration facts alone never reject an
            // otherwise verified file.
            _ = identity;
            _ = duration;
            return DeliveredAudioQualityResult.Accepted(requestedQuality, actual.Label);
        }

        return DeliveredAudioQualityResult.Rejected(
            requestedQuality,
            actual.Label,
            $"Requested {FormatRequestedQuality(payload.Engine, requestedQuality)} but the provider delivered {actual.Label}.");
    }

    private static bool RequiresConclusiveQuality(string? engine, string? requestedQuality)
    {
        var normalized = (requestedQuality ?? string.Empty).Trim().ToUpperInvariant();
        if (normalized is "ULTRA_HD_FLAC" or "27" or "HI_RES_LOSSLESS" or "7" or "HI_RES"
            or "FLAC_HI_RES" or "FLAC_HI_RES_LOSSLESS")
        {
            return true;
        }

        // Engine-specific hi-res tiers keep their own positive-evidence rules in
        // IsDeliveredQualityAccepted; an unreadable file cannot satisfy them either.
        return IsTidalEngine(engine)
            && TidalStereoQuality.Normalize(requestedQuality)
                is TidalStereoQualityTier.HiRes or TidalStereoQualityTier.MaxHiRes;
    }

    private sealed record EmbeddedIdentityResult(bool Success, bool Conclusive, string Message);

    /// <summary>
    /// Compares embedded tags with the requested recording. A both-present ISRC
    /// contradiction, or two title/artist contradictions, conclusively rejects. Missing,
    /// unreadable, or single-field evidence stays inconclusive and never rejects by itself.
    /// </summary>
    private static EmbeddedIdentityResult ValidateEmbeddedIdentity(EngineQueueItemBase payload, string filePath)
    {
        try
        {
            using var tagFile = TagLib.File.Create(filePath);
            var expectedIsrc = payload.Isrc?.Trim();
            var actualIsrc = tagFile.Tag.ISRC?.Trim();
            if (!string.IsNullOrWhiteSpace(expectedIsrc)
                && !string.IsNullOrWhiteSpace(actualIsrc)
                && !string.Equals(actualIsrc, expectedIsrc, StringComparison.OrdinalIgnoreCase))
            {
                return new EmbeddedIdentityResult(false, true,
                    $"Delivered audio identity mismatch: ISRC (expected {expectedIsrc}, got {actualIsrc}).");
            }

            var mismatches = 0;
            var compared = 0;
            if (CountMismatch(payload.Title, tagFile.Tag.Title, TrackTitleMatcher.TitlesMatch, ref compared))
            {
                mismatches++;
            }

            var actualArtist = FirstNonEmpty(tagFile.Tag.FirstPerformer, tagFile.Tag.FirstAlbumArtist);
            if (CountMismatch(payload.Artist, actualArtist, TrackTitleMatcher.ArtistsMatch, ref compared))
            {
                mismatches++;
            }

            if (!string.IsNullOrWhiteSpace(expectedIsrc) && !string.IsNullOrWhiteSpace(actualIsrc))
            {
                compared++;
            }

            return mismatches >= 2
                ? new EmbeddedIdentityResult(false, true, "Delivered audio identity mismatch: embedded title and artist do not match the requested recording.")
                : new EmbeddedIdentityResult(true, compared > 0 && mismatches == 0, string.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new EmbeddedIdentityResult(true, false, string.Empty);
        }
    }

    private static bool CountMismatch(
        string? expected,
        string? actual,
        Func<string?, string?, bool> matches,
        ref int compared)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(actual))
        {
            return false;
        }

        compared++;
        return !matches(expected.Trim(), actual.Trim());
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();

    public static void RecordRejectedAttempt(
        EngineQueueItemBase payload,
        DeliveredAudioQualityResult result)
    {
        FallbackAttemptRecorder.RecordCurrent(new(
            payload,
            "rejected",
            result.ErrorClass,
            result.Message));
    }

    private static string ResolveCurrentRequestedQuality(EngineQueueItemBase payload)
    {
        if (payload.AutoIndex >= 0 && payload.AutoIndex < payload.FallbackPlan.Count)
        {
            var step = payload.FallbackPlan[payload.AutoIndex];
            if (string.Equals(step.Engine, payload.Engine, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(step.Quality))
            {
                return step.Quality;
            }
        }

        return payload.Quality;
    }

    private static bool IsDeliveredQualityAccepted(string? engine, string? requestedQuality, ActualAudioQuality actual)
    {
        var normalized = (requestedQuality ?? string.Empty).Trim().ToUpperInvariant();
        if (IsTidalEngine(engine))
        {
            return TidalStereoQuality.Accepts(TidalStereoQuality.Normalize(requestedQuality), actual);
        }

        if (IsSoundCloudEngine(engine))
        {
            return SoundCloudStereoQuality.Accepts(SoundCloudStereoQuality.Normalize(requestedQuality), actual);
        }

        if (IsAmazonEngine(engine))
        {
            return AcceptsAmazonQuality(normalized, actual);
        }

        if (IsSoulseekEngine(engine))
        {
            return AcceptsSoulseekQuality(normalized, actual);
        }

        return AcceptsCatalogQuality(normalized, actual);
    }

    private static bool AcceptsAmazonQuality(string normalized, ActualAudioQuality actual)
        => normalized switch
        {
            "ULTRA_HD_FLAC" => actual.IsLossless
                && actual.BitsPerSample >= 24
                && actual.SampleRate > 0,
            "HD_FLAC" => actual.IsLossless
                && actual.BitsPerSample > 0
                && actual.SampleRate > 0,
            "OPUS" => actual.IsLossless || actual.BitrateKbps >= MinOpusBitrateKbps,
            _ => true
        };

    private static bool AcceptsSoulseekQuality(string normalized, ActualAudioQuality actual)
    {
        // Soulseek exposes explicit bitrate choices, not the broader MP3 classes used by other engines.
        // Recheck the delivered bytes against the same floor used for peer-advertised search facts.
        if (SoulseekQuality.LossyBitrateFloor(normalized) is { } bitrateFloor)
        {
            return actual.IsLossless || actual.BitrateKbps >= bitrateFloor;
        }
        // Soulseek requested quality codes are the engine's own. UNKNOWN is accepted because the user
        // opted into unknown-quality candidates; the scoring service is what rejects them by default.
        // The two FLAC bands carry the same depth and sample-rate floors Qobuz's "27" and "7" use.
        return normalized switch
        {
            "UNKNOWN" => true,
            "FLAC_HI_RES_LOSSLESS" => actual.IsLossless
                && actual.BitsPerSample >= 24
                && actual.SampleRate >= 192000,
            "FLAC_HI_RES" => actual.IsLossless
                && actual.BitsPerSample >= 24
                && actual.SampleRate > 0,
            "LOSSLESS" or "FLAC" => actual.IsLossless && actual.BitsPerSample > 0,
            _ => true
        };
    }

    private static bool AcceptsCatalogQuality(string normalized, ActualAudioQuality actual)
        => normalized switch
        {
            "27" or "HI_RES_LOSSLESS" => actual.IsLossless
                && actual.BitsPerSample >= 24
                && actual.SampleRate > 96000,
            "7" or "HI_RES" or "ULTRA_HD_FLAC" => actual.IsLossless
                && actual.BitsPerSample >= 24
                && actual.SampleRate > 0,
            "6" or "LOSSLESS" or "HD_FLAC" or "9" or "ALAC" => actual.IsLossless
                && actual.BitsPerSample > 0,

            // Lossy tiers carry a real floor. These used to be "!IsLossless || <floor>" and
            // "=> true", which short-circuited to true for every lossy file, so a 96kbps delivery
            // satisfied a 320kbps step and the fallback ladder could settle on a worse file than
            // the step it was standing on.
            "5" or "HIGH" or "3" => actual.IsLossless || actual.BitrateKbps >= MinHighLossyBitrateKbps,
            "AAC" => actual.IsLossless || actual.BitrateKbps >= MinAacBitrateKbps,
            "OPUS" => actual.IsLossless || actual.BitrateKbps >= MinOpusBitrateKbps,
            "1" => actual.IsLossless || actual.BitrateKbps >= MinLowLossyBitrateKbps,
            "LOW" => actual.IsLossless || actual.BitrateKbps >= MinLowestLossyBitrateKbps,
            _ => true
        };

    /// <summary>
    ///     Renders an engine quality code using the label the shared catalog already publishes for it.
    /// </summary>
    /// <remarks>
    ///     Soulseek's codes are engine-specific and numerous, so they are read from the one place that
    ///     already lists them rather than repeated here and in the activity view.
    /// </remarks>
    private static string ResolveCatalogLabel(string? quality, string fallback)
    {
        if (string.IsNullOrWhiteSpace(quality))
        {
            return fallback;
        }

        var normalized = quality.Trim();
        return QualityCatalog.GetEngineQualityOptions()
            .TryGetValue(SoulseekQueueItem.EngineId, out var options)
            ? options.FirstOrDefault(option => string.Equals(option.Value, normalized, StringComparison.OrdinalIgnoreCase))?.Label
                ?? normalized
            : normalized;
    }

    private static bool IsSoulseekEngine(string? engine)
        => string.Equals(engine?.Trim(), "soulseek", StringComparison.OrdinalIgnoreCase);

    private static bool IsAmazonEngine(string? engine)
        => string.Equals(engine?.Trim(), "amazon", StringComparison.OrdinalIgnoreCase);

    private static bool IsTidalEngine(string? engine)
        => string.Equals(engine?.Trim(), "tidal", StringComparison.OrdinalIgnoreCase);

    private static bool IsSoundCloudEngine(string? engine)
        => string.Equals(engine?.Trim(), SoundCloudQueueItem.EngineId, StringComparison.OrdinalIgnoreCase);

    private static string FormatRequestedQuality(string? engine, string? quality)
    {
        if (IsTidalEngine(engine))
        {
            return TidalStereoQuality.FormatRequested(quality);
        }

        if (IsSoundCloudEngine(engine))
        {
            return SoundCloudStereoQuality.FormatRequested(quality);
        }

        if (IsSoulseekEngine(engine))
        {
            return ResolveCatalogLabel(quality, SoulseekQualityInfo.UnknownCode);
        }

        var normalized = (quality ?? string.Empty).Trim().ToUpperInvariant();
        return normalized switch
        {
            "27" or "HI_RES_LOSSLESS" => "24-bit Max Hi-Res",
            "7" or "HI_RES" => "24-bit Hi-Res",
            "ULTRA_HD_FLAC" => "24-bit Ultra HD FLAC",
            _ => string.IsNullOrWhiteSpace(quality) ? engine ?? "requested quality" : quality
        };
    }
}

internal sealed record DeliveredAudioQualityResult(
    bool Success,
    bool Conclusive,
    string RequestedQuality,
    string DeliveredQuality,
    string Message,
    string ErrorClass = FallbackFailureClassifier.QualityBelowRequested)
{
    public static DeliveredAudioQualityResult Accepted(string requested, string delivered)
        => new(true, true, requested, delivered, string.Empty);

    public static DeliveredAudioQualityResult Inconclusive(string requested)
        => new(true, false, requested, "Quality unverified", string.Empty);

    public static DeliveredAudioQualityResult Rejected(
        string requested,
        string delivered,
        string message,
        string errorClass = FallbackFailureClassifier.QualityBelowRequested)
        => new(false, true, requested, delivered, message, errorClass);
}

internal sealed class DeliveredAudioQualityBelowPlanStepException : InvalidOperationException
{
    public DeliveredAudioQualityBelowPlanStepException(string message) : base(message)
    {
    }
}
