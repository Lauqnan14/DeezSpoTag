using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Utils;

namespace DeezSpoTag.Services.Download.Queue;

/// <summary>
/// The original identity matrix's typed answer for one platform, persisted with the
/// queue item so later audio dispatch never has to ask the catalog again: an approved
/// ID downloads directly, a completed negative is conclusive for that step, and a
/// failed or unknown answer stays non-conclusive (recoverable, never absence).
/// </summary>
public sealed record MatrixPlatformOutcome(
    string Platform,
    string Status,
    string? FailureClass = null,
    string? Detail = null,
    IReadOnlyList<LookupRouteEvidence>? LookupEvidence = null)
{
    public const string Resolved = "resolved";
    public const string CompletedEmpty = "completed_empty";
    public const string CompletedQualityUnavailable = "completed_quality_unavailable";
    public const string Failed = "failed";
    public const string Unknown = "unknown";
}

public static class QueuePreResolutionPayload
{
    private const string ResolutionStatusPascalKey = "ResolutionStatus";
    private const string ResolutionStatusCamelKey = "resolutionStatus";
    private const string ResolutionErrorPascalKey = "ResolutionError";
    private const string ResolutionErrorCamelKey = "resolutionError";

    public const string Pending = "pending";
    public const string Resolving = "resolving";
    public const string Resolved = "resolved";
    public const string Failed = "failed";

    public sealed record ResolutionResult(
        string Engine,
        string? SourceUrl,
        string? Quality,
        int? AutoIndex,
        IReadOnlyList<FallbackPlanStep>? FallbackPlan,
        string? Error,
        string? Isrc = null,
        string? DeezerId = null,
        string? DeezerAlbumId = null,
        string? DeezerArtistId = null,
        string? SpotifyId = null,
        string? SpotifyAlbumId = null,
        string? SpotifyArtistId = null,
        string? AppleId = null,
        string? AppleAlbumId = null,
        string? AppleArtistId = null,
        string? AppleAlbumName = null,
        string? AppleArtistName = null,
        string? AppleIsrc = null,
        int? AppleDurationMs = null,
        string? QobuzId = null,
        string? TidalId = null,
        string? AmazonId = null,
        int? DurationMs = null,
        long? DestinationFolderId = null,
        string? ContentType = null,
        string? Album = null,
        string? AlbumArtist = null,
        string? DisplayCoverUrl = null,
        string? DisplayCoverIdentityKey = null,
        bool DisplayCoverCleared = false,
        ResolvedMetadata? Metadata = null,
        IReadOnlyList<FallbackAttempt>? FallbackHistory = null,
        /// <summary>Fallback Search only: the accepted alternate-edition seed handed to the matrix.</summary>
        string? FallbackSeedCatalog = null,
        string? FallbackSeedId = null,
        string? FallbackSeedUrl = null,
        string? FallbackSeedTitle = null,
        string? FallbackSeedArtist = null,
        string? FallbackSeedAlbum = null,
        string? FallbackSeedIsrc = null,
        int? FallbackSeedDurationMs = null,
        int? FallbackSeedGeneration = null,
        IReadOnlyList<string>? FallbackSeedTriedKeys = null,
        /// <summary>Fallback Search only: identities the shared matrix mapped from the seed, in saved-plan order.</summary>
        IReadOnlyList<DeezSpoTag.Services.Download.Shared.FallbackSeedMappedCandidate>? FallbackSeedMappedCandidates = null,
        IReadOnlyList<string>? FallbackSeedAttemptedStepIds = null,
        string? FallbackSeedMappedEngine = null,
        string? FallbackSeedMappedId = null,
        string? FallbackSeedMappedUrl = null,
        string? FallbackSeedMappedStepId = null,
        /// <summary>Original-matrix outcomes for this recording; null leaves any persisted outcomes untouched.</summary>
        IReadOnlyList<MatrixPlatformOutcome>? MatrixOutcomes = null);

    public sealed record ResolvedMetadata(
        string? Title = null,
        string? Artist = null,
        string? Album = null,
        string? AlbumArtist = null,
        string? Cover = null,
        IReadOnlyList<string>? Genres = null,
        string? Label = null,
        string? Copyright = null,
        bool? Explicit = null,
        string? Composer = null,
        string? ReleaseDate = null,
        int? TrackNumber = null,
        int? DiscNumber = null,
        int? TrackTotal = null,
        int? DiscTotal = null,
        string? Url = null,
        string? Barcode = null,
        double? Danceability = null,
        double? Energy = null,
        double? Valence = null,
        double? Acousticness = null,
        double? Instrumentalness = null,
        double? Speechiness = null,
        double? Loudness = null,
        double? Tempo = null,
        int? TimeSignature = null,
        double? Liveness = null,
        string? MusicKey = null);

    public static JsonObject ParseOrEmpty(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(payloadJson) as JsonObject ?? new JsonObject();
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return new JsonObject();
        }
    }

    public static string ReadStatus(JsonObject payload)
        => ReadString(payload, ResolutionStatusPascalKey)
           ?? ReadString(payload, ResolutionStatusCamelKey)
           ?? Pending;

    public static bool HasUsableResolvedIdentity(JsonObject payload, string engine)
    {
        // A Fallback Search mapped selection is usable for its own engine even though the
        // requested edition's saved IDs and SourceUrl are intentionally untouched.
        if (HasFallbackSeedMappedSelection(payload, engine))
        {
            return true;
        }

        var normalizedEngine = engine.ToLowerInvariant();
        if (normalizedEngine is not ("qobuz" or "tidal" or "amazon" or "deezer")) return true;

        var url = ReadResolvedSourceUrl(payload) ?? ReadString(payload, "SourceUrl") ?? ReadString(payload, "sourceUrl");

        // Deezer episodes/podcasts are not fallback-plan track steps: the episode
        // processor works from the episode payload itself, so a resolved episode
        // keeps the historical short-circuit instead of forcing a track-identity
        // re-resolution it can never satisfy with a track id.
        if (normalizedEngine == "deezer" && IsDeezerEpisodePayload(payload, url))
        {
            return true;
        }

        var resolvedEngine = ReadResolvedEngine(payload);
        if (!string.IsNullOrWhiteSpace(resolvedEngine)
            && !string.Equals(resolvedEngine, engine, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return normalizedEngine switch
        {
            "qobuz" => int.TryParse(ReadString(payload, "QobuzId") ?? ReadString(payload, "qobuzId")
                ?? EngineLinkParser.TryExtractQobuzTrackId(url), out var qobuzId) && qobuzId > 0,
            "tidal" => long.TryParse(ReadString(payload, "TidalId") ?? ReadString(payload, "tidalId")
                ?? EngineLinkParser.TryExtractTidalTrackId(url), out var tidalId) && tidalId > 0,
            "amazon" => !string.IsNullOrWhiteSpace(EngineLinkParser.NormalizeAmazonTrackId(
                ReadString(payload, "AmazonId") ?? ReadString(payload, "amazonId"))
                ?? EngineLinkParser.TryExtractAmazonTrackId(url, EngineLinkParser.RegexTimeout)),
            "deezer" => TrackIdNormalization.NormalizeDeezerTrackIdOrNull(
                    ReadString(payload, "DeezerId") ?? ReadString(payload, "deezerId")) is not null
                || EngineLinkParser.TryExtractDeezerTrackId(url) is not null,
            _ => true
        };
    }

    private static bool IsDeezerEpisodePayload(JsonObject payload, string? url)
    {
        var contentType = ReadString(payload, "ContentType") ?? ReadString(payload, "contentType");
        if (string.Equals(contentType, "podcast", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var collectionType = ReadString(payload, "CollectionType") ?? ReadString(payload, "collectionType");
        if (string.Equals(collectionType, "episode", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return url is not null && url.Contains("/episode/", StringComparison.OrdinalIgnoreCase);
    }

    public static DateTimeOffset? ReadResolvedAt(JsonObject payload)
        => ReadDateTimeOffset(payload, "ResolvedAtUtc")
           ?? ReadDateTimeOffset(payload, "resolvedAtUtc");

    public static DateTimeOffset? ReadFailedAt(JsonObject payload)
        => ReadDateTimeOffset(payload, "ResolutionFailedAtUtc")
           ?? ReadDateTimeOffset(payload, "resolutionFailedAtUtc");

    public static string? ReadResolvedSourceUrl(JsonObject payload)
        => ReadString(payload, "ResolvedSourceUrl")
           ?? ReadString(payload, "resolvedSourceUrl");

    public static string? ReadResolvedEngine(JsonObject payload)
        => ReadString(payload, "ResolvedEngine")
           ?? ReadString(payload, "resolvedEngine");

    public static string? ReadFallbackSeedCatalog(JsonObject payload)
        => ReadString(payload, "FallbackSeedCatalog")
           ?? ReadString(payload, "fallbackSeedCatalog");

    public static string? ReadFallbackSeedId(JsonObject payload)
        => ReadString(payload, "FallbackSeedId")
           ?? ReadString(payload, "fallbackSeedId");

    public static string? ReadFallbackSeedUrl(JsonObject payload)
        => ReadString(payload, "FallbackSeedUrl")
           ?? ReadString(payload, "fallbackSeedUrl");

    public static string? ReadFallbackSeedTitle(JsonObject payload)
        => ReadString(payload, "FallbackSeedTitle")
           ?? ReadString(payload, "fallbackSeedTitle");

    public static string? ReadFallbackSeedArtist(JsonObject payload)
        => ReadString(payload, "FallbackSeedArtist")
           ?? ReadString(payload, "fallbackSeedArtist");

    public static string? ReadFallbackSeedAlbum(JsonObject payload)
        => ReadString(payload, "FallbackSeedAlbum")
           ?? ReadString(payload, "fallbackSeedAlbum");

    public static string? ReadFallbackSeedIsrc(JsonObject payload)
        => ReadString(payload, "FallbackSeedIsrc")
           ?? ReadString(payload, "fallbackSeedIsrc");

    public static int? ReadFallbackSeedDurationMs(JsonObject payload)
        => ReadInt(payload, "FallbackSeedDurationMs", "fallbackSeedDurationMs");

    public static int? ReadFallbackSeedGeneration(JsonObject payload)
        => ReadInt(payload, "FallbackSeedGeneration", "fallbackSeedGeneration");

    public static IReadOnlyList<string> ReadFallbackSeedTriedKeys(JsonObject payload)
        => ReadStringList(payload, "FallbackSeedTriedKeys", "fallbackSeedTriedKeys");

    public static IReadOnlyList<string> ReadFallbackSeedAttemptedStepIds(JsonObject payload)
        => ReadStringList(payload, "FallbackSeedAttemptedStepIds", "fallbackSeedAttemptedStepIds");

    public static IReadOnlyList<DeezSpoTag.Services.Download.Shared.FallbackSeedMappedCandidate> ReadFallbackSeedMappedCandidates(JsonObject payload)
    {
        foreach (var key in new[] { "FallbackSeedMappedCandidates", "fallbackSeedMappedCandidates" })
        {
            if (payload[key] is JsonArray)
            {
                try
                {
                    return payload[key]!.Deserialize<List<DeezSpoTag.Services.Download.Shared.FallbackSeedMappedCandidate>>() ?? [];
                }
                catch (JsonException)
                {
                    return [];
                }
            }
        }

        return [];
    }

    public static string? ReadFallbackSeedMappedEngine(JsonObject payload)
        => ReadString(payload, "FallbackSeedMappedEngine")
           ?? ReadString(payload, "fallbackSeedMappedEngine");

    public static string? ReadFallbackSeedMappedId(JsonObject payload)
        => ReadString(payload, "FallbackSeedMappedId")
           ?? ReadString(payload, "fallbackSeedMappedId");

    public static string? ReadFallbackSeedMappedUrl(JsonObject payload)
        => ReadString(payload, "FallbackSeedMappedUrl")
           ?? ReadString(payload, "fallbackSeedMappedUrl");

    public static string? ReadFallbackSeedMappedStepId(JsonObject payload)
        => ReadString(payload, "FallbackSeedMappedStepId")
           ?? ReadString(payload, "fallbackSeedMappedStepId");

    public static bool HasFallbackSeedMappedSelection(JsonObject payload, string engine)
    {
        var mappedEngine = ReadFallbackSeedMappedEngine(payload);
        var mappedId = ReadFallbackSeedMappedId(payload);
        var mappedUrl = ReadFallbackSeedMappedUrl(payload);
        var mappedStepId = ReadFallbackSeedMappedStepId(payload);
        if (string.IsNullOrWhiteSpace(mappedEngine)
            || string.IsNullOrWhiteSpace(mappedId)
            || string.IsNullOrWhiteSpace(mappedUrl)
            || string.IsNullOrWhiteSpace(mappedStepId)
            || !string.Equals(mappedEngine, engine, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var autoIndex = ReadInt(payload, "AutoIndex", "autoIndex");
        if (autoIndex is null)
        {
            return true;
        }

        var candidates = ReadFallbackSeedMappedCandidates(payload);
        return candidates.Any(candidate =>
            string.Equals(candidate.StepId, mappedStepId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.Engine, mappedEngine, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.Id, mappedId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.Url, mappedUrl, StringComparison.Ordinal));
    }

    public static IReadOnlyList<MatrixPlatformOutcome> ReadMatrixOutcomes(JsonObject payload)
    {
        foreach (var key in new[] { "MatrixOutcomes", "matrixOutcomes" })
        {
            if (payload[key] is JsonArray)
            {
                try
                {
                    return payload[key]!.Deserialize<List<MatrixPlatformOutcome>>() ?? [];
                }
                catch (JsonException)
                {
                    return [];
                }
            }
        }

        return [];
    }

    public static MatrixPlatformOutcome? ReadMatrixOutcome(JsonObject payload, string engine)
        => ReadMatrixOutcomes(payload).FirstOrDefault(outcome =>
            string.Equals(outcome.Platform, engine, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The shared error class a skipped matrix step records from its persisted original
    /// outcome. Only a completed negative (empty or quality-unavailable) is conclusive
    /// absence for the step; failed and unknown answers stay non-conclusive.
    /// </summary>
    public static string MatrixOutcomeErrorClass(MatrixPlatformOutcome? outcome)
        => outcome?.Status switch
        {
            MatrixPlatformOutcome.CompletedEmpty => FallbackFailureClassifier.Unavailable,
            MatrixPlatformOutcome.CompletedQualityUnavailable => FallbackFailureClassifier.QualityBelowRequested,
            MatrixPlatformOutcome.Failed => string.IsNullOrWhiteSpace(outcome.FailureClass)
                ? FallbackFailureClassifier.IdentityUnresolved
                : outcome.FailureClass,
            _ => FallbackFailureClassifier.IdentityUnresolved
        };

    public static bool IsResolved(JsonObject payload)
    {
        var status = ReadStatus(payload);
        return string.Equals(status, Resolved, StringComparison.OrdinalIgnoreCase)
               && !string.IsNullOrWhiteSpace(ReadResolvedSourceUrl(payload));
    }

    public static bool IsResolving(JsonObject payload)
        => string.Equals(ReadStatus(payload), Resolving, StringComparison.OrdinalIgnoreCase);

    public static bool IsFailedOnCooldown(JsonObject payload, TimeSpan retryDelay, DateTimeOffset now)
    {
        if (!string.Equals(ReadStatus(payload), Failed, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var failedAt = ReadFailedAt(payload);
        return failedAt.HasValue && now - failedAt.Value < retryDelay;
    }

    public static void MarkResolving(JsonObject payload, DateTimeOffset now)
    {
        SetResolutionPair(payload, ResolutionStatusPascalKey, ResolutionStatusCamelKey, Resolving);
        SetResolutionPair(payload, "ResolutionStartedAtUtc", "resolutionStartedAtUtc", now);
        SetResolutionPair(payload, ResolutionErrorPascalKey, ResolutionErrorCamelKey, string.Empty);
    }

    public static void ApplyHistory(JsonObject payload, ResolutionResult result)
    {
        if (result.FallbackHistory == null || result.FallbackHistory.Count == 0)
        {
            return;
        }

        var history = (payload["FallbackHistory"] ?? payload["fallbackHistory"])
            ?.Deserialize<List<FallbackAttempt>>() ?? [];
        history.AddRange(result.FallbackHistory.Except(history));
        payload["FallbackHistory"] = JsonSerializer.SerializeToNode(history);
        payload.Remove("fallbackHistory");
    }

    /// <summary>
    /// Writes only recording-identity facts. Accepted matrix identities must survive an
    /// audio-resolution failure, so this writer is shared by the success and failure paths.
    /// It never writes resolution status, engine, quality, source URL, timestamps or errors.
    /// </summary>
    public static void ApplyIdentityEvidence(JsonObject payload, ResolutionResult result)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(result);

        SetResolutionPairIfPresent(payload, "Isrc", "isrc", result.Isrc);
        SetResolutionPairIfPresent(payload, "DeezerId", "deezerId", result.DeezerId);
        SetResolutionPairIfPresent(payload, "DeezerAlbumId", "deezerAlbumId", result.DeezerAlbumId);
        SetResolutionPairIfPresent(payload, "DeezerArtistId", "deezerArtistId", result.DeezerArtistId);
        SetResolutionPairIfPresent(payload, "SpotifyId", "spotifyId", result.SpotifyId);
        SetResolutionPairIfPresent(payload, "SpotifyAlbumId", "spotifyAlbumId", result.SpotifyAlbumId);
        SetResolutionPairIfPresent(payload, "SpotifyArtistId", "spotifyArtistId", result.SpotifyArtistId);
        SetResolutionPairIfPresent(payload, "AppleId", "appleId", result.AppleId);
        SetResolutionPairIfPresent(payload, "AppleAlbumId", "appleAlbumId", result.AppleAlbumId);
        SetResolutionPairIfPresent(payload, "AppleArtistId", "appleArtistId", result.AppleArtistId);
        SetResolutionPairIfPresent(payload, "AppleAlbumName", "appleAlbumName", result.AppleAlbumName);
        SetResolutionPairIfPresent(payload, "AppleArtistName", "appleArtistName", result.AppleArtistName);
        SetResolutionPairIfPresent(payload, "AppleIsrc", "appleIsrc", result.AppleIsrc);
        if (result.AppleDurationMs.HasValue && result.AppleDurationMs.Value > 0)
        {
            SetResolutionPair(payload, "AppleDurationMs", "appleDurationMs", result.AppleDurationMs.Value);
        }
        SetResolutionPairIfPresent(payload, "QobuzId", "qobuzId", result.QobuzId);
        SetResolutionPairIfPresent(payload, "TidalId", "tidalId", result.TidalId);
        SetResolutionPairIfPresent(payload, "AmazonId", "amazonId", result.AmazonId);
        SetResolutionPairIfPresent(payload, "Album", "album", result.Album);
        SetResolutionPairIfPresent(payload, "CollectionName", "collectionName", result.Album);
        SetResolutionPairIfPresent(payload, "AlbumArtist", "albumArtist", result.AlbumArtist);
        ApplyFallbackSeedState(payload, result);
        if (result.MatrixOutcomes is { Count: > 0 })
        {
            var outcomes = JsonSerializer.SerializeToNode(result.MatrixOutcomes) ?? new JsonArray();
            payload["MatrixOutcomes"] = outcomes.DeepClone();
            payload["matrixOutcomes"] = outcomes.DeepClone();
        }

        ApplyResolvedMetadata(payload, result.Metadata);
        if (result.DurationMs.HasValue && result.DurationMs.Value > 0)
        {
            SetResolutionPair(payload, "DurationMs", "durationMs", result.DurationMs.Value);
            SetResolutionPair(payload, "DurationSeconds", "durationSeconds", Math.Max(1, (int)Math.Round(result.DurationMs.Value / 1000d)));
        }
    }

    public static void ApplyResolved(JsonObject payload, ResolutionResult result, DateTimeOffset now)
    {
        var resolvedAutoIndex = ResolveCoherentAutoIndex(result);
        SetResolutionPair(payload, ResolutionStatusPascalKey, ResolutionStatusCamelKey, Resolved);
        SetResolutionPair(payload, "ResolvedAtUtc", "resolvedAtUtc", now);
        SetResolutionPair(payload, "ResolvedEngine", "resolvedEngine", result.Engine);
        SetResolutionPair(payload, "Engine", "engine", result.Engine);
        SetResolutionPair(payload, ResolutionErrorPascalKey, ResolutionErrorCamelKey, string.Empty);

        if (!string.IsNullOrWhiteSpace(result.SourceUrl))
        {
            SetResolutionPair(payload, "ResolvedSourceUrl", "resolvedSourceUrl", result.SourceUrl);
            SetResolutionPair(payload, "SourceUrl", "sourceUrl", result.SourceUrl);
        }

        if (!string.IsNullOrWhiteSpace(result.Quality))
        {
            SetResolutionPair(payload, "ResolvedQuality", "resolvedQuality", result.Quality);
            SetResolutionPair(payload, "Quality", "quality", result.Quality);
        }

        ApplyIdentityEvidence(payload, result);

        // Identity-only fields are written by ApplyIdentityEvidence above.
        SetResolutionPairIfPresent(payload, "DeezerAlbumId", "deezerAlbumId", result.DeezerAlbumId);
        SetResolutionPairIfPresent(payload, "DeezerArtistId", "deezerArtistId", result.DeezerArtistId);
        SetResolutionPairIfPresent(payload, "SpotifyId", "spotifyId", result.SpotifyId);
        SetResolutionPairIfPresent(payload, "SpotifyAlbumId", "spotifyAlbumId", result.SpotifyAlbumId);
        SetResolutionPairIfPresent(payload, "SpotifyArtistId", "spotifyArtistId", result.SpotifyArtistId);
        SetResolutionPairIfPresent(payload, "AppleId", "appleId", result.AppleId);
        SetResolutionPairIfPresent(payload, "AppleAlbumId", "appleAlbumId", result.AppleAlbumId);
        SetResolutionPairIfPresent(payload, "AppleArtistId", "appleArtistId", result.AppleArtistId);
        SetResolutionPairIfPresent(payload, "AppleAlbumName", "appleAlbumName", result.AppleAlbumName);
        SetResolutionPairIfPresent(payload, "AppleArtistName", "appleArtistName", result.AppleArtistName);
        SetResolutionPairIfPresent(payload, "AppleIsrc", "appleIsrc", result.AppleIsrc);
        SetResolutionPairIfPresent(payload, "QobuzId", "qobuzId", result.QobuzId);
        SetResolutionPairIfPresent(payload, "TidalId", "tidalId", result.TidalId);
        SetResolutionPairIfPresent(payload, "AmazonId", "amazonId", result.AmazonId);
        SetResolutionPairIfPresent(payload, "ContentType", "contentType", result.ContentType);
        SetResolutionPairIfPresent(payload, "Album", "album", result.Album);
        SetResolutionPairIfPresent(payload, "CollectionName", "collectionName", result.Album);
        // An empty matching result leaves the display artwork already persisted on this row untouched,
        // so a retry cannot erase it. A match that invalidated the previous recording writes the cleared
        // value explicitly, so a stale image is not retained merely because it is non-empty.
        if (result.DisplayCoverCleared)
        {
            SetResolutionPair(payload, "DisplayCoverUrl", "displayCoverUrl", string.Empty);
            SetResolutionPair(payload, "DisplayCoverIdentityKey", "displayCoverIdentityKey", string.Empty);
            // A durable signal for the existing queue-update event: an empty image alone cannot tell
            // "matching replaced a different recording" from "no artwork has ever been found".
            SetResolutionPair(payload, "DisplayCoverInvalidated", "displayCoverInvalidated", true);
        }
        else
        {
            SetResolutionPairIfPresent(payload, "DisplayCoverUrl", "displayCoverUrl", result.DisplayCoverUrl);
            SetResolutionPairIfPresent(payload, "DisplayCoverIdentityKey", "displayCoverIdentityKey", result.DisplayCoverIdentityKey);
            if (!string.IsNullOrWhiteSpace(result.DisplayCoverUrl))
            {
                SetResolutionPair(payload, "DisplayCoverInvalidated", "displayCoverInvalidated", false);
            }
        }
        ApplyResolvedMetadata(payload, result.Metadata);

        // Fallback Search state is written separately from the requested edition's
        // identity. A mapped seed resolution carries state; every other successful
        // resolution clears it so a stale alternate can never be dispatched later.
        WriteFallbackSeedState(payload, result, clearWhenAbsent: true);

        if (result.DestinationFolderId.HasValue && result.DestinationFolderId.Value > 0)
        {
            SetResolutionPair(payload, "DestinationFolderId", "destinationFolderId", result.DestinationFolderId.Value);
        }

        if (resolvedAutoIndex.HasValue)
        {
            SetResolutionPair(payload, "ResolvedAutoIndex", "resolvedAutoIndex", resolvedAutoIndex.Value);
            SetResolutionPair(payload, "AutoIndex", "autoIndex", resolvedAutoIndex.Value);
        }

        if (result.FallbackPlan is { Count: > 0 })
        {
            var plan = JsonSerializer.SerializeToNode(result.FallbackPlan) ?? new JsonArray();
            payload["FallbackPlan"] = plan.DeepClone();
            payload["fallbackPlan"] = plan.DeepClone();
        }
    }

    private static int? ResolveCoherentAutoIndex(ResolutionResult result)
    {
        if (result.FallbackPlan is not { Count: > 0 } || string.IsNullOrWhiteSpace(result.Quality))
        {
            return result.AutoIndex;
        }

        var matchingIndexes = result.FallbackPlan
            .Select((step, index) => (step, index))
            .Where(candidate =>
                string.Equals(candidate.step.Engine, result.Engine, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.step.Quality, result.Quality, StringComparison.OrdinalIgnoreCase))
            .Select(candidate => candidate.index)
            .ToList();
        if (matchingIndexes.Count == 0)
        {
            throw new InvalidOperationException(
                $"Resolved engine/quality '{result.Engine}|{result.Quality}' is not present in the persisted fallback plan.");
        }

        if (result.AutoIndex.HasValue && matchingIndexes.Contains(result.AutoIndex.Value))
        {
            return result.AutoIndex.Value;
        }

        return matchingIndexes[0];
    }

    private static void ApplyFallbackSeedState(JsonObject payload, ResolutionResult result)
    {
        // Identity evidence is shared by success and failure paths: a consumed seed (or
        // its mapped candidates) survives even when this attempt ends in an error, while
        // an ordinary result without seed state leaves any persisted seed untouched.
        if (string.IsNullOrWhiteSpace(result.FallbackSeedCatalog)
            && string.IsNullOrWhiteSpace(result.FallbackSeedId)
            && result.FallbackSeedMappedCandidates is null
            && string.IsNullOrWhiteSpace(result.FallbackSeedMappedEngine))
        {
            return;
        }

        WriteFallbackSeedState(payload, result, clearWhenAbsent: false);
    }

    private static void WriteFallbackSeedState(JsonObject payload, ResolutionResult result, bool clearWhenAbsent)
    {
        // Fields written by the earlier incorrect rescue integration are never read;
        // drop them so stale payloads cannot resurrect an alternate selection.
        payload.Remove("RescueAudioEngine");
        payload.Remove("rescueAudioEngine");
        payload.Remove("RescueAudioId");
        payload.Remove("rescueAudioId");
        payload.Remove("RescueAudioUrl");
        payload.Remove("rescueAudioUrl");
        payload.Remove("RescueTriedIds");
        payload.Remove("rescueTriedIds");

        string Value(string? value) => clearWhenAbsent ? (value?.Trim() ?? string.Empty) : value?.Trim() ?? string.Empty;
        SetResolutionPair(payload, "FallbackSeedCatalog", "fallbackSeedCatalog", Value(result.FallbackSeedCatalog));
        SetResolutionPair(payload, "FallbackSeedId", "fallbackSeedId", Value(result.FallbackSeedId));
        SetResolutionPair(payload, "FallbackSeedUrl", "fallbackSeedUrl", Value(result.FallbackSeedUrl));
        SetResolutionPair(payload, "FallbackSeedTitle", "fallbackSeedTitle", Value(result.FallbackSeedTitle));
        SetResolutionPair(payload, "FallbackSeedArtist", "fallbackSeedArtist", Value(result.FallbackSeedArtist));
        SetResolutionPair(payload, "FallbackSeedAlbum", "fallbackSeedAlbum", Value(result.FallbackSeedAlbum));
        SetResolutionPair(payload, "FallbackSeedIsrc", "fallbackSeedIsrc", Value(result.FallbackSeedIsrc));
        if (result.FallbackSeedDurationMs is > 0)
        {
            SetResolutionPair(payload, "FallbackSeedDurationMs", "fallbackSeedDurationMs", result.FallbackSeedDurationMs.Value);
        }
        else if (clearWhenAbsent)
        {
            payload["FallbackSeedDurationMs"] = null;
            payload["fallbackSeedDurationMs"] = null;
        }

        if (result.FallbackSeedGeneration.HasValue)
        {
            SetResolutionPair(payload, "FallbackSeedGeneration", "fallbackSeedGeneration", result.FallbackSeedGeneration.Value);
        }
        else if (clearWhenAbsent)
        {
            payload["FallbackSeedGeneration"] = null;
            payload["fallbackSeedGeneration"] = null;
        }

        SetResolutionPair(payload, "FallbackSeedMappedEngine", "fallbackSeedMappedEngine", Value(result.FallbackSeedMappedEngine));
        SetResolutionPair(payload, "FallbackSeedMappedId", "fallbackSeedMappedId", Value(result.FallbackSeedMappedId));
        SetResolutionPair(payload, "FallbackSeedMappedUrl", "fallbackSeedMappedUrl", Value(result.FallbackSeedMappedUrl));
        SetResolutionPair(payload, "FallbackSeedMappedStepId", "fallbackSeedMappedStepId", Value(result.FallbackSeedMappedStepId));
        WriteStringListPair(payload, "FallbackSeedTriedKeys", "fallbackSeedTriedKeys", result.FallbackSeedTriedKeys, clearWhenAbsent);
        WriteStringListPair(payload, "FallbackSeedAttemptedStepIds", "fallbackSeedAttemptedStepIds", result.FallbackSeedAttemptedStepIds, clearWhenAbsent);
        if (result.FallbackSeedMappedCandidates is not null)
        {
            var candidates = JsonSerializer.SerializeToNode(result.FallbackSeedMappedCandidates) ?? new JsonArray();
            payload["FallbackSeedMappedCandidates"] = candidates.DeepClone();
            payload["fallbackSeedMappedCandidates"] = candidates.DeepClone();
        }
        else if (clearWhenAbsent)
        {
            payload["FallbackSeedMappedCandidates"] = new JsonArray();
            payload["fallbackSeedMappedCandidates"] = new JsonArray();
        }
    }

    private static void WriteStringListPair(
        JsonObject payload,
        string pascalKey,
        string camelKey,
        IReadOnlyList<string>? values,
        bool clearWhenAbsent)
    {
        if (values is null)
        {
            if (clearWhenAbsent)
            {
                payload[pascalKey] = new JsonArray();
                payload[camelKey] = new JsonArray();
            }

            return;
        }

        var array = new JsonArray(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
        payload[pascalKey] = array.DeepClone();
        payload[camelKey] = array.DeepClone();
    }

    private static void ApplyResolvedMetadata(JsonObject payload, ResolvedMetadata? metadata)
    {
        if (metadata == null)
        {
            return;
        }

        SetResolutionPairIfPresent(payload, "Title", "title", metadata.Title);
        SetResolutionPairIfPresent(payload, "Artist", "artist", metadata.Artist);
        SetResolutionPairIfPresent(payload, "Album", "album", metadata.Album);
        SetResolutionPairIfPresent(payload, "AlbumArtist", "albumArtist", metadata.AlbumArtist);
        SetResolutionPairIfPresent(payload, "Cover", "cover", metadata.Cover);
        SetResolutionPairIfPresent(payload, "Label", "label", metadata.Label);
        SetResolutionPairIfPresent(payload, "Copyright", "copyright", metadata.Copyright);
        SetResolutionPairIfPresent(payload, "Composer", "composer", metadata.Composer);
        SetResolutionPairIfPresent(payload, "ReleaseDate", "releaseDate", metadata.ReleaseDate);
        SetResolutionPairIfPresent(payload, "Url", "url", metadata.Url);
        SetResolutionPairIfPresent(payload, "Barcode", "barcode", metadata.Barcode);
        SetResolutionPairIfPresent(payload, "MusicKey", "musicKey", metadata.MusicKey);

        if (metadata.Genres is { Count: > 0 })
        {
            var genres = JsonSerializer.SerializeToNode(metadata.Genres) ?? new JsonArray();
            payload["Genres"] = genres.DeepClone();
            payload["genres"] = genres.DeepClone();
        }

        SetResolutionPairIfPresent(payload, "Explicit", "explicit", metadata.Explicit);
        SetResolutionPairIfPositive(payload, "TrackNumber", "trackNumber", metadata.TrackNumber);
        SetResolutionPairIfPositive(payload, "DiscNumber", "discNumber", metadata.DiscNumber);
        SetResolutionPairIfPositive(payload, "TrackTotal", "trackTotal", metadata.TrackTotal);
        SetResolutionPairIfPositive(payload, "DiscTotal", "discTotal", metadata.DiscTotal);
        SetResolutionPairIfPresent(payload, "Danceability", "danceability", metadata.Danceability);
        SetResolutionPairIfPresent(payload, "Energy", "energy", metadata.Energy);
        SetResolutionPairIfPresent(payload, "Valence", "valence", metadata.Valence);
        SetResolutionPairIfPresent(payload, "Acousticness", "acousticness", metadata.Acousticness);
        SetResolutionPairIfPresent(payload, "Instrumentalness", "instrumentalness", metadata.Instrumentalness);
        SetResolutionPairIfPresent(payload, "Speechiness", "speechiness", metadata.Speechiness);
        SetResolutionPairIfPresent(payload, "Loudness", "loudness", metadata.Loudness);
        SetResolutionPairIfPresent(payload, "Tempo", "tempo", metadata.Tempo);
        SetResolutionPairIfPresent(payload, "TimeSignature", "timeSignature", metadata.TimeSignature);
        SetResolutionPairIfPresent(payload, "Liveness", "liveness", metadata.Liveness);
    }

    public static void ApplyFailed(JsonObject payload, string error, DateTimeOffset now)
    {
        SetResolutionPair(payload, ResolutionStatusPascalKey, ResolutionStatusCamelKey, Failed);
        SetResolutionPair(payload, "ResolutionFailedAtUtc", "resolutionFailedAtUtc", now);
        SetResolutionPair(payload, ResolutionErrorPascalKey, ResolutionErrorCamelKey, error);
    }

    public static void ApplyPending(JsonObject payload)
    {
        SetResolutionPair(payload, ResolutionStatusPascalKey, ResolutionStatusCamelKey, Pending);
        SetResolutionPair(payload, ResolutionErrorPascalKey, ResolutionErrorCamelKey, string.Empty);
    }

    private static string? ReadString(JsonObject payload, string key)
    {
        if (payload[key] is not JsonNode node)
        {
            return null;
        }

        var value = node.ToString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static int? ReadInt(JsonObject payload, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (payload[key] is JsonValue value && value.TryGetValue<int>(out var parsed))
            {
                return parsed;
            }

            var text = ReadString(payload, key);
            if (text is not null && int.TryParse(text, out var parsedText))
            {
                return parsedText;
            }
        }

        return null;
    }

    private static IReadOnlyList<string> ReadStringList(JsonObject payload, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (payload[key] is JsonArray array)
            {
                try
                {
                    return array.Deserialize<List<string>>() ?? [];
                }
                catch (JsonException)
                {
                    return [];
                }
            }
        }

        return [];
    }

    private static DateTimeOffset? ReadDateTimeOffset(JsonObject payload, string key)
    {
        var value = ReadString(payload, key);
        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static void SetResolutionPair(JsonObject payload, string pascalKey, string camelKey, string value)
    {
        payload[pascalKey] = value;
        payload[camelKey] = value;
    }

    private static void SetResolutionPair(JsonObject payload, string pascalKey, string camelKey, int value)
    {
        payload[pascalKey] = value;
        payload[camelKey] = value;
    }

    private static void SetResolutionPair(JsonObject payload, string pascalKey, string camelKey, long value)
    {
        payload[pascalKey] = value;
        payload[camelKey] = value;
    }

    private static void SetResolutionPair(JsonObject payload, string pascalKey, string camelKey, bool value)
    {
        payload[pascalKey] = value;
        payload[camelKey] = value;
    }

    private static void SetResolutionPair(JsonObject payload, string pascalKey, string camelKey, DateTimeOffset value)
    {
        var text = value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        payload[pascalKey] = text;
        payload[camelKey] = text;
    }

    private static void SetResolutionPairIfPresent(JsonObject payload, string pascalKey, string camelKey, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            SetResolutionPair(payload, pascalKey, camelKey, value.Trim());
        }
    }

    private static void SetResolutionPairIfPresent(JsonObject payload, string pascalKey, string camelKey, bool? value)
    {
        if (value.HasValue)
        {
            payload[pascalKey] = value.Value;
            payload[camelKey] = value.Value;
        }
    }

    private static void SetResolutionPairIfPresent(JsonObject payload, string pascalKey, string camelKey, double? value)
    {
        if (value.HasValue)
        {
            payload[pascalKey] = value.Value;
            payload[camelKey] = value.Value;
        }
    }

    private static void SetResolutionPairIfPresent(JsonObject payload, string pascalKey, string camelKey, int? value)
    {
        if (value.HasValue)
        {
            payload[pascalKey] = value.Value;
            payload[camelKey] = value.Value;
        }
    }

    private static void SetResolutionPairIfPositive(JsonObject payload, string pascalKey, string camelKey, int? value)
    {
        if (value is > 0)
        {
            payload[pascalKey] = value.Value;
            payload[camelKey] = value.Value;
        }
    }
}
