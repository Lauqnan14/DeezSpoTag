using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Qobuz;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Metadata.Qobuz;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Completed ISRC searches are not a licence to skip a required, permitted metadata route.
/// The saved FallbackSearch preference decides whether that route must complete, is prohibited,
/// or permits the approved ISRC-only negative. Operational failures, truncated pages and
/// unresolved candidates never become Unavailable.
/// </summary>
public sealed class QobuzFallbackSearchPreferenceRegressionTest
{
    private const string Isrc = "USRC12345678";
    private const string Title = "Song";
    private const string Artist = "Artist";
    private const string Album = "Album";

    [Fact]
    public async Task FallbackSearchEnabled_MetadataFindsRecording_Resolves()
    {
        var metadata = new PreferenceMetadata(
            isrcOutcome: RouteOutcome.ConclusiveEmpty,
            metadataOutcome: MetadataOutcome.ValidatedMatch,
            metadataBlocks: false);
        var lookup = await ResolveAsync(metadata, fallbackSearchEnabled: true);

        Assert.Null(lookup.Failure);
        Assert.True(lookup.Value is not null,
            $"calls={metadata.MetadataCalls}:tracks={metadata.LastReturnedTracks}:routes=" + string.Join(" | ", lookup.Evidence.Select(route =>
                $"{route.RouteKey}:done={route.Completed}:exhausted={route.Exhausted}:fail={route.FailureClass}:cands=" +
                string.Join(",", (route.Candidates ?? []).Select(c => c.Disposition + "/" + c.Reason)))));
        Assert.Equal(EngineLookupStatus.Resolved,
            FallbackFailureClassifier.ResolveLookupStatus(lookup.Value is not null, lookup.Evidence));
        Assert.Contains(lookup.Evidence, route => route.RouteKey == "qobuz:official-search");
        Assert.Equal(1, metadata.MetadataCalls);
    }

    [Fact]
    public async Task FallbackSearchEnabled_AllRequiredRoutesCompleteNegatively_IsUnavailable()
    {
        var metadata = new PreferenceMetadata(
            isrcOutcome: RouteOutcome.ConclusiveEmpty,
            metadataOutcome: MetadataOutcome.ConclusiveEmpty,
            metadataBlocks: false);
        var lookup = await ResolveAsync(metadata, fallbackSearchEnabled: true);

        Assert.Null(lookup.Failure);
        Assert.Null(lookup.Value);
        Assert.Equal(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(false, lookup.Evidence));
        Assert.Contains(lookup.Evidence, route => route.RouteKey == "qobuz:official-isrc" && route.Completed && route.Exhausted);
        Assert.Contains(lookup.Evidence, route => route.RouteKey == "qobuz:official-search" && route.Completed && route.Exhausted);
    }

    [Theory]
    [InlineData(MetadataOutcome.Failed)]
    [InlineData(MetadataOutcome.Truncated)]
    [InlineData(MetadataOutcome.UnresolvedCandidate)]
    public async Task FallbackSearchEnabled_IncompleteMetadata_StaysUnanswered(MetadataOutcome outcome)
    {
        var metadata = new PreferenceMetadata(
            isrcOutcome: RouteOutcome.ConclusiveEmpty,
            metadataOutcome: outcome,
            metadataBlocks: false);
        var lookup = await ResolveAsync(metadata, fallbackSearchEnabled: true);

        Assert.Null(lookup.Value);
        Assert.True(
            FallbackFailureClassifier.ResolveLookupStatus(false, lookup.Evidence) != EngineLookupStatus.CompletedEmpty,
            string.Join(" | ", lookup.Evidence.Select(route =>
                $"{route.RouteKey}:cands=" + string.Join(",", (route.Candidates ?? []).Select(c => c.Disposition + "/" + c.Reason)))));
    }

    [Fact]
    public async Task FallbackSearchDisabled_MetadataCallsNeverOccur()
    {
        // The saved preference is honoured by the caller: a fallback step that cannot search
        // never invokes the resolver at all, so no prohibited metadata request is issued.
        var metadata = new PreferenceMetadata(
            isrcOutcome: RouteOutcome.ConclusiveEmpty,
            metadataOutcome: MetadataOutcome.ValidatedMatch,
            metadataBlocks: false);
        var resolver = new QobuzTrackResolver(metadata,
            Options.Create(new DeezSpoTag.Integrations.Qobuz.QobuzApiConfig
            {
                DefaultStore = "us-en", PreferredStores = ["us-en"]
            }),
            NullLogger<QobuzTrackResolver>.Instance);
        var search = new EngineFallbackSearchService(null!, NullLogger<EngineFallbackSearchService>.Instance,
            qobuzTrackResolver: resolver);
        var request = new EngineFallbackSearchRequest(
            Engine: "qobuz", SourceUrl: "", SpotifyId: "", AppleId: "", QobuzId: "", TidalId: "",
            AmazonId: "", Isrc: Isrc, Title: Title, Artist: Artist, Album: Album, DurationMs: 180000,
            DeezerId: "", Quality: "7", ContentType: "stereo", Storefront: "us-en", Language: "en-US",
            MediaUserToken: null, UserCountry: "US", FallbackSearchEnabled: false);

        var result = await search.ResolveAsync(request, CancellationToken.None);

        Assert.Null(result.ResolvedUrl);
        Assert.Equal(0, metadata.MetadataCalls);
    }

    [Fact]
    public async Task SharedCacheHitsKeepCompleteEvidenceAcrossQualitySteps()
    {
        var shared = new QobuzDiscoveryContext();
        var metadata = new PreferenceMetadata(
            isrcOutcome: RouteOutcome.ConclusiveEmpty,
            metadataOutcome: MetadataOutcome.ConclusiveEmpty,
            metadataBlocks: false);

        var first = await ResolveAsync(metadata, fallbackSearchEnabled: true, sharedDiscovery: shared);
        var second = await ResolveAsync(metadata, fallbackSearchEnabled: true, sharedDiscovery: shared);

        Assert.Equal(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(false, first.Evidence));
        Assert.Equal(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(false, second.Evidence));
        Assert.Contains(second.Evidence, route => route.RouteKey == "qobuz:official-search" && route.Completed && route.Exhausted);
        Assert.Contains(second.Evidence, route => route.RouteKey == "qobuz:official-isrc" && route.Completed && route.Exhausted);
    }

    [Theory]
    [InlineData("Song (Live)", "Artist")]
    [InlineData("Song Remix", "Artist")]
    public async Task SubstitutedCandidatesAreRejected(string title, string artist)
    {
        var metadata = new PreferenceMetadata(
            isrcOutcome: RouteOutcome.ConclusiveEmpty,
            metadataOutcome: MetadataOutcome.SubstitutedCandidate,
            metadataBlocks: false,
            candidateTitle: title,
            candidateArtist: artist);
        var lookup = await ResolveAsync(metadata, fallbackSearchEnabled: true);

        Assert.Null(lookup.Value);
        Assert.NotEqual(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(false, lookup.Evidence));
    }

    private static Task<CatalogLookupResult<QobuzTrackResolution>> ResolveAsync(
        PreferenceMetadata metadata,
        bool fallbackSearchEnabled,
        QobuzDiscoveryContext? sharedDiscovery = null)
    {
        var resolver = new QobuzTrackResolver(metadata,
            Options.Create(new DeezSpoTag.Integrations.Qobuz.QobuzApiConfig
            {
                DefaultStore = "us-en", PreferredStores = ["us-en"]
            }),
            NullLogger<QobuzTrackResolver>.Instance);
        return resolver.ResolveLookupAsync(Isrc, Title, Artist, Album, 180000,
            CancellationToken.None, evidenceSink: [], fallbackSearchEnabled: fallbackSearchEnabled,
            sharedDiscovery: sharedDiscovery);
    }

    public enum RouteOutcome { ConclusiveEmpty, Failed, Incomplete }
    public enum MetadataOutcome
    {
        ConclusiveEmpty, ValidatedMatch, Failed, Truncated, UnresolvedCandidate, SubstitutedCandidate
    }

    private sealed class PreferenceMetadata(
        RouteOutcome isrcOutcome,
        MetadataOutcome metadataOutcome,
        bool metadataBlocks,
        string candidateTitle = Title,
        string candidateArtist = Artist) : IQobuzMetadataService
    {
        public int MetadataCalls { get; private set; }
        public int LastReturnedTracks { get; private set; }

        private IReadOnlyList<LookupRouteEvidence> IsrcEvidence => isrcOutcome switch
        {
            RouteOutcome.Failed =>
            [
                new LookupRouteEvidence("qobuz:official-isrc", true, false, false,
                    FallbackFailureClassifier.ProviderTimeout, 0, "timed out"),
                new LookupRouteEvidence("qobuz:catalog-isrc", true, true, true)
            ],
            RouteOutcome.Incomplete =>
            [
                new LookupRouteEvidence("qobuz:official-isrc", true, true, false),
                new LookupRouteEvidence("qobuz:catalog-isrc", true, true, true)
            ],
            _ =>
            [
                new LookupRouteEvidence("qobuz:official-isrc", true, true, true),
                new LookupRouteEvidence("qobuz:catalog-isrc", true, true, true)
            ]
        };

        private IReadOnlyList<LookupRouteEvidence> MetadataEvidence => metadataOutcome switch
        {
            MetadataOutcome.Failed =>
            [
                new LookupRouteEvidence("qobuz:official-search", true, false, false,
                    FallbackFailureClassifier.ProviderTimeout, 0, "timed out"),
                new LookupRouteEvidence("qobuz:catalog-search", true, true, true)
            ],
            MetadataOutcome.Truncated =>
            [
                new LookupRouteEvidence("qobuz:official-search", true, true, false),
                new LookupRouteEvidence("qobuz:catalog-search", true, true, true)
            ],
            MetadataOutcome.UnresolvedCandidate =>
            [
                new LookupRouteEvidence("qobuz:official-search", true, true, true, Candidates:
                [
                    new LookupCandidateEvidence("qobuz:official-search", "42",
                        LookupCandidateDisposition.Unresolved, "missing_candidate_title")
                ]),
                new LookupRouteEvidence("qobuz:catalog-search", true, true, true)
            ],
            MetadataOutcome.SubstitutedCandidate =>
            [
                new LookupRouteEvidence("qobuz:official-search", true, true, true, Candidates:
                [
                    new LookupCandidateEvidence("qobuz:official-search", "42",
                        LookupCandidateDisposition.Unresolved, "version_drift")
                ]),
                new LookupRouteEvidence("qobuz:catalog-search", true, true, true)
            ],
            _ =>
            [
                new LookupRouteEvidence("qobuz:official-search", true, true, true),
                new LookupRouteEvidence("qobuz:catalog-search", true, true, true)
            ]
        };

        public async Task<CatalogLookupResult<QobuzTrack>> FindTrackByIsrcLookupAsync(
            string requested, CancellationToken ct)
        {
            await Task.Yield();
            var failure = isrcOutcome == RouteOutcome.Failed ? new TimeoutException("timed out") : null;
            return new CatalogLookupResult<QobuzTrack>(null, IsrcEvidence, failure);
        }

        public async Task<CatalogLookupResult<List<QobuzTrack>>> SearchTracksLookupWithStopAsync(
            string query, CancellationToken ct, Func<IReadOnlyList<QobuzTrack>, bool>? stopWhen)
        {
            MetadataCalls++;
            if (metadataBlocks) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            List<QobuzTrack> tracks = metadataOutcome switch
            {
                MetadataOutcome.ValidatedMatch =>
                [
                    new QobuzTrack { Id = 42, ISRC = Isrc, Title = Title, Duration = 180,
                        Album = new QobuzAlbum { Title = Album },
                        Performer = new QobuzArtist { Name = Artist } }
                ],
                MetadataOutcome.UnresolvedCandidate =>
                [
                    new QobuzTrack { Id = 43, ISRC = Isrc, Title = null, Duration = 180 }
                ],
                MetadataOutcome.SubstitutedCandidate =>
                [
                    new QobuzTrack { Id = 42, ISRC = Isrc, Title = candidateTitle, Duration = 180,
                        Album = new QobuzAlbum { Title = Album },
                        Performer = new QobuzArtist { Name = candidateArtist } }
                ],
                _ => []
            };
            LastReturnedTracks = tracks.Count;
            var failure = metadataOutcome == MetadataOutcome.Failed ? new TimeoutException("timed out") : null;
            return new CatalogLookupResult<List<QobuzTrack>>(tracks, MetadataEvidence, failure);
        }

        public Task<QobuzTrack?> FindTrackByISRC(string isrc, CancellationToken ct) => Task.FromResult<QobuzTrack?>(null);
        public Task<QobuzAlbum?> FindAlbumByUPC(string upc, CancellationToken ct) => Task.FromResult<QobuzAlbum?>(null);
        public Task<QobuzArtist?> FindArtistByName(string name, CancellationToken ct) => Task.FromResult<QobuzArtist?>(null);
        public Task<List<QobuzTrack>> SearchTracks(string query, CancellationToken ct) => Task.FromResult<List<QobuzTrack>>([]);
        public Task<List<QobuzTrack>> SearchAlbumTracks(string query, CancellationToken ct) => Task.FromResult<List<QobuzTrack>>([]);
        public Task<List<QobuzTrack>> SearchTracksAutosuggest(string query, string? store, CancellationToken ct) => Task.FromResult<List<QobuzTrack>>([]);
        public Task<List<QobuzAlbum>> SearchAlbums(string query, CancellationToken ct) => Task.FromResult<List<QobuzAlbum>>([]);
        public Task<List<QobuzArtist>> SearchArtists(string query, CancellationToken ct) => Task.FromResult<List<QobuzArtist>>([]);
        public Task<QobuzArtist?> GetArtistDiscography(int artistId, string store, CancellationToken ct) => Task.FromResult<QobuzArtist?>(null);
        public Task<List<QobuzAlbum>> GetArtistAlbums(int artistId, string store, CancellationToken ct) => Task.FromResult<List<QobuzAlbum>>([]);
        public Task<QobuzTrack?> GetTrack(int trackId, CancellationToken ct) => Task.FromResult<QobuzTrack?>(null);
    }
}
