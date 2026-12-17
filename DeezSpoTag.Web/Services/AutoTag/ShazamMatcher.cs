using System.Globalization;
using DeezSpoTag.Core.Security;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Services.Library;
using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Web.Services.AutoTag;

public sealed class ShazamMatcher
{
    private static readonly HashSet<string> CrossPlatformTagKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "SHAZAM_APPLE_MUSIC_URL",
        "SHAZAM_SPOTIFY_URL",
        "SHAZAM_DEEZER_URL",
        "SHAZAM_YOUTUBE_URL"
    };

    private readonly ShazamRecognitionService _recognitionService;
    private readonly ILogger<ShazamMatcher> _logger;

    public ShazamMatcher(ShazamRecognitionService recognitionService, ILogger<ShazamMatcher> logger)
    {
        _recognitionService = recognitionService;
        _logger = logger;
    }

    public async Task<AutoTagMatchResult?> MatchAsync(
        string filePath,
        AutoTagAudioInfo info,
        AutoTagMatchingConfig matchingConfig,
        ShazamMatchConfig config,
        IDictionary<string, ShazamRecognitionInfo?> cache,
        CancellationToken cancellationToken,
        bool trustSourceIdentity = true,
        bool reportRateLimit = false)
    {
        if (!_recognitionService.IsAvailable)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!cache.TryGetValue(filePath, out var recognized))
        {
            var attempt = await _recognitionService.RecognizeAttemptAsync(filePath, cancellationToken);
            recognized = attempt.Recognition;
            if (reportRateLimit && attempt.Outcome == ShazamRecognitionOutcome.RateLimited)
            {
                throw new InvalidOperationException("Shazam is temporarily rate limited; fingerprint not verified.");
            }
            if (attempt.Outcome is ShazamRecognitionOutcome.Matched or ShazamRecognitionOutcome.NoMatch)
            {
                cache[filePath] = recognized;
            }
        }

        if (recognized == null || !recognized.HasCoreMetadata)
        {
            return null;
        }

        // Ordinary matching must use the same candidate decision as the prepass. A
        // rejected ISRC/version/credit candidate cannot supply this file's metadata
        // even when a later raw similarity score would otherwise accept it.
        if (trustSourceIdentity && !EvaluateSourceIdentity(info, recognized, matchingConfig, config).CandidateCompatible)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Rejected Shazam candidate by source-identity assessment for {File}",
                    LogSanitizer.OneLine(filePath));
            }
            return null;
        }

        var resolvedConfig = config ?? new ShazamMatchConfig();
        var strictness = Math.Clamp(matchingConfig.Strictness, 0d, 1d);
        var minTitleSimilarity = Math.Max(NormalizeThreshold(resolvedConfig.MinTitleSimilarity), strictness * 0.9d);
        var minArtistSimilarity = Math.Max(NormalizeThreshold(resolvedConfig.MinArtistSimilarity), strictness * 0.65d);
        var titleSimilarity = ComputeTitleSimilarity(info.Title, recognized.Title);
        var artistSimilarity = ComputeArtistSimilarity(info, recognized);
        var durationDiffSeconds = ComputeDurationDiffSeconds(info.DurationSeconds, recognized.DurationMs);
        var durationSimilarity = ComputeDurationSimilarity(durationDiffSeconds, resolvedConfig.MaxDurationDeltaSeconds);
        // Equal core work text only distinguishes quarantine-worthy conflicts; it must
        // never authorize a different recording version such as studio -> live.
        var recordingTitlesMatch = !TrackTitleMatcher.HasVersionDrift(info.Title, recognized.Title)
            && (TrackTitleMatcher.RecordingTitlesMatch(info.Title, recognized.Title)
                || string.Equals(TrackTitleMatcher.CoreWorkTitle(info.Title),
                    TrackTitleMatcher.CoreWorkTitle(recognized.Title), StringComparison.Ordinal));
        if (trustSourceIdentity && !recordingTitlesMatch
            && !TrackTitleMatcher.HasCompatibleTitleIdentity(info.Title, recognized.Title))
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Rejected Shazam fingerprint match for {File}: title identity from {SourceTitle} to {RecognizedTitle}",
                    LogSanitizer.OneLine(filePath),
                    LogSanitizer.OneLine(info.Title),
                    LogSanitizer.OneLine(recognized.Title));
            }

            return null;
        }

        // A catalogue may move a collaborator between the title and the artist field.
        // Once the recording title agreement is established, compare the credited lead
        // artist instead of penalizing the extra guest credit in the joined string.
        if (recordingTitlesMatch)
        {
            artistSimilarity = Math.Max(artistSimilarity, ComputeLeadArtistSimilarity(info, recognized));
        }

        if (!PassesQualityGuards(
                recordingTitlesMatch ? 1d : titleSimilarity,
                artistSimilarity,
                durationDiffSeconds,
                minTitleSimilarity,
                minArtistSimilarity,
                resolvedConfig.MaxDurationDeltaSeconds,
                trustSourceIdentity))
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Rejected Shazam fingerprint match for {File}: titleSim={TitleSim:0.000} artistSim={ArtistSim:0.000} durationDiff={DurationDiff}s thresholds(title>={MinTitle:0.000}, artist>={MinArtist:0.000}, maxDurationDiff={MaxDiff}s)",
                    LogSanitizer.OneLine(filePath),
                    titleSimilarity,
                    artistSimilarity,
                    durationDiffSeconds,
                    minTitleSimilarity,
                    minArtistSimilarity,
                    resolvedConfig.MaxDurationDeltaSeconds);
            }

            return null;
        }

        var artists = ResolveArtists(recognized, info);
        if (artists.Count == 0 && !string.IsNullOrWhiteSpace(info.Artist))
        {
            artists.Add(info.Artist);
        }

        var track = new AutoTagTrack
        {
            Title = recognized.Title ?? info.Title,
            Artists = artists,
            Album = ResolveAlbum(recognized, info, resolvedConfig),
            Duration = ResolveDuration(recognized, info),
            Isrc = recognized.Isrc,
            Url = recognized.Url,
            TrackId = recognized.TrackId,
            RecordingId = recognized.TrackId,
            ArtistId = recognized.ArtistIds.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            TrackNumber = recognized.TrackNumber,
            DiscNumber = recognized.DiscNumber,
            Explicit = recognized.Explicit,
            Key = recognized.Key,
            Lyricist = recognized.Lyricist,
            Publisher = recognized.Publisher
        };

        ApplyConfiguredMetadata(track, recognized, resolvedConfig);
        AddShazamOtherFields(track, recognized);
        MergeAdditionalTags(track, recognized.Tags);
        AddFingerprintAuditFields(track, titleSimilarity, artistSimilarity, durationDiffSeconds, durationSimilarity);

        var compositeAccuracy = durationSimilarity.HasValue
            ? Math.Clamp((titleSimilarity * 0.45d) + (artistSimilarity * 0.20d) + (durationSimilarity.Value * 0.35d), 0d, 1d)
            : Math.Clamp((titleSimilarity * 0.68d) + (artistSimilarity * 0.32d), 0d, 1d);

        return new AutoTagMatchResult
        {
            Accuracy = compositeAccuracy,
            Track = track,
            MatchStrategy = "fingerprint"
        };
    }

    /// <summary>
    /// Comparison result, not a review decision. CandidateCompatible says whether this
    /// recognition may supply metadata; MaterialSongConflict says whether two independent
    /// audio windows agreeing on a different core song would justify source review.
    /// </summary>
    internal sealed record SourceIdentityAssessment(
        bool CandidateCompatible, bool MaterialSongConflict, string Reason);

    internal static string? GetSourceIdentityConflict(AutoTagAudioInfo source, ShazamRecognitionInfo recognized,
        AutoTagMatchingConfig matching, ShazamMatchConfig config)
    {
        var assessment = EvaluateSourceIdentity(source, recognized, matching, config);
        return assessment.CandidateCompatible ? null : assessment.Reason;
    }

    internal static SourceIdentityAssessment EvaluateSourceIdentity(
        AutoTagAudioInfo source, ShazamRecognitionInfo recognized,
        AutoTagMatchingConfig matching, ShazamMatchConfig config)
    {
        if (!recognized.HasCoreMetadata)
            return new(false, false, "missing recording title or artist");

        var sameIsrc = HasMatchingIsrc(source.Isrc, recognized.Isrc);
        var differentIsrc = !string.IsNullOrWhiteSpace(source.Isrc)
            && !string.IsNullOrWhiteSpace(recognized.Isrc) && !sameIsrc;
        var coreTitlesIncompatible = !string.IsNullOrWhiteSpace(TrackTitleMatcher.CoreWorkTitle(source.Title))
            && !string.IsNullOrWhiteSpace(TrackTitleMatcher.CoreWorkTitle(recognized.Title))
            && !string.Equals(TrackTitleMatcher.CoreWorkTitle(source.Title),
                TrackTitleMatcher.CoreWorkTitle(recognized.Title), StringComparison.Ordinal);
        var materialConflict = coreTitlesIncompatible && !sameIsrc;

        // A rejected candidate is never automatically a defective source. ISRC-only,
        // version/duration and credit-format differences reject this candidate only.
        var reject = (string?)null;
        if (differentIsrc) reject = "different ISRC";
        else if (coreTitlesIncompatible) reject = sameIsrc
            ? "matching ISRC contradicts displayed song title"
            : "different recording title";
        else if (TrackTitleMatcher.HasVersionDrift(source.Title, recognized.Title))
            reject = "different recording version";
        else if (!TrackTitleMatcher.RecordingTitlesMatch(source.Title, recognized.Title))
            reject = "different recording title";

        if (reject is null)
        {
            // Compare credited artist identities, not the rendering of the complete credit
            // string. A shared guest cannot establish the primary artist identity.
            IEnumerable<string> sourceValues = source.Artists.Count > 0 ? source.Artists : new[] { source.Artist };
            IEnumerable<string> incomingValues = recognized.Artists.Count > 0 ? recognized.Artists : new[] { recognized.Artist ?? string.Empty };
            var sourceCredits = ArtistNameNormalizer.ExpandArtistNames(sourceValues.Select(ArtistAliasGateway.ResolveCredit));
            var incomingCredits = ArtistNameNormalizer.ExpandArtistNames(incomingValues.Select(ArtistAliasGateway.ResolveCredit));
            var artistScore = sourceCredits.Take(1).SelectMany(_ => incomingCredits, (left, right) =>
                AutoTagSimilarity.ComputeScore(AutoTagSimilarity.NormalizeText(left), AutoTagSimilarity.NormalizeText(right)))
                .DefaultIfEmpty(0d).Max();
            var artistThreshold = Math.Max(NormalizeThreshold(config.MinArtistSimilarity), Math.Clamp(matching.Strictness, 0d, 1d) * 0.65d);
            if (artistScore < artistThreshold)
                reject = $"artist identity similarity {artistScore:0.000} < {artistThreshold:0.000}";
        }

        if (reject is null)
        {
            var durationDifference = ComputeDurationDiffSeconds(source.DurationSeconds, recognized.DurationMs);
            if (durationDifference > config.MaxDurationDeltaSeconds)
                reject = $"duration difference {durationDifference}s > {config.MaxDurationDeltaSeconds}s";
        }

        return new(reject is null, materialConflict, reject ?? "compatible recording");
    }

    private static bool HasMatchingIsrc(string? source, string? incoming)
        => !string.IsNullOrWhiteSpace(source) && !string.IsNullOrWhiteSpace(incoming)
            && string.Equals(source.Trim(), incoming.Trim(), StringComparison.OrdinalIgnoreCase);

    private static void AddFingerprintAuditFields(
        AutoTagTrack track,
        double titleSimilarity,
        double artistSimilarity,
        int? durationDiffSeconds,
        double? durationSimilarity)
    {
        track.Other["SHAZAM_MATCH_STRATEGY"] = new List<string> { "FINGERPRINT" };
        track.Other["SHAZAM_TITLE_SIMILARITY"] = new List<string> { titleSimilarity.ToString("0.000", CultureInfo.InvariantCulture) };
        track.Other["SHAZAM_ARTIST_SIMILARITY"] = new List<string> { artistSimilarity.ToString("0.000", CultureInfo.InvariantCulture) };
        if (durationDiffSeconds.HasValue)
        {
            track.Other["SHAZAM_DURATION_DIFF_SECONDS"] = new List<string> { durationDiffSeconds.Value.ToString(CultureInfo.InvariantCulture) };
        }
        if (durationSimilarity.HasValue)
        {
            track.Other["SHAZAM_DURATION_SIMILARITY"] = new List<string> { durationSimilarity.Value.ToString("0.000", CultureInfo.InvariantCulture) };
        }
    }

    private static bool PassesQualityGuards(
        double titleSimilarity,
        double artistSimilarity,
        int? durationDiffSeconds,
        double minTitleSimilarity,
        double minArtistSimilarity,
        int maxDurationDeltaSeconds,
        bool trustSourceIdentity = true)
    {
        if (trustSourceIdentity && titleSimilarity < minTitleSimilarity)
        {
            return false;
        }

        if (trustSourceIdentity && artistSimilarity < minArtistSimilarity)
        {
            return false;
        }

        if (durationDiffSeconds.HasValue
            && durationDiffSeconds.Value > maxDurationDeltaSeconds)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Converts a similarity threshold from the percentage the profile stores (72 = 72%, the same
    /// unit the UI control shows) to the 0-1 fraction the similarity comparisons use.
    /// </summary>
    private static double NormalizeThreshold(double raw)
    {
        return Math.Clamp(raw / 100d, 0d, 1d);
    }

    private static double ComputeTitleSimilarity(string? sourceTitle, string? recognizedTitle)
    {
        var left = AutoTagSimilarity.NormalizeText(OneTaggerMatching.CleanTitleMatching(sourceTitle ?? string.Empty));
        var right = AutoTagSimilarity.NormalizeText(OneTaggerMatching.CleanTitleMatching(recognizedTitle ?? string.Empty));
        return AutoTagSimilarity.ComputeScore(left, right);
    }

    private static double ComputeLeadArtistSimilarity(AutoTagAudioInfo info, ShazamRecognitionInfo recognized)
    {
        IEnumerable<string> sourceValues = info.Artists.Count > 0 ? info.Artists : new[] { info.Artist };
        IEnumerable<string> incomingValues = recognized.Artists.Count > 0
            ? recognized.Artists
            : new[] { recognized.Artist ?? string.Empty };
        var sourceCredits = ArtistNameNormalizer.ExpandArtistNames(
            sourceValues.Take(1).Select(ArtistAliasGateway.ResolveCredit));
        var incomingCredits = ArtistNameNormalizer.ExpandArtistNames(
            incomingValues.Select(ArtistAliasGateway.ResolveCredit));
        return sourceCredits.SelectMany(_ => incomingCredits, (left, right) =>
                AutoTagSimilarity.ComputeScore(AutoTagSimilarity.NormalizeText(left),
                    AutoTagSimilarity.NormalizeText(right)))
            .DefaultIfEmpty(0d).Max();
    }

    private static double ComputeArtistSimilarity(AutoTagAudioInfo info, ShazamRecognitionInfo recognized)
    {
        var sourceArtists = OneTaggerMatching.CleanArtists(info.Artists);
        if (sourceArtists.Count == 0 && !string.IsNullOrWhiteSpace(info.Artist))
        {
            sourceArtists = OneTaggerMatching.CleanArtists(new[] { info.Artist });
        }

        var recognizedArtists = OneTaggerMatching.CleanArtists(recognized.Artists);
        if (recognizedArtists.Count == 0 && !string.IsNullOrWhiteSpace(recognized.Artist))
        {
            recognizedArtists = OneTaggerMatching.CleanArtists(new[] { recognized.Artist });
        }

        return AutoTagSimilarity.ComputeScore(
            AutoTagSimilarity.NormalizeText(string.Join(" ", sourceArtists)),
            AutoTagSimilarity.NormalizeText(string.Join(" ", recognizedArtists)));
    }

    private static int? ComputeDurationDiffSeconds(int? sourceDurationSeconds, long? recognizedDurationMs)
    {
        if (!sourceDurationSeconds.HasValue || !recognizedDurationMs.HasValue || sourceDurationSeconds.Value <= 0 || recognizedDurationMs.Value <= 0)
        {
            return null;
        }

        var recognizedSeconds = (int)Math.Round(recognizedDurationMs.Value / 1000d);
        if (recognizedSeconds <= 0)
        {
            return null;
        }

        return Math.Abs(sourceDurationSeconds.Value - recognizedSeconds);
    }

    private static double? ComputeDurationSimilarity(int? durationDiffSeconds, int maxDurationDeltaSeconds)
    {
        if (!durationDiffSeconds.HasValue)
        {
            return null;
        }

        var maxDiff = Math.Max(1, maxDurationDeltaSeconds);
        if (durationDiffSeconds.Value > maxDiff)
        {
            return 0d;
        }

        var normalized = durationDiffSeconds.Value / (double)maxDiff;
        return Math.Clamp(1d - (normalized * 0.9d), 0d, 1d);
    }

    private static bool TryParseDate(string? raw, out DateTime parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        if (DateTime.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
        {
            return true;
        }

        if (DateTime.TryParseExact(raw, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
        {
            return true;
        }

        if (DateTime.TryParseExact(raw, "yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
        {
            return true;
        }

        return DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed);
    }

    private static void AddOtherIfNotEmpty(AutoTagTrack track, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        track.Other[key] = new List<string> { value.Trim() };
    }

    private static void AddOtherIfAny(AutoTagTrack track, string key, IEnumerable<string>? values)
    {
        if (values == null)
        {
            return;
        }

        var normalized = values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (normalized.Count == 0)
        {
            return;
        }

        track.Other[key] = normalized;
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values
            .Select(static value => value?.Trim())
            .FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));

    private static List<string> ResolveArtists(ShazamRecognitionInfo recognized, AutoTagAudioInfo info)
    {
        if (recognized.Artists.Count > 0)
        {
            return recognized.Artists.ToList();
        }

        if (!string.IsNullOrWhiteSpace(recognized.Artist))
        {
            return new List<string> { recognized.Artist };
        }

        return info.Artists.ToList();
    }

    private static string? ResolveAlbum(ShazamRecognitionInfo recognized, AutoTagAudioInfo info, ShazamMatchConfig config)
    {
        if (!config.IncludeAlbum)
        {
            return null;
        }

        info.Tags.TryGetValue("ALBUM", out var albumTag);
        return FirstNonEmpty(recognized.Album, albumTag?.FirstOrDefault());
    }

    private static TimeSpan? ResolveDuration(ShazamRecognitionInfo recognized, AutoTagAudioInfo info)
    {
        if (recognized.DurationMs.HasValue)
        {
            return TimeSpan.FromMilliseconds(recognized.DurationMs.Value);
        }

        if (info.DurationSeconds.HasValue)
        {
            return TimeSpan.FromSeconds(info.DurationSeconds.Value);
        }

        return null;
    }

    private static string? ResolveArtwork(ShazamRecognitionInfo recognized, ShazamMatchConfig config)
    {
        return config.PreferHqArtwork
            ? FirstNonEmpty(recognized.ArtworkHqUrl, recognized.ArtworkUrl)
            : FirstNonEmpty(recognized.ArtworkUrl, recognized.ArtworkHqUrl);
    }

    private static void ApplyConfiguredMetadata(AutoTagTrack track, ShazamRecognitionInfo recognized, ShazamMatchConfig config)
    {
        if (config.IncludeGenre && !string.IsNullOrWhiteSpace(recognized.Genre))
        {
            track.Genres.Add(recognized.Genre.Trim());
        }

        if (config.IncludeLabel && !string.IsNullOrWhiteSpace(recognized.Label))
        {
            track.Label = recognized.Label.Trim();
        }

        if (config.IncludeReleaseDate && TryParseDate(recognized.ReleaseDate, out var releaseDate))
        {
            track.ReleaseDate = releaseDate;
        }

        track.Art = ResolveArtwork(recognized, config);
    }

    /// <summary>
    /// Adds Shazam identity and descriptive fields without promoting ambiguous evidence.
    /// </summary>
    /// <remarks>
    /// Shazam's Language/Lang value is not proven to be the recording's language, so it
    /// remains Unknown-scope evidence rather than qualifying as Track language.
    /// </remarks>
    private static void AddShazamOtherFields(AutoTagTrack track, ShazamRecognitionInfo recognized)
    {
        AddOtherIfNotEmpty(track, "SHAZAM_URL", recognized.Url);
        AddOtherIfNotEmpty(track, "SHAZAM_TRACK_ID", recognized.TrackId);
        AddOtherIfNotEmpty(track, "SHAZAM_KEY", recognized.Key);
        AddOtherIfNotEmpty(track, "SHAZAM_ALBUM", recognized.Album);
        AddOtherIfNotEmpty(track, "SHAZAM_GENRE", recognized.Genre);
        AddOtherIfNotEmpty(track, "SHAZAM_LABEL", recognized.Label);
        AddOtherIfNotEmpty(track, "SHAZAM_RELEASE_DATE", recognized.ReleaseDate);
        AddOtherIfNotEmpty(track, "SHAZAM_ARTWORK", recognized.ArtworkUrl);
        AddOtherIfNotEmpty(track, "SHAZAM_ARTWORK_HQ", recognized.ArtworkHqUrl);
        AddOtherIfNotEmpty(track, "SHAZAM_ISRC", recognized.Isrc);
        AddOtherIfNotEmpty(track, "SHAZAM_LANGUAGE", recognized.Language);
        AddOtherIfNotEmpty(track, "SHAZAM_COMPOSER", recognized.Composer);
        AddOtherIfNotEmpty(track, "SHAZAM_LYRICIST", recognized.Lyricist);
        AddOtherIfNotEmpty(track, "SHAZAM_PUBLISHER", recognized.Publisher);
        AddOtherIfNotEmpty(track, "language", recognized.Language);
        if (!string.IsNullOrWhiteSpace(recognized.Language))
        {
            var existing = track.TrackLanguageEvidence?.ToList() ?? new List<DeezSpoTag.Core.Models.LanguageMetadataEvidence>();
            existing.Add(new DeezSpoTag.Core.Models.LanguageMetadataEvidence(
                new List<string> { recognized.Language.Trim() },
                DeezSpoTag.Core.Models.LanguageMetadataScope.Unknown,
                "shazam",
                recognized.TrackId,
                DateTimeOffset.UtcNow));
            track.TrackLanguageEvidence = existing;
        }
        var songwriterKeys = new[] { "songwriter", "SHAZAM_SONGWRITER", "SHAZAM_META_SONGWRITER", "SHAZAM_META_SONGWRITER_S", "SHAZAM_META_WRITERS", "SHAZAM_META_WRITTEN_BY" };
        var songwriters = songwriterKeys.Where(recognized.Tags.ContainsKey)
            .SelectMany(key => recognized.Tags[key])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal).ToList();
        if (songwriters.Count > 0) track.Other["songwriter"] = songwriters;
        AddOtherIfNotEmpty(track, "composer", recognized.Composer);
        AddOtherIfNotEmpty(track, "lyricist", recognized.Lyricist);
        AddOtherIfNotEmpty(track, "publisher", recognized.Publisher);
        AddOtherIfNotEmpty(track, "SHAZAM_ALBUM_ADAM_ID", recognized.AlbumAdamId);
        if (recognized.TrackNumber is > 0)
        {
            AddOtherIfNotEmpty(track, "SHAZAM_TRACK_NUMBER", recognized.TrackNumber.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (recognized.DiscNumber is > 0)
        {
            AddOtherIfNotEmpty(track, "SHAZAM_DISC_NUMBER", recognized.DiscNumber.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (recognized.DurationMs is > 0)
        {
            AddOtherIfNotEmpty(track, "SHAZAM_DURATION_MS", recognized.DurationMs.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (recognized.Explicit.HasValue)
        {
            AddOtherIfNotEmpty(track, "SHAZAM_EXPLICIT", recognized.Explicit.Value ? "true" : "false");
        }

        AddOtherIfAny(track, "SHAZAM_ARTIST_IDS", recognized.ArtistIds);
        AddOtherIfAny(track, "SHAZAM_ARTIST_ADAM_IDS", recognized.ArtistAdamIds);
    }

    private static void MergeAdditionalTags(AutoTagTrack track, IReadOnlyDictionary<string, List<string>> tags)
    {
        foreach (var (key, values) in tags)
        {
            if (string.IsNullOrWhiteSpace(key)
                || CrossPlatformTagKeys.Contains(key.Trim())
                || values == null
                || values.Count == 0)
            {
                continue;
            }

            var normalized = values
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (normalized.Count == 0)
            {
                continue;
            }

            track.Other[key.Trim()] = normalized;
        }
    }
}
