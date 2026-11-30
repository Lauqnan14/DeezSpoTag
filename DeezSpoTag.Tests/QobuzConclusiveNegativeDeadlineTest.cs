using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Qobuz;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Metadata.Qobuz;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// A conclusive ISRC negative must be returnable while a slower metadata route is still
/// pending. Waiting for every sibling route before applying the exhaustive-negative rule
/// turns a proven absence into a bare <c>qobuz-timeout</c> and blocks the availability
/// verdict even though both authoritative ISRC routes have already answered.
/// </summary>
public sealed class QobuzConclusiveNegativeDeadlineTest
{
    private const string Isrc = "USRC12345678";

    [Fact]
    public async Task ConclusiveIsrcNegative_ReturnsBeforePendingMetadataRouteFinishes()
    {
        var metadata = new SplitDeadlineMetadata(Isrc, IsrcRouteOutcome.ConclusiveEmpty, metadataBlocks: true);
        var resolver = new QobuzTrackResolver(metadata,
            Options.Create(new QobuzApiConfig { DefaultStore = "us-en", PreferredStores = ["us-en"] }),
            NullLogger<QobuzTrackResolver>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var lookup = await resolver.ResolveLookupAsync(Isrc, "Song", "Artist", "Album", 180000,
            deadline.Token, evidenceSink: []);

        Assert.False(deadline.IsCancellationRequested);
        Assert.Null(lookup.Failure);
        Assert.Null(lookup.Value);
        Assert.Equal(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(false, lookup.Evidence));
        Assert.Contains(lookup.Evidence, route => route.RouteKey == "qobuz:official-isrc"
            && route.RequiredForNegative && route.Completed && route.Exhausted);
        Assert.Contains(lookup.Evidence, route => route.RouteKey == "qobuz:catalog-isrc"
            && route.RequiredForNegative && route.Completed && route.Exhausted);
        // The verdict rests only on the two authoritative ISRC routes. Metadata discovery may
        // not even have started; it must never be required for a conclusive absence.
        Assert.DoesNotContain(lookup.Evidence, route => route.RouteKey == "qobuz:official-search"
            && route.Completed);
    }

    [Fact]
    public async Task IsrcMatchWithConflictingMetadata_IsNotAnEarlyNegative()
    {
        // A returned track carrying the requested ISRC but contradicting the recording is a
        // conflicting identity, not an absence. It must never take the exhaustive-negative
        // shortcut just because the ISRC routes answered.
        var metadata = new SplitDeadlineMetadata(Isrc, IsrcRouteOutcome.ContradictoryMatch, metadataBlocks: false);
        var resolver = new QobuzTrackResolver(metadata,
            Options.Create(new QobuzApiConfig { DefaultStore = "us-en", PreferredStores = ["us-en"] }),
            NullLogger<QobuzTrackResolver>.Instance);

        var lookup = await resolver.ResolveLookupAsync(Isrc, "A completely different song",
            "A completely different artist", "Album", 180000, CancellationToken.None, evidenceSink: []);

        Assert.Null(lookup.Value);
        Assert.All(lookup.Evidence, route => Assert.NotNull(route));
        Assert.NotEqual(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(lookup.Value is not null, lookup.Evidence));
    }

    [Fact]
    public async Task IncompleteIsrcCoverage_IsNotAnEarlyNegative()
    {
        var metadata = new SplitDeadlineMetadata(Isrc, IsrcRouteOutcome.IncompleteCoverage, metadataBlocks: false);
        var resolver = new QobuzTrackResolver(metadata,
            Options.Create(new QobuzApiConfig { DefaultStore = "us-en", PreferredStores = ["us-en"] }),
            NullLogger<QobuzTrackResolver>.Instance);

        var lookup = await resolver.ResolveLookupAsync(Isrc, "Song", "Artist", "Album", 180000,
            CancellationToken.None, evidenceSink: []);

        Assert.Null(lookup.Value);
        Assert.NotEqual(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(lookup.Value is not null, lookup.Evidence));
    }

    [Fact]
    public async Task OperationalFailureInIsrcRoutes_IsNotAnEarlyNegative()
    {
        var metadata = new SplitDeadlineMetadata(Isrc, IsrcRouteOutcome.OperationalFailure, metadataBlocks: false);
        var resolver = new QobuzTrackResolver(metadata,
            Options.Create(new QobuzApiConfig { DefaultStore = "us-en", PreferredStores = ["us-en"] }),
            NullLogger<QobuzTrackResolver>.Instance);

        var lookup = await resolver.ResolveLookupAsync(Isrc, "Song", "Artist", "Album", 180000,
            CancellationToken.None, evidenceSink: []);

        Assert.Null(lookup.Value);
        Assert.NotEqual(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(lookup.Value is not null, lookup.Evidence));
        Assert.Contains(lookup.Evidence, route => route.RouteKey == "qobuz:official-isrc"
            && !string.IsNullOrWhiteSpace(route.FailureClass));
    }

    private enum IsrcRouteOutcome
    {
        ConclusiveEmpty,
        ContradictoryMatch,
        IncompleteCoverage,
        OperationalFailure
    }

    /// <summary>
    /// ISRC routes answer asynchronously; the metadata route either stays pending until the
    /// caller's deadline (the live race) or answers incompletely. No real HTTP or 10 s wait.
    /// </summary>
    private sealed class SplitDeadlineMetadata(
        string isrc,
        IsrcRouteOutcome outcome,
        bool metadataBlocks) : IQobuzMetadataService
    {
        public int MetadataCalls { get; private set; }

        private IReadOnlyList<LookupRouteEvidence> IsrcEvidence => outcome switch
        {
            IsrcRouteOutcome.ConclusiveEmpty =>
            [
                new LookupRouteEvidence("qobuz:official-isrc", true, true, true),
                new LookupRouteEvidence("qobuz:catalog-isrc", true, true, true),
                new LookupRouteEvidence("qobuz:autosuggest-isrc", false, true, false)
            ],
            IsrcRouteOutcome.ContradictoryMatch =>
            [
                new LookupRouteEvidence("qobuz:official-isrc", true, true, false),
                new LookupRouteEvidence("qobuz:catalog-isrc", true, true, false),
                new LookupRouteEvidence("qobuz:autosuggest-isrc", false, true, false)
            ],
            IsrcRouteOutcome.IncompleteCoverage =>
            [
                new LookupRouteEvidence("qobuz:official-isrc", true, true, false),
                new LookupRouteEvidence("qobuz:catalog-isrc", true, true, true),
                new LookupRouteEvidence("qobuz:autosuggest-isrc", false, true, false)
            ],
            _ =>
            [
                new LookupRouteEvidence("qobuz:official-isrc", true, false, false,
                    FallbackFailureClassifier.ProviderTimeout, 0, "timed out"),
                new LookupRouteEvidence("qobuz:catalog-isrc", true, true, true),
                new LookupRouteEvidence("qobuz:autosuggest-isrc", false, true, false)
            ]
        };

        public async Task<CatalogLookupResult<QobuzTrack>> FindTrackByIsrcLookupAsync(string requested, CancellationToken ct)
        {
            await Task.Yield();
            if (outcome == IsrcRouteOutcome.ContradictoryMatch)
            {
                return new CatalogLookupResult<QobuzTrack>(
                    new QobuzTrack { Id = 42, ISRC = isrc, Title = "Different song", Duration = 180 },
                    IsrcEvidence);
            }
            if (outcome == IsrcRouteOutcome.OperationalFailure)
            {
                return new CatalogLookupResult<QobuzTrack>(null, IsrcEvidence, new TimeoutException("timed out"));
            }
            return new CatalogLookupResult<QobuzTrack>(null, IsrcEvidence);
        }

        public async Task<CatalogLookupResult<List<QobuzTrack>>> SearchTracksLookupWithStopAsync(
            string query, CancellationToken ct, Func<IReadOnlyList<QobuzTrack>, bool>? stopWhen)
        {
            MetadataCalls++;
            if (metadataBlocks)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return new CatalogLookupResult<List<QobuzTrack>>(new List<QobuzTrack>(),
                [new LookupRouteEvidence("qobuz:official-search", true, true, false)]);
        }

        public Task<QobuzTrack?> FindTrackByISRC(string isrc, CancellationToken ct) => Task.FromResult<QobuzTrack?>(null);
        public Task<QobuzAlbum?> FindAlbumByUPC(string upc, CancellationToken ct) => Task.FromResult<QobuzAlbum?>(null);
        public Task<QobuzArtist?> FindArtistByName(string name, CancellationToken ct) => Task.FromResult<QobuzArtist?>(null);
        public Task<List<QobuzTrack>> SearchTracks(string query, CancellationToken ct) => Task.FromResult<List<QobuzTrack>>([]);
        public Task<List<QobuzTrack>> SearchAlbumTracks(string query, CancellationToken ct) => Task.FromResult<List<QobuzTrack>>([]);
        public Task<List<QobuzTrack>> SearchTracksAutosuggest(string query, string? store, CancellationToken ct)
            => Task.FromResult<List<QobuzTrack>>([]);
        public Task<List<QobuzAlbum>> SearchAlbums(string query, CancellationToken ct) => Task.FromResult<List<QobuzAlbum>>([]);
        public Task<List<QobuzArtist>> SearchArtists(string query, CancellationToken ct) => Task.FromResult<List<QobuzArtist>>([]);
        public Task<QobuzArtist?> GetArtistDiscography(int artistId, string store, CancellationToken ct) => Task.FromResult<QobuzArtist?>(null);
        public Task<List<QobuzAlbum>> GetArtistAlbums(int artistId, string store, CancellationToken ct) => Task.FromResult<List<QobuzAlbum>>([]);
        public Task<QobuzTrack?> GetTrack(int trackId, CancellationToken ct) => Task.FromResult<QobuzTrack?>(null);
    }
}
