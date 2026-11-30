using System.Collections.Generic;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Matching;

namespace DeezSpoTag.Web.Services;

public sealed class SpotifyIdResolver : ISpotifyIdResolver
{
    private readonly SpotifySearchService _searchService;
    private static readonly string[] AlbumSeparators = { "•", "-", "|", "/" };

    public SpotifyIdResolver(SpotifySearchService searchService)
    {
        _searchService = searchService;
    }

    public async Task<SpotifySearchItem?> ResolveVerifiedTrackAsync(string title, string artist, string? album, string? isrc, int? durationMs, CancellationToken cancellationToken, string? conversionQuery = null)
    {
        var response = await _searchService.SearchByTypeAsync(conversionQuery ?? BuildPlainQuery(title, artist, album), "track", conversionQuery is null ? 20 : 4, 0, cancellationToken, hydrateTrackIsrcs: true, allowTrackFallbacks: false);
        var converted = conversionQuery is null ? null : DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.ConvertCandidate(response?.Items ?? [], conversionQuery,
            item => item.Name ?? "", item => item.Subtitle, item => item.Id);
        return SelectVerifiedCandidate(conversionQuery is null ? response?.Items : converted is null ? [] : [converted], title, artist, album, isrc, durationMs);
    }

    public static SpotifySearchItem? SelectVerifiedCandidate(List<SpotifySearchItem>? items, string title, string artist, string? album, string? isrc, int? durationMs)
    {
        var source = new DeezSpoTag.Services.Matching.TrackMatchSource(isrc, title, artist, album, durationMs);
        var accepted = (items ?? []).Where(item => DeezSpoTag.Services.Matching.TrackCandidateValidator.Validate(source,
            new(item.Id, item.Isrc, item.Name, item.Subtitle, null, item.DurationMs),
            new(RequireCandidateDurationWhenSourceHasDuration: true)).Accepted).ToList();
        var recordings = accepted.Select(item => string.IsNullOrWhiteSpace(item.Isrc) ? item.Id : item.Isrc).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return recordings == 1 ? accepted.FirstOrDefault() : null;
    }

    /// <summary>
    /// Typed counterpart used by the matrix. The native searches run exactly once through the
    /// existing resolver; each search records its own completion and coverage, so a null answer
    /// is a completed absence only when every query actually answered and was exhausted.
    /// </summary>
    public async Task<CatalogLookupResult<string>> ResolveLookupAsync(
        TrackMatchSource source, CancellationToken ct)
    {
        var evidence = new List<LookupRouteEvidence>();
        try
        {
            var id = await ResolveTrackIdWithEvidenceAsync(
                source.Title ?? string.Empty, source.Artist ?? string.Empty,
                source.Album, source.Isrc, ct, evidence);
            if (id is null && evidence.Count == 0)
            {
                evidence.Add(new LookupRouteEvidence("spotify:track-search", true, false, false,
                    FallbackFailureClassifier.IdentityUnresolved));
            }

            return new CatalogLookupResult<string>(id, evidence);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            evidence.Add(new LookupRouteEvidence("spotify:track-search", true, false, false,
                FallbackFailureClassifier.Classify(ex),
                ex is System.Net.Http.HttpRequestException { StatusCode: { } status } ? (int)status : null,
                Core.Security.LogSanitizer.OneLine(ex.Message)));
            return new CatalogLookupResult<string>(null, evidence, ex);
        }
    }

    private static void RecordSearchEvidence(
        List<LookupRouteEvidence>? evidence, string routeKey, SpotifySearchTypeResponse? response, int requestedLimit)
    {
        if (evidence is null)
        {
            return;
        }

        if (response is null)
        {
            evidence.Add(new LookupRouteEvidence(routeKey, true, false, false,
                FallbackFailureClassifier.IdentityUnresolved));
            return;
        }

        // Offset is always 0. A provider total is authoritative when it exists. Native Spotify
        // suggestions expose only the rows returned, so a non-empty short page is incomplete
        // rather than proof that no other recording exists. A successful empty answer remains
        // exhaustive for that route.
        var exhausted = response.TotalSpecified
            ? response.Total > 0
                ? response.Total <= response.Items.Count
                : response.Items.Count < requestedLimit
            : response.Items.Count == 0;
        evidence.Add(new LookupRouteEvidence(routeKey, true, true, exhausted));
    }

    private static void RecordCandidateEvidence(
        List<LookupRouteEvidence>? evidence,
        string routeKey,
        List<SpotifySearchItem>? items,
        DeezSpoTag.Services.Matching.TrackMatchSource source)
    {
        if (evidence is null || items is null || items.Count == 0)
        {
            return;
        }

        var routeIndex = evidence.FindLastIndex(item => item.RouteKey == routeKey);
        if (routeIndex < 0)
        {
            return;
        }

        var verdicts = items.Select(item =>
        {
            var candidate = ToTrackMatchCandidate(item);
            var validation = DeezSpoTag.Services.Matching.TrackCandidateValidator.Validate(source, candidate);
            var complete = !string.IsNullOrWhiteSpace(item.Id)
                && !string.IsNullOrWhiteSpace(item.Name)
                && !string.IsNullOrWhiteSpace(candidate.Artist)
                && item.DurationMs is > 0
                && (string.IsNullOrWhiteSpace(source.Isrc) || !string.IsNullOrWhiteSpace(item.Isrc));
            return new LookupCandidateEvidence(
                routeKey,
                item.Id,
                FallbackFailureClassifier.ClassifyCandidateRejection(source, candidate, validation, complete),
                validation.Reason);
        }).ToList();
        evidence[routeIndex] = evidence[routeIndex] with
        {
            Candidates = [.. evidence[routeIndex].Candidates ?? [], .. verdicts]
        };
    }

    private static DeezSpoTag.Services.Matching.TrackMatchCandidate ToTrackMatchCandidate(SpotifySearchItem item)
    {
        var (artist, album) = ParseSubtitle(item.Subtitle);
        return new(item.Id, item.Isrc, item.Name, artist, album, item.DurationMs);
    }

    public Task<string?> ResolveTrackIdAsync(
        string title,
        string artist,
        string? album,
        string? isrc,
        CancellationToken cancellationToken)
        => ResolveTrackIdWithEvidenceAsync(title, artist, album, isrc, cancellationToken, null);

    private async Task<string?> ResolveTrackIdWithEvidenceAsync(
        string title,
        string artist,
        string? album,
        string? isrc,
        CancellationToken cancellationToken,
        List<LookupRouteEvidence>? evidence)
    {
        var source = new DeezSpoTag.Services.Matching.TrackMatchSource(isrc, title, artist, album, null);
        var searchedMetadataForIsrc = false;
        if (!string.IsNullOrWhiteSpace(isrc))
        {
            var metadataQueryForIsrc = BuildPlainQuery(title, artist, album);
            if (!string.IsNullOrWhiteSpace(metadataQueryForIsrc))
            {
                searchedMetadataForIsrc = true;
                var metadataResponse = await _searchService.SearchByTypeAsync(
                    metadataQueryForIsrc,
                    "track",
                    10,
                    0,
                    cancellationToken,
                    hydrateTrackIsrcs: false,
                    allowTrackFallbacks: false);
                RecordSearchEvidence(evidence, "spotify:metadata", metadataResponse, 10);
                RecordCandidateEvidence(evidence, "spotify:metadata", metadataResponse?.Items, source);
                var metadataItems = metadataResponse?.Items;
                var metadataCandidate = SelectBestCandidate(
                    metadataItems,
                    title,
                    artist,
                    album,
                    isrc,
                    allowFirstWhenMetadataMissing: false);
                if (!string.IsNullOrWhiteSpace(metadataCandidate?.Id))
                {
                    return metadataCandidate.Id;
                }

                if (metadataItems is { Count: > 0 }
                    && !metadataItems.Any(item =>
                        !string.IsNullOrWhiteSpace(item.Isrc)
                        && string.Equals(NormalizeIsrc(item.Isrc), NormalizeIsrc(isrc), StringComparison.OrdinalIgnoreCase))
                    && !HasConflictingIsrcForAcceptableMetadata(metadataItems, title, artist, album, isrc))
                {
                    var metadataOnlyCandidate = SelectBestCandidate(
                        metadataItems,
                        title,
                        artist,
                        album,
                        isrc: null,
                        allowFirstWhenMetadataMissing: false);
                    if (!string.IsNullOrWhiteSpace(metadataOnlyCandidate?.Id))
                    {
                        return metadataOnlyCandidate.Id;
                    }
                }
            }
        }

        if (searchedMetadataForIsrc)
        {
            // Approved exact-identifier route: one native isrc: query, hydration enabled and
            // no general fallback. The existing validator still decides whether the returned
            // recording is the source recording - proximity alone never accepts a candidate.
            var normalizedIsrc = isrc!.Trim();
            var isrcResponse = await _searchService.SearchByTypeAsync(
                $"isrc:{normalizedIsrc}",
                "track",
                10,
                0,
                cancellationToken,
                hydrateTrackIsrcs: true,
                allowTrackFallbacks: false);
            RecordSearchEvidence(evidence, "spotify:isrc", isrcResponse, 10);
            RecordCandidateEvidence(evidence, "spotify:isrc", isrcResponse?.Items, source);
            return SelectVerifiedCandidate(isrcResponse?.Items, title, artist, album, isrc, null)?.Id;
        }

        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
        {
            return null;
        }

        var query = BuildPlainQuery(title, artist, album);
        var response = await _searchService.SearchByTypeAsync(
            query,
            "track",
            8,
            0,
            cancellationToken,
            hydrateTrackIsrcs: false,
            allowTrackFallbacks: false);
        RecordSearchEvidence(evidence, "spotify:track-search", response, 8);
        RecordCandidateEvidence(evidence, "spotify:track-search", response?.Items, source);
        if (response?.Items == null || response.Items.Count == 0)
        {
            return null;
        }

        return SelectBestCandidate(
            response.Items,
            title,
            artist,
            album,
            isrc,
            allowFirstWhenMetadataMissing: false)?.Id;
    }

    private static bool HasConflictingIsrcForAcceptableMetadata(
        List<SpotifySearchItem> items,
        string title,
        string artist,
        string? album,
        string? isrc)
    {
        var normalizedIsrc = NormalizeIsrc(isrc);
        if (string.IsNullOrWhiteSpace(normalizedIsrc))
        {
            return false;
        }

        var targetTitle = SpotifyTextNormalizer.NormalizeToken(title);
        var targetArtist = SpotifyTextNormalizer.NormalizeToken(artist);
        var targetAlbum = SpotifyTextNormalizer.NormalizeToken(album);
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Isrc))
            {
                continue;
            }

            if (string.Equals(NormalizeIsrc(item.Isrc), normalizedIsrc, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var score = CalculateMatchScore(item, targetTitle, targetArtist, targetAlbum, out var acceptable);
            if (acceptable && score > 0)
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildPlainQuery(string title, string artist, string? album)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(title))
        {
            parts.Add(title.Trim());
        }

        if (!string.IsNullOrWhiteSpace(artist))
        {
            parts.Add(artist.Trim());
        }

        if (!string.IsNullOrWhiteSpace(album))
        {
            parts.Add(album.Trim());
        }

        return string.Join(" ", parts);
    }

    private static SpotifySearchItem? SelectBestCandidate(
        List<SpotifySearchItem>? items,
        string title,
        string artist,
        string? album,
        string? isrc,
        bool allowFirstWhenMetadataMissing)
    {
        if (items == null || items.Count == 0)
        {
            return null;
        }

        var normalizedIsrc = NormalizeIsrc(isrc);
        var targetTitle = SpotifyTextNormalizer.NormalizeToken(title);
        var targetArtist = SpotifyTextNormalizer.NormalizeToken(artist);
        var targetAlbum = SpotifyTextNormalizer.NormalizeToken(album);
        if (!string.IsNullOrWhiteSpace(normalizedIsrc))
        {
            var exactIsrc = items.FirstOrDefault(item =>
                string.Equals(NormalizeIsrc(item.Isrc), normalizedIsrc, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(item.Id));
            if (exactIsrc != null)
            {
                var validation = DeezSpoTag.Services.Matching.TrackCandidateValidator.Validate(
                    new DeezSpoTag.Services.Matching.TrackMatchSource(isrc, title, artist, album, null),
                    ToTrackMatchCandidate(exactIsrc));
                return validation.Accepted ? exactIsrc : null;
            }

            return null;
        }

        var hasMetadataTarget = !string.IsNullOrWhiteSpace(targetTitle)
            || !string.IsNullOrWhiteSpace(targetArtist)
            || !string.IsNullOrWhiteSpace(targetAlbum);
        if (!hasMetadataTarget)
        {
            return allowFirstWhenMetadataMissing
                ? items.FirstOrDefault(static item => !string.IsNullOrWhiteSpace(item.Id))
                : null;
        }

        SpotifySearchItem? best = null;
        var bestScore = -1;
        var bestAcceptable = false;

        foreach (var item in items)
        {
            if (!string.IsNullOrWhiteSpace(item.Isrc)
                && !string.IsNullOrWhiteSpace(normalizedIsrc)
                && !string.Equals(NormalizeIsrc(item.Isrc), normalizedIsrc, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var score = CalculateMatchScore(item, targetTitle, targetArtist, targetAlbum, out _);
            var validation = DeezSpoTag.Services.Matching.TrackCandidateValidator.Validate(
                new DeezSpoTag.Services.Matching.TrackMatchSource(isrc, title, artist, album, null),
                ToTrackMatchCandidate(item));
            if (!validation.Accepted)
            {
                continue;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = item;
                bestAcceptable = true;
            }
        }

        return bestAcceptable ? best : null;
    }

    private static int CalculateMatchScore(
        SpotifySearchItem item,
        string targetTitle,
        string targetArtist,
        string targetAlbum,
        out bool acceptable)
    {
        var itemTitle = SpotifyTextNormalizer.NormalizeToken(item.Name);
        var titleScore = CalculateTitleScore(itemTitle, targetTitle);

        var (itemArtists, itemAlbum) = ParseSubtitle(item.Subtitle);
        var artistScore = CalculateArtistScore(SpotifyTextNormalizer.NormalizeToken(itemArtists), targetArtist);
        var albumScore = CalculateAlbumScore(SpotifyTextNormalizer.NormalizeToken(itemAlbum), targetAlbum);
        acceptable = IsAcceptableMatch(titleScore, artistScore, albumScore, targetTitle, targetArtist, targetAlbum);
        return titleScore + artistScore + albumScore;
    }

    private static bool IsAcceptableMatch(
        int titleScore,
        int artistScore,
        int albumScore,
        string targetTitle,
        string targetArtist,
        string targetAlbum)
    {
        if (!string.IsNullOrWhiteSpace(targetTitle) && !string.IsNullOrWhiteSpace(targetArtist))
        {
            return titleScore > 0 && artistScore > 0;
        }

        if (!string.IsNullOrWhiteSpace(targetTitle))
        {
            return titleScore > 0;
        }

        if (!string.IsNullOrWhiteSpace(targetArtist))
        {
            return artistScore > 0;
        }

        return !string.IsNullOrWhiteSpace(targetAlbum) && albumScore > 0;
    }

    private static int CalculateTitleScore(string itemTitle, string targetTitle)
    {
        if (string.IsNullOrWhiteSpace(itemTitle))
        {
            return 0;
        }

        if (itemTitle == targetTitle)
        {
            return 4;
        }

        return !string.IsNullOrWhiteSpace(targetTitle) && ContainsEitherWay(itemTitle, targetTitle)
            ? 2
            : 0;
    }

    private static int CalculateArtistScore(string itemArtists, string targetArtist)
    {
        if (string.IsNullOrWhiteSpace(itemArtists) || string.IsNullOrWhiteSpace(targetArtist))
        {
            return 0;
        }

        return itemArtists.Contains(targetArtist, StringComparison.Ordinal) ? 2 : 0;
    }

    private static int CalculateAlbumScore(string itemAlbum, string targetAlbum)
    {
        if (string.IsNullOrWhiteSpace(targetAlbum) || string.IsNullOrWhiteSpace(itemAlbum))
        {
            return 0;
        }

        return itemAlbum == targetAlbum || itemAlbum.Contains(targetAlbum, StringComparison.Ordinal)
            ? 1
            : 0;
    }

    private static bool ContainsEitherWay(string left, string right)
        => left.Contains(right, StringComparison.Ordinal) || right.Contains(left, StringComparison.Ordinal);

    private static string NormalizeIsrc(string? isrc)
        => string.IsNullOrWhiteSpace(isrc) ? string.Empty : isrc.Trim().ToUpperInvariant();

    private static (string? Artists, string? Album) ParseSubtitle(string? subtitle)
    {
        if (string.IsNullOrWhiteSpace(subtitle))
        {
            return (null, null);
        }

        foreach (var separator in AlbumSeparators)
        {
            var parts = subtitle.Split(separator, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                return (parts[0].Trim(), parts[1].Trim());
            }
        }

        return (subtitle.Trim(), null);
    }
}
