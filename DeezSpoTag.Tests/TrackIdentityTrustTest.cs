using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Authentication;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Services.Metadata.Qobuz;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class TrackIdentityTrustTest
{
    [Fact]
    public void MuttVariantCandidatesCannotBeForcedBySimilarNames()
    {
        var source = new DeezSpoTag.Services.Matching.TrackMatchSource("FR8GV2612730", "Mutt Rmx", "Leon Thomas", null, 198000);
        var wrongLong = new DeezSpoTag.Services.Matching.TrackMatchCandidate(
            "1", null, "Mutt Rmx", "Leon Thomas", null, 257000);
        var wrongCb = new DeezSpoTag.Services.Matching.TrackMatchCandidate(
            "2", "WC77P559460W", "Mutt (Rmx - Cellular Beats Edition)", "Leon Thomas", null, 200000);
        Assert.False(DeezSpoTag.Services.Matching.TrackCandidateValidator.Validate(source, wrongLong).Accepted);
        Assert.False(DeezSpoTag.Services.Matching.TrackCandidateValidator.Validate(source, wrongCb).Accepted);
    }

    [Fact]
    public void SourceHydrationFillsOnlyMissingSameIdFacts()
    {
        var dir = new System.IO.DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "DeezSpoTag.Web", "DeezSpoTag.Web.csproj")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        var source = System.IO.File.ReadAllText(System.IO.Path.Combine(dir!.FullName, "DeezSpoTag.Web", "Services", "TrackIdentityResolver.cs"));
        Assert.Contains("string.IsNullOrWhiteSpace(state.Album)", source, StringComparison.Ordinal);
        Assert.Contains("!state.DurationMs.HasValue", source, StringComparison.Ordinal);
        Assert.Contains("state.Isrc ??= track.Isrc", source, StringComparison.Ordinal);
        Assert.Contains("state.DurationMs ??= track.Duration", source, StringComparison.Ordinal);
        var hydrateStart = source.IndexOf("private async Task HydrateDeezerIsrcAsync", StringComparison.Ordinal);
        var hydrateEnd = source.IndexOf("private async Task ResolveSpotifyAsync", StringComparison.Ordinal);
        Assert.True(hydrateStart >= 0 && hydrateEnd > hydrateStart);
        Assert.DoesNotContain("EnsureAuthenticatedAsync()", source[hydrateStart..hydrateEnd], StringComparison.Ordinal);
    }

    [Fact]
    public void ProviderOutcomesPreservePositiveEmptyFailureAndUnknown()
    {
        var complete = new[]
        {
            new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence("provider:isrc", true, true, true),
            new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence("provider:metadata", true, true, true)
        };
        var failed = new[]
        {
            new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence("provider:isrc", true, true, true),
            new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence("provider:metadata", true, true, false,
                DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ProviderRateLimited, 429)
        };
        var resolver = DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ResolveLookupStatus;

        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Resolved,
            resolver(true, failed));
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedEmpty,
            resolver(false, complete));
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
            resolver(false, failed));
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
            resolver(false, []));
        // An optional page failure cannot block an otherwise complete required answer,
        // but it cannot turn incomplete required coverage into a negative either.
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedEmpty,
            resolver(false, [.. complete, new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence("provider:page", false, true, true, "provider_page_denied", 403)]));
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
            resolver(false, [new DeezSpoTag.Services.Download.Identity.LookupRouteEvidence("provider:page", false, true, true, "provider_page_denied", 403)]));
    }

    [Fact]
    public async Task QobuzUnresolvedLookupIsNeverACompletedAbsence()
    {
        var resolver = new DeezSpoTag.Services.Metadata.Qobuz.QobuzTrackResolver(
            new FakeQobuzMetadataService(new DeezSpoTag.Core.Models.Qobuz.QobuzTrack()),
            Microsoft.Extensions.Options.Options.Create(new QobuzApiConfig()),
            new Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Services.Metadata.Qobuz.QobuzTrackResolver>());

        var lookup = await resolver.ResolveLookupAsync("QZDA72400612", "Afro (mama oh)", "Rorexxie",
            "Sikiliza Bazee", 461000, CancellationToken.None);

        Assert.Null(lookup.Value);
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ResolveLookupStatus(false, lookup.Evidence));
    }

    [Fact]
    public async Task TidalTypedLookup_DistinguishesCleanEmptyFromOperationalFailure()
    {
        var cleanEmpty = new NonYouTubeIsrcHarness(failTidalIsrcLookup: true);
        var empty = await cleanEmpty.TidalService.ResolveTrackIdentityLookupAsync(
            "Song Title", "Artist Name", "USABC1234567", 180, CancellationToken.None);

        Assert.Null(empty.Value);
        Assert.NotEmpty(empty.Evidence);
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedEmpty,
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ResolveLookupStatus(false, empty.Evidence));
        // The legacy wrapper must still swallow the native "no tracks" signal.
        Assert.Null(await cleanEmpty.TidalService.ResolveTrackUrlAsync(
            "Song Title", "Artist Name", "USABC1234567", 180, CancellationToken.None));

        var failing = new NonYouTubeIsrcHarness(
            tidalIsrcStatus: System.Net.HttpStatusCode.InternalServerError);
        var failed = await failing.TidalService.ResolveTrackIdentityLookupAsync(
            "Song Title", "Artist Name", "USABC1234567", 180, CancellationToken.None);

        Assert.Null(failed.Value);
        Assert.NotNull(failed.Failure);
        Assert.Contains(failed.Evidence, route =>
            !route.Completed && route.HttpStatusCode == 500 && !string.IsNullOrWhiteSpace(route.FailureClass));
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ResolveLookupStatus(false, failed.Evidence));
        Assert.Null(await failing.TidalService.ResolveTrackUrlAsync(
            "Song Title", "Artist Name", "USABC1234567", 180, CancellationToken.None));
    }

    [Fact]
    public void AppleSearchCoverageUsesTheSongsArrayTheCandidateParserReads()
    {
        using var doc = JsonDocument.Parse(
            "{\"results\":{\"songs\":{\"data\":[{\"id\":\"1\"},{\"id\":\"2\"}]}},\"data\":[]}");
        var method = typeof(TrackIdentityResolver).GetMethod("AppleSearchSongCount",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);

        Assert.Equal(2, (int?)method!.Invoke(null, [doc.RootElement])!);

        // A missing/malformed array is unknown, not a valid empty page that proves absence.
        using var malformed = JsonDocument.Parse("{\"results\":{}}");
        Assert.Null(method.Invoke(null, [malformed.RootElement]));
        using var validEmpty = JsonDocument.Parse("{\"results\":{\"songs\":{\"data\":[]}}}");
        Assert.Equal(0, (int?)method.Invoke(null, [validEmpty.RootElement])!);
    }

    [Fact]
    public void SpotifyPlainSearchFullWindowIsNotExhaustedWhenTotalIsHigher()
    {
        var method = typeof(SpotifyIdResolver).GetMethod("RecordSearchEvidence",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var items = Enumerable.Range(0, 8)
            .Select(index => new SpotifySearchItem($"id-{index}", "Song", "track", "", null, "Artist", 180000))
            .ToList();
        var response = new SpotifySearchTypeResponse("track", items, 100);
        var evidence = new List<LookupRouteEvidence>();

        method!.Invoke(null, [evidence, "spotify:track-search", response, 8]);

        Assert.Contains(evidence, route => route.Completed && !route.Exhausted);
    }

    [Fact]
    public void DefinitiveRejectionIsNotAmbiguousIdentity()
    {
        var source = new DeezSpoTag.Services.Matching.TrackMatchSource(
            "USABC1234567", "Song", "Artist", null, 180000);
        var candidate = new DeezSpoTag.Services.Matching.TrackMatchCandidate(
            "provider-1", "USZZZ9999999", "Song", "Artist", null, 180000);
        var validation = DeezSpoTag.Services.Matching.TrackCandidateValidator.Validate(source, candidate);

        Assert.Equal("isrc_mismatch", validation.Reason);
        Assert.Equal(LookupCandidateDisposition.DefinitivelyDifferent,
            FallbackFailureClassifier.ClassifyCandidateRejection(source, candidate, validation, hasCompleteNativeIdentity: true));
        Assert.Equal(LookupCandidateDisposition.Unresolved,
            FallbackFailureClassifier.ClassifyCandidateRejection(source, candidate, validation, hasCompleteNativeIdentity: false));
    }

    [Fact]
    public void MissingFactsNeverProveAbsence()
    {
        var source = new DeezSpoTag.Services.Matching.TrackMatchSource(null, "Song", "Artist", null, 0);
        var candidate = new DeezSpoTag.Services.Matching.TrackMatchCandidate("provider-2", null, "Song", null, null, null);
        var validation = DeezSpoTag.Services.Matching.TrackCandidateValidator.Validate(source, candidate);

        Assert.False(validation.Accepted);
        Assert.Equal(LookupCandidateDisposition.Unresolved,
            FallbackFailureClassifier.ClassifyCandidateRejection(source, candidate, validation, hasCompleteNativeIdentity: true));
    }

    [Fact]
    public void AcceptedValidationCannotBeOverriddenByRejectionClassification()
    {
        var source = new DeezSpoTag.Services.Matching.TrackMatchSource(
            "USABC1234567", "Song (Live)", "Artist", null, 180000);
        var candidate = new DeezSpoTag.Services.Matching.TrackMatchCandidate(
            "provider-3", "USABC1234567", "Song (Live)", "Artist", null, 180000);
        var validation = DeezSpoTag.Services.Matching.TrackCandidateValidator.Validate(source, candidate);

        Assert.True(validation.Accepted);
        Assert.Equal(LookupCandidateDisposition.Accepted,
            FallbackFailureClassifier.ClassifyCandidateRejection(source, candidate, validation, hasCompleteNativeIdentity: false));
    }

    [Fact]
    public async Task PublicDeezerMetadataResolvesWithoutArl()
    {
        // No saved login: EnsureAuthenticatedAsync is false, yet the public catalogue read
        // (isrc:<code>) must still resolve a validated identity.
        var session = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance, () => null, () => new DeezerRecoveryHandler());
        var client = new DeezerClient(NullLogger<DeezerClient>.Instance, session);
        var auth = new AuthenticatedDeezerService(
            NullLogger<AuthenticatedDeezerService>.Instance, client, new StubLoginStorage());
        var resolver = new TrackIdentityResolver(
            null!, null!, null!, null!, null!, null!, auth, client, null,
            NullLogger<TrackIdentityResolver>.Instance);
        var request = new TrackIdentityResolutionRequest(
            "shazam", null, "Song Title", "Artist Name", "Album", AmazonIsrc, 180000,
            TargetPlatforms: ["deezer"]);

        var result = await resolver.ResolveAsync(request, CancellationToken.None);

        Assert.Equal("4249878541", result.DeezerId);
        Assert.Equal("2", result.DeezerAlbumId);
        Assert.Equal("Album", result.DeezerAlbumTitle);
        Assert.Equal("https://e-cdns-images.dzcdn.net/images/cover/abc/250x250-000000-80-0-0.jpg", result.DeezerAlbumCoverUrl);
        Assert.Contains(result.Candidates,
            candidate => candidate.Platform == "deezer" && candidate.Accepted);
    }

    [Fact]
    public async Task TidalRejectedCandidatesAreNotAnEmptyCatalogue()
    {
        // The default v2 fixture returns a real track whose identity contradicts this request.
        // Validation rejects it; that must stay identity_unresolved, never an absent recording.
        var harness = new NonYouTubeIsrcHarness();
        var lookup = await harness.TidalService.ResolveTrackIdentityLookupAsync(
            "Unrelated Song", "Unrelated Artist", "USZZZ9999999", 0, CancellationToken.None);

        Assert.Null(lookup.Value);
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ResolveLookupStatus(false, lookup.Evidence));
        Assert.Contains(lookup.Evidence.SelectMany(route => route.Candidates ?? []),
            candidate => candidate.Disposition is DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.DefinitivelyDifferent
                or DeezSpoTag.Services.Download.Identity.LookupCandidateDisposition.Unresolved);
    }

    [Fact]
    public async Task TidalDefinitiveNegativeReachesCompletedEmptyThroughMatrix()
    {
        var harness = new NonYouTubeIsrcHarness();
        var resolver = harness.CreateResolver();
        var request = new TrackIdentityResolutionRequest(
            "shazam", null, "Song Title", "Artist Name", null, "USZZZ9999999", 180000,
            TargetPlatforms: ["tidal"]);

        var result = await resolver.ResolveAsync(request, CancellationToken.None);
        var candidate = Assert.Single(result.Candidates, item => item.Platform == "tidal");

        Assert.False(candidate.Accepted);
        Assert.True(candidate.FailureClass is null,
            string.Join(" | ", (candidate.LookupEvidence ?? []).Select(route =>
                $"{route.RouteKey}:{route.FailureClass}:{route.Detail}")));
        Assert.Equal(EngineLookupStatus.CompletedEmpty,
            FallbackFailureClassifier.ResolveLookupStatus(false, candidate.LookupEvidence ?? []));
    }

    /// <summary>
    /// A validated positive may win despite a sibling native route failing, but the failing
    /// route's class and status must survive on the accepted matrix candidate. Dropping them
    /// made a throttled Qobuz discovery indistinguishable from a clean successful lookup.
    /// </summary>
    [Fact]
    public async Task AcceptedIdentityRetainsSiblingFailureEvidence()
    {
        var evidence = new[]
        {
            new LookupRouteEvidence("qobuz:official-isrc", true, true, true),
            new LookupRouteEvidence("qobuz:catalog-search", true, false, false,
                FallbackFailureClassifier.ProviderRateLimited, 429, "throttled")
        };
        var harness = new NonYouTubeIsrcHarness(qobuz: new FakeQobuzMetadataService(
            QobuzTrack(QobuzIsrc), typedEvidence: evidence));
        var request = new TrackIdentityResolutionRequest(
            "shazam", null, "Song Title", "Artist Name", null, QobuzIsrc, 180000,
            TargetPlatforms: ["qobuz"]);

        var result = await harness.CreateResolver().ResolveAsync(request, CancellationToken.None);
        var candidate = Assert.Single(result.Candidates, item => item.Platform == "qobuz");

        Assert.True(candidate.Accepted);
        Assert.Equal(FallbackFailureClassifier.ProviderRateLimited, candidate.FailureClass);
        Assert.Equal(429, candidate.HttpStatusCode);
        Assert.Equal(2, (candidate.LookupEvidence ?? []).Count);
    }

    [Fact]
    public async Task AmazonTypedLookup_DistinguishesCompletedSearchFromOperationalFailure()
    {
        static AmazonMusicMetadataService Build(AmazonRecoveryHandler handler) => new(
            new FakeHttpClientFactory(handler),
            new PlatformAuthService(
                new FakeWebHostEnvironment(), NullLogger<PlatformAuthService>.Instance, FakeDataProtectionProvider.Instance),
            NullLogger<AmazonMusicMetadataService>.Instance);

        var empty = await Build(new AmazonRecoveryHandler("{\"items\":[]}"))
            .ResolveTrackLookupAsync("Song Title", "Artist Name", null, 180000, null, CancellationToken.None);

        Assert.Null(empty.Value);
        Assert.NotEmpty(empty.Evidence);
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedEmpty,
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ResolveLookupStatus(false, empty.Evidence));

        var failed = await Build(new AmazonRecoveryHandler("{}", System.Net.HttpStatusCode.InternalServerError))
            .ResolveTrackLookupAsync("Song Title", "Artist Name", null, 180000, null, CancellationToken.None);

        Assert.Null(failed.Value);
        Assert.Contains(failed.Evidence, route =>
            !route.Completed && !string.IsNullOrWhiteSpace(route.FailureClass)
            && !string.IsNullOrWhiteSpace(route.Detail));
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ResolveLookupStatus(false, failed.Evidence));

        // A full candidate window may hide further results and must not prove absence.
        var fullWindowJson = "{\"items\":[" + string.Join(",", Enumerable.Range(1, 25).Select(index =>
            $"{{\"iconButton\":{{\"observer\":{{\"storageKey\":\"B00TEST{index:D4}:B00ALB{index:D4}\"}}}}," +
            $"\"primaryText\":{{\"title\":\"Song {index}\"}},\"secondaryText1\":\"Artist Name\"," +
            $"\"isrc\":\"USZZZ{index:D6}\"}}")) + "]}";
        var truncated = await Build(new AmazonRecoveryHandler(fullWindowJson))
            .ResolveTrackLookupAsync("Unrelated", "Artist Name", null, 180000, null, CancellationToken.None);
        Assert.Null(truncated.Value);
        Assert.Contains(truncated.Evidence, route => route.Completed && !route.Exhausted);
        Assert.Equal(DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.Failed,
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.ResolveLookupStatus(false, truncated.Evidence));
    }


    /// <summary>
    /// The exact source video is authoritative for the YouTube identity: a browser-supplied
    /// or matrix-supplied video id naming a different video never replaces the video the
    /// request actually carries, and the canonical watch URL is preserved with it.
    /// </summary>
    [Theory]
    [InlineData("dQw4w9WgXcQ", "other-video-id")]
    [InlineData("dQw4w9WgXcQ", "")]
    public void YouTubeSourceIdCannotBeReplacedByAnotherVideo(string sourceId, string conflictingId)
    {
        var request = new TrackIdentityResolutionRequest(
            SourcePlatform: "ytmusic",
            SourceUrl: $"https://music.youtube.com/watch?v={sourceId}",
            Title: "Song",
            Artist: "Artist",
            Album: null,
            Isrc: null,
            DurationMs: null,
            YouTubeMusicId: conflictingId,
            YouTubeMusicUrl: string.IsNullOrWhiteSpace(conflictingId) ? null : $"https://music.youtube.com/watch?v={conflictingId}");
        var stateType = typeof(DeezSpoTag.Web.Services.TrackIdentityResolver).GetNestedType("IdentityState", System.Reflection.BindingFlags.NonPublic)!;
        var fromRequest = stateType.GetMethod("FromRequest", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
        var state = fromRequest.Invoke(null, [request])!;

        // The matrix identity is never seeded from the browser; the selected video is provenance.
        Assert.Null(stateType.GetProperty("YouTubeMusicId")!.GetValue(state) as string);
        Assert.Equal(sourceId, stateType.GetProperty("OriginalYouTubeMusicId")!.GetValue(state) as string);
        Assert.Equal($"https://music.youtube.com/watch?v={sourceId}",
            stateType.GetProperty("OriginalYouTubeMusicUrl")!.GetValue(state) as string);
    }

    /// <summary>
    /// A non-YouTube origin only honors a seeded YouTube identity when it names a real video
    /// id or carries a URL with one; garbage ids and non-YouTube URLs are not seeded.
    /// </summary>
    [Theory]
    [InlineData("!!not-a-video-id!!", null, true)]
    [InlineData(null, "https://example.test/not-youtube", true)]
    [InlineData(null, null, true)]
    [InlineData("dQw4w9WgXcQ", null, false)]
    [InlineData(null, "https://music.youtube.com/watch?v=dQw4w9WgXcQ", false)]
    public void YouTubeInvalidIdIsNotSeeded(string? seededId, string? seededUrl, bool expectEmpty)
    {
        var request = new TrackIdentityResolutionRequest(
            SourcePlatform: "deezer",
            SourceUrl: "https://www.deezer.com/track/4249878541",
            Title: "Song",
            Artist: "Artist",
            Album: null,
            Isrc: null,
            DurationMs: null,
            YouTubeMusicId: seededId,
            YouTubeMusicUrl: seededUrl);
        var stateType = typeof(DeezSpoTag.Web.Services.TrackIdentityResolver).GetNestedType("IdentityState", System.Reflection.BindingFlags.NonPublic)!;
        var fromRequest = stateType.GetMethod("FromRequest", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
        var state = fromRequest.Invoke(null, [request])!;

        var youTubeId = stateType.GetProperty("YouTubeMusicId")!.GetValue(state) as string;
        if (expectEmpty)
        {
            Assert.True(string.IsNullOrWhiteSpace(youTubeId));
            Assert.Null(stateType.GetProperty("YouTubeMusicUrl")!.GetValue(state));
        }
        else
        {
            Assert.Equal("dQw4w9WgXcQ", youTubeId);
        }
    }


    /// <summary>
    /// The central matrix resolves an outbound YouTube identity for a non-YouTube origin through
    /// the shared validated operation, and a YouTube origin never searches for a replacement:
    /// its exact source video is already its identity.
    /// </summary>
    [Fact]
    public async Task MatrixResolvesYouTubeTarget_ForNonYouTubeOriginOnly()
    {
        var handler = new YouTubeRowHandler(title: "Paranoid Android");
        var resolver = CentralResolver(handler);

        var resolution = await resolver.ResolveAsync(new TrackIdentityResolutionRequest(
            SourcePlatform: "deezer",
            SourceUrl: "https://www.deezer.com/track/4249878541",
            Title: "Paranoid Android",
            Artist: "Radiohead",
            Album: "OK Computer",
            Isrc: null,
            DurationMs: 383_000,
            TargetPlatforms: ["ytmusic"]), CancellationToken.None);

        Assert.Equal("abc123XYZ", resolution.YouTubeMusicId);
        Assert.Equal("https://music.youtube.com/watch?v=abc123XYZ", resolution.YouTubeMusicUrl);
        var candidate = Assert.Single(resolution.Candidates, c => c.Platform == "ytmusic");
        Assert.True(candidate.Accepted);
        Assert.Equal(1, handler.SearchCalls);

        // A YouTube origin keeps its exact source video and never issues a search.
        var youtubeHandler = new YouTubeRowHandler(title: "Paranoid Android");
        var youtubeResolution = await CentralResolver(youtubeHandler).ResolveAsync(new TrackIdentityResolutionRequest(
            SourcePlatform: "ytmusic",
            SourceUrl: "https://music.youtube.com/watch?v=srcvdeo1234",
            Title: "Paranoid Android",
            Artist: "Radiohead",
            Album: "OK Computer",
            Isrc: null,
            DurationMs: 383_000,
            TargetPlatforms: ["ytmusic"]), CancellationToken.None);

        Assert.Equal("srcvdeo1234", youtubeResolution.YouTubeMusicId);
        // The hydration used the queue-metadata endpoint; the outbound search never ran.
        Assert.Equal(0, youtubeHandler.SearchCalls);
    }

    /// <summary>
    /// A completed YouTube search with no validated match is a clean empty answer for the
    /// step; an operational failure records its classified cause and never claims absence;
    /// a missing client is a failed optional route that cannot fail the matrix.
    /// </summary>
    [Fact]
    public async Task MatrixYouTubeTarget_DistinguishesEmptyFailureAndMissingClient()
    {
        // Completed search, wrong recording: clean empty.
        var empty = await CentralResolver(new YouTubeRowHandler(title: "Karma Police")).ResolveAsync(
            Request(targetPlatforms: ["ytmusic"]), CancellationToken.None);
        Assert.Null(empty.YouTubeMusicId);
        var emptyCandidate = Assert.Single(empty.Candidates, c => c.Platform == "ytmusic");
        Assert.False(emptyCandidate.Accepted);
        Assert.Equal("no-validated-match", emptyCandidate.Reason);
        Assert.Null(emptyCandidate.FailureClass);

        // Transport failure: operational, classified, never empty and never absence.
        var failed = await CentralResolver(new YouTubeRowHandler(title: "Paranoid Android", status: System.Net.HttpStatusCode.InternalServerError))
            .ResolveAsync(Request(targetPlatforms: ["ytmusic"]), CancellationToken.None);
        Assert.Null(failed.YouTubeMusicId);
        var failedCandidate = Assert.Single(failed.Candidates, c => c.Platform == "ytmusic");
        Assert.False(failedCandidate.Accepted);
        Assert.NotNull(failedCandidate.FailureClass);
        Assert.NotEqual("unavailable", failedCandidate.FailureClass, StringComparer.OrdinalIgnoreCase);

        // No client wired: failed optional route, and the matrix itself still succeeds.
        var noClient = await CentralResolver(null).ResolveAsync(Request(targetPlatforms: ["ytmusic"]), CancellationToken.None);
        var missingCandidate = Assert.Single(noClient.Candidates, c => c.Platform == "ytmusic");
        Assert.False(missingCandidate.Accepted);
        Assert.Equal("youtube-client-unavailable", missingCandidate.Reason);
    }

    private static TrackIdentityResolutionRequest Request(
        string? sourcePlatform = "deezer",
        string? sourceUrl = "https://www.deezer.com/track/4249878541",
        string? title = "Paranoid Android",
        string? artist = "Radiohead",
        string? album = "OK Computer",
        int? durationMs = 383_000,
        string[]? targetPlatforms = null)
        => new(
            SourcePlatform: sourcePlatform,
            SourceUrl: sourceUrl,
            Title: title,
            Artist: artist,
            Album: album,
            Isrc: null,
            DurationMs: durationMs,
            TargetPlatforms: targetPlatforms ?? ["ytmusic"]);

    private static DeezSpoTag.Web.Services.TrackIdentityResolver CentralResolver(YouTubeRowHandler? handler)
        => new(
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null,
            NullLogger<DeezSpoTag.Web.Services.TrackIdentityResolver>.Instance,
            handler is null ? null : new DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient(
                new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }));

    private sealed class YouTubeRowHandler(string title, System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK) : System.Net.Http.HttpMessageHandler
    {
        public int Calls { get; private set; }
        public int SearchCalls { get; private set; }

        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (request.RequestUri!.AbsolutePath.Contains("/search", StringComparison.Ordinal))
            {
                SearchCalls++;
            }
            else
            {
                // The get_queue metadata response for a YouTube-origin hydration.
                var metadataBody = QueueMetadataBody();
                return Task.FromResult(new System.Net.Http.HttpResponseMessage(status)
                {
                    Content = new System.Net.Http.StringContent(
                        System.Text.Json.JsonSerializer.Serialize(metadataBody), System.Text.Encoding.UTF8, "application/json")
                });
            }
            var body = new Dictionary<string, object?>
            {
                ["responseContext"] = new Dictionary<string, object?>(),
                ["contents"] = new Dictionary<string, object?>
                {
                    ["tabbedSearchResultsRenderer"] = new Dictionary<string, object?>
                    {
                        ["tabs"] = new object[]
                        {
                            new Dictionary<string, object?>
                            {
                                ["tabRenderer"] = new Dictionary<string, object?>
                                {
                                    ["content"] = new Dictionary<string, object?>
                                    {
                                        ["sectionListRenderer"] = new Dictionary<string, object?>
                                        {
                                            ["contents"] = new object[]
                                            {
                                                new Dictionary<string, object?>
                                                {
                                                    ["musicShelfRenderer"] = new Dictionary<string, object?>
                                                    {
                                                        ["contents"] = new object[]
                                                        {
                                                            Row(title)
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            };
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(status)
            {
                Content = new System.Net.Http.StringContent(
                    System.Text.Json.JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json")
            });
        }

        private static Dictionary<string, object?> Row(string title)
            => new()
            {
                ["musicResponsiveListItemRenderer"] = new Dictionary<string, object?>
                {
                    ["flexColumns"] = new object[]
                    {
                        Column(new object?[] { new Dictionary<string, object?> { ["text"] = title } }),
                        Column(new object?[]
                        {
                            LinkedRun("Radiohead", "UCgw8vQvV"),
                            new Dictionary<string, object?> { ["text"] = " \u2022 " },
                            LinkedRun("OK Computer", "MPREbYykK")
                        }),
                        Column(new object?[] { new Dictionary<string, object?> { ["text"] = "6:23" } })
                    },
                    ["playlistItemData"] = new Dictionary<string, object?>
                    {
                        ["videoId"] = "abc123XYZ"
                    }
                }
            };

        private static Dictionary<string, object?> Column(object?[] runs)
            => new()
            {
                ["musicResponsiveListItemFlexColumnRenderer"] = new Dictionary<string, object?>
                {
                    ["text"] = new Dictionary<string, object?> { ["runs"] = runs }
                }
            };

        private static Dictionary<string, object?> LinkedRun(string text, string browseId)
            => new()
            {
                ["text"] = text,
                ["navigationEndpoint"] = new Dictionary<string, object?>
                {
                    ["browseEndpoint"] = new Dictionary<string, object?> { ["browseId"] = browseId }
                }
            };

        private static Dictionary<string, object?> QueueMetadataBody()
            => new()
            {
                ["queue"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["playlistPanelVideoRenderer"] = new Dictionary<string, object?>
                        {
                            ["videoId"] = "srcvdeo1234",
                            ["title"] = new Dictionary<string, object?>
                            {
                                ["runs"] = new object[] { new Dictionary<string, object?> { ["text"] = "Paranoid Android" } }
                            },
                            ["longBylineText"] = new Dictionary<string, object?>
                            {
                                ["runs"] = new object[]
                                {
                                    LinkedRun("Radiohead", "UCgw8vQvV"),
                                    new Dictionary<string, object?> { ["text"] = " \u2022 " },
                                    LinkedRun("OK Computer", "MPREbYykK"),
                                    new Dictionary<string, object?> { ["text"] = " \u2022 " },
                                    LinkedRun("6:23", "")
                                }
                            },
                            ["lengthText"] = new Dictionary<string, object?>
                            {
                                ["runs"] = new object[] { new Dictionary<string, object?> { ["text"] = "6:23" } }
                            }
                        }
                    }
                }
            };
    }

    [Fact]
    public void SuppliedResolverConversion_UsesCreditsQueryAndDiceSelectionBeforeValidation()
    {
        var query = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.BuildConversionQuery("Song!", "Provided to YouTube by Label\n\nSong · Artist\n\nAlbum\n\n℗ Label");
        Assert.Equal("Song Artist Album", query);
        query = "Song Artist";
        Assert.Equal(1, DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.ConversionScore("Song", "Artist", query));
        Assert.Equal(2d / 3, DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.ConversionScore("abcd", null, "abce"), 10);
        Assert.Equal(0, DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.ConversionScore("XX", null, "YY"));
        var candidates = new[] { new ConversionLink("Song", "Other", "wrong"), new ConversionLink("Song", "Artist", "correct") };
        var selected = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.ConvertCandidate(candidates, query, item => item.Title, item => item.Artist, item => item.Id);
        Assert.Equal("correct", selected?.Id);
        Assert.Null(DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.ConvertCandidate(new[] { candidates[1], candidates[1] with { Id = "ambiguous" } }, query, item => item.Title, item => item.Artist, item => item.Id));
    }

    [Theory]
    [InlineData(true, "Mbebe (Live)")]
    [InlineData(false, "Artist - Mbebe (Official Music Video)")]
    public void VerifiedCatalogMetadata_ReplacesYouTubePresentationOnly(bool youtube, string expectedTitle)
    {
        var type = typeof(DeezSpoTag.Web.Services.TrackIdentityResolver).GetNestedType("IdentityState", System.Reflection.BindingFlags.NonPublic)!;
        var state = System.Activator.CreateInstance(type, true)!;
        type.GetProperty("IsYouTubeSource")!.SetValue(state, youtube);
        type.GetProperty("Title")!.SetValue(state, "Artist - Mbebe (Official Music Video)");
        type.GetProperty("Artist")!.SetValue(state, "Artist");
        type.GetProperty("DurationMs")!.SetValue(state, 167000);
        var matched = System.Activator.CreateInstance(type, true)!;
        type.GetProperty("IsYouTubeSource")!.SetValue(matched, youtube);
        type.GetMethod("SetMatchedMetadata")!.Invoke(matched, ["Mbebe (Live)", "Artist", "Mbebe", "VV0002604900", 166737]);
        type.GetMethod("MergeMissingFrom")!.Invoke(state, [matched]);
        Assert.Equal("Artist - Mbebe (Official Music Video)", type.GetProperty("Title")!.GetValue(state));
        var result = (DeezSpoTag.Services.Download.Identity.TrackIdentityResolution)type.GetMethod("ToResolution")!.Invoke(state, [new[] { new DeezSpoTag.Services.Download.Identity.PlatformIdentityCandidate("qobuz", "123", "https://play.qobuz.com/track/123", "verified", true) }])!;
        Assert.Equal(expectedTitle, result.Title);
        var intent = new DeezSpoTag.Services.Download.Shared.Models.DownloadIntent
        {
            SourceUrl = youtube ? "https://music.youtube.com/watch?v=dQw4w9WgXcQ" : "https://www.deezer.com/track/123",
            Title = "Artist - Mbebe (Official Music Video)", Artist = "Artist"
        };
        typeof(DeezSpoTag.Web.Services.DownloadIntentService).GetMethod("ApplyResolvedIdentity", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, [intent, result]);
        Assert.Equal(expectedTitle, intent.Title);
        if (youtube) { Assert.Equal("Mbebe", result.Album); Assert.Equal(166737, result.DurationMs); Assert.Equal("VV0002604900", result.Isrc); }
    }

    [Fact]
    public void UnmatchedYouTubeRefresh_DoesNotOverwriteVerifiedDownloadMetadata()
    {
        var intent = new DeezSpoTag.Services.Download.Shared.Models.DownloadIntent { SourceUrl = "https://music.youtube.com/watch?v=dQw4w9WgXcQ", Title = "Mbebe", Artist = "Artist", Album = "Mbebe", DurationMs = 166737 };
        var type = typeof(DeezSpoTag.Web.Services.TrackIdentityResolver).GetNestedType("IdentityState", System.Reflection.BindingFlags.NonPublic)!;
        var state = System.Activator.CreateInstance(type, true)!;
        type.GetProperty("Title")!.SetValue(state, "Artist - Mbebe (Official Music Video)");
        type.GetProperty("DurationMs")!.SetValue(state, 167000);
        var result = type.GetMethod("ToResolution")!.Invoke(state, [System.Array.Empty<DeezSpoTag.Services.Download.Identity.PlatformIdentityCandidate>()]);
        typeof(DeezSpoTag.Web.Services.DownloadIntentService).GetMethod("ApplyResolvedIdentity", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, [intent, result]);
        Assert.Equal("Mbebe", intent.Title); Assert.Equal("Mbebe", intent.Album); Assert.Equal(166737, intent.DurationMs);
    }

    private sealed record ConversionLink(string Title, string Artist, string Id);

    [Fact]
    public async System.Threading.Tasks.Task YouTubeDownloadIdentity_HydratesProviderMetadataAndClearsForeignBrowserIds()
    {
        using var http = new System.Net.Http.HttpClient(new MetadataHandler());
        var resolver = new DeezSpoTag.Web.Services.TrackIdentityResolver(null!, null!, null!, null!, null!, null!, null!, null!, null,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeezSpoTag.Web.Services.TrackIdentityResolver>.Instance,
            new DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient(http));
        var result = await resolver.ResolveAsync(new DeezSpoTag.Services.Download.Identity.TrackIdentityResolutionRequest(
            "ytmusic", "https://music.youtube.com/watch?v=dQw4w9WgXcQ", "Forged title", "Forged artist", "Forged album", "USABC1234567", 1000,
            SpotifyId: "dQw4w9WgXcQ", DeezerId: "123", QobuzId: "456", TargetPlatforms: ["none"]), System.Threading.CancellationToken.None);
        Assert.Equal("Song", result.Title);
        Assert.Equal("Artist", result.Artist);
        Assert.Equal(180000, result.DurationMs);
        Assert.Null(result.SpotifyId); Assert.Null(result.DeezerId); Assert.Null(result.QobuzId); Assert.Null(result.Isrc);
    }

    [Fact]
    public async System.Threading.Tasks.Task YouTubeMetadata_UsesExactQueueCreditsWhenDescriptionHasNone()
    {
        using var http = new System.Net.Http.HttpClient(new MetadataHandler(true));
        var client = new DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient(http);
        var track = await client.GetSongMetadataAsync("dQw4w9WgXcQ", System.Threading.CancellationToken.None);
        Assert.Equal("Artist", track.Artist);
        Assert.Equal(180, track.DurationSeconds);
        Assert.Contains("Artist", track.ConversionQuery);
    }

    [Fact]
    public async System.Threading.Tasks.Task YouTubeMetadata_RejectsQueueDurationMismatch()
    {
        using var http = new System.Net.Http.HttpClient(new MetadataHandler(true, "4:00"));
        var client = new DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient(http);
        await Assert.ThrowsAsync<System.InvalidOperationException>(() => client.GetSongMetadataAsync("dQw4w9WgXcQ", System.Threading.CancellationToken.None));
    }

    [Fact]
    public async System.Threading.Tasks.Task YouTubeMetadata_MissingPlayerDetailsUsesExactQueueRecording()
    {
        using var http = new System.Net.Http.HttpClient(new MetadataHandler(missingDetails: true));
        var track = await new DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient(http)
            .GetSongMetadataAsync("dQw4w9WgXcQ", System.Threading.CancellationToken.None);
        Assert.Equal("dQw4w9WgXcQ", track.VideoId);
        Assert.Equal("Song", track.Title);
        Assert.Equal("Artist", track.Artist);
        Assert.Equal(180, track.DurationSeconds);
        Assert.Contains("Artist", track.ConversionQuery);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async System.Threading.Tasks.Task YouTubeMetadata_RejectsMismatchedRecording(bool missingDetails)
    {
        using var http = new System.Net.Http.HttpClient(new MetadataHandler(missingDetails: missingDetails, wrongId: true));
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() =>
            new DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient(http)
                .GetSongMetadataAsync("dQw4w9WgXcQ", System.Threading.CancellationToken.None));
    }

    [Fact]
    public async System.Threading.Tasks.Task YouTubeMetadata_ProductionCreditsCannotOverrideQueueRecording()
    {
        using var http = new System.Net.Http.HttpClient(new MetadataHandler(productionCredits: true));
        var track = await new DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient(http)
            .GetSongMetadataAsync("dQw4w9WgXcQ", System.Threading.CancellationToken.None);
        Assert.Equal("Song", track.Title);
        Assert.Equal("Artist", track.Artist);
        Assert.DoesNotContain("Screenwriter", track.ConversionQuery);
        Assert.DoesNotContain("Official Music Video", track.ConversionQuery);
    }

    private sealed class MetadataHandler(bool missingCredits = false, string queueDuration = "3:00", bool missingDetails = false, bool wrongId = false, bool productionCredits = false) : System.Net.Http.HttpMessageHandler
    {
        protected override async System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/get_queue"))
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent("""
                {"queueDatas":[{"content":{"playlistPanelVideoRenderer":{"videoId":"dQw4w9WgXcQ","title":{"runs":[{"text":"Song"}]},"longBylineText":{"runs":[{"text":"Artist","navigationEndpoint":{"browseEndpoint":{"browseId":"UCartist"}}},{"text":" • "},{"text":"2M views"},{"text":" • "},{"text":"2K likes"}]},"lengthText":{"runs":[{"text":"3:00"}]}}}}]}
                """.Replace("3:00", queueDuration).Replace("dQw4w9WgXcQ", wrongId ? "abcdefghijk" : "dQw4w9WgXcQ")) };
            if (missingDetails) return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent("{}") };
            if (wrongId) return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent("{\"videoDetails\":{\"videoId\":\"abcdefghijk\"}}") };
            if (productionCredits)
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent("""
                {"videoDetails":{"videoId":"dQw4w9WgXcQ","title":"Artist - Song (Official Music Video)","lengthSeconds":"180","shortDescription":"Production · Screenwriter\nDirector: Someone"}}
                """) };
            if (missingCredits)
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent("""
                {"videoDetails":{"videoId":"dQw4w9WgXcQ","title":"Song","author":"Unrelated uploader","lengthSeconds":"180","shortDescription":"Official music video"}}
                """) };
            if (request.RequestUri!.AbsolutePath.EndsWith("/player"))
            {
                using var body = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Assert.Equal("WEB", body.RootElement.GetProperty("context").GetProperty("client").GetProperty("clientName").GetString());
            }
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(request.RequestUri!.AbsolutePath.EndsWith("/search") ? """
            {"contents":{"sectionListRenderer":{"contents":[{"musicCardShelfRenderer":{"title":{"runs":[{"text":"Song"}]},"navigationEndpoint":{"watchEndpoint":{"videoId":"dQw4w9WgXcQ"}},"subtitle":{"runs":[{"text":"Artist","navigationEndpoint":{"browseEndpoint":{"browseId":"UCartist"}}},{"text":" • "},{"text":"Album","navigationEndpoint":{"browseEndpoint":{"browseId":"MPREalbum"}}},{"text":" • "},{"text":"3:00"}]}}}]}}}
            """ : """
            {"videoDetails":{"videoId":"dQw4w9WgXcQ","title":"Song","author":"Unrelated uploader","lengthSeconds":"180","shortDescription":"Provided to YouTube by Label\n\nSong · Artist\n\n℗ Label"}}
            """) };
        }
    }

    [Theory]
    [InlineData("https://music.youtube.com/watch?v=dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://music.youtube.com.evil.test/watch?v=dQw4w9WgXcQ", null)]
    [InlineData("https://music.youtube.com/watch?v=dQw4w9WgXcQ&v=xxxxxxxxxxx", null)]
    [InlineData("https://music.youtube.com/watch?v=123", null)]
    public void YouTubeIdentity_RequiresExactProviderVideoUrl(string url, string? expected)
        => Assert.Equal(expected, DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.GetVideoId(url));

    [Theory]
    [InlineData("/library/Music/Karun/01 - 01 - 01 - SLIDE.flac", true)]
    [InlineData("01 - 01 - Dai Dai.flac", true)]
    [InlineData("00 - 01 - Ahere.m4a", true)]
    [InlineData("/library/Music/Karun/Catch A Vibe/01 - Catch A Vibe.flac", false)]
    [InlineData("Kiss Me.flac", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void RepeatedNumericFilenamePrefix_MatchesCorruptLibraryNames(string? path, bool expected)
    {
        Assert.Equal(expected, TrackIdentityTrust.HasRepeatedNumericFilenamePrefix(path));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData(" ", true)]
    [InlineData("unknown", true)]
    [InlineData("Unknown Artist", true)]
    [InlineData("untitled", true)]
    [InlineData("track", true)]
    [InlineData("audio", true)]
    [InlineData("official audio", true)]
    [InlineData("a", true)]
    [InlineData("SLIDE", false)]
    [InlineData("Karun", false)]
    public void WeakMetadata_CoversLibraryAndRunnerTokens(string? value, bool expected)
    {
        Assert.Equal(expected, TrackIdentityTrust.IsWeakMetadataValue(value));
    }

    [Fact]
    public void UntrustedIdentity_WhenPrefixOrWeakTags()
    {
        Assert.True(TrackIdentityTrust.IsUntrustedIdentity(
            "SLIDE",
            "Karun",
            "/library/Music/01 - 01 - 01 - SLIDE.flac"));
        Assert.True(TrackIdentityTrust.IsUntrustedIdentity("unknown", "Karun", "song.flac"));
        Assert.True(TrackIdentityTrust.IsUntrustedIdentity("SLIDE", null, "song.flac"));
        Assert.False(TrackIdentityTrust.IsUntrustedIdentity("SLIDE", "Karun", "/library/Music/Karun/SLIDE.flac"));
    }


    // ===== Task 4 — bounded ISRC-assisted completion for non-YouTube origins =====

    private const string AmazonIsrc = "USABC1234567";

    private const string QobuzIsrc = "USAAA1234567";

    private const string TidalTrackId = "12345678";

    private static readonly string AmazonSearchJson = """{"items":[{"iconButton":{"observer":{"storageKey":"B00123456789:B011234567890"}},"primaryText":{"title":"Song Title"},"secondaryText1":"Artist Name","isrc":"USABC1234567"}]}""";

    private static readonly string AmazonSessionJson = """{"sessionId":"fixture-session","deviceId":"fixture-device","csrf":"fixture-csrf"}""";

    private static readonly string EmptyCatalogJson = """{"data":[],"meta":{"total":0}}""";

    private static TrackIdentityResolutionRequest NonYouTubeRequest(
        string? isrc = null,
        string[]? targets = null,
        string? deezerId = null)
        => new(
            SourcePlatform: "deezer",
            SourceUrl: "https://www.deezer.com/track/4249878541",
            Title: "Song Title",
            Artist: "Artist Name",
            Album: null,
            Isrc: isrc,
            DurationMs: null,
            TargetPlatforms: targets ?? ["tidal", "amazon"],
            DeezerId: deezerId);

    private static DeezSpoTag.Core.Models.Qobuz.QobuzTrack QobuzTrack(string? isrc)
        => new()
        {
            Id = 74444082,
            Title = "Song Title",
            ISRC = isrc ?? string.Empty,
            Duration = 180,
            Performer = new DeezSpoTag.Core.Models.Qobuz.QobuzArtist { Name = "Artist Name" },
            Album = new DeezSpoTag.Core.Models.Qobuz.QobuzAlbum { Title = "Song Title" }
        };

    /// <summary>
    /// Amazon accepted in pass one with the recording ISRC; Tidal was unresolved. The recovery
    /// pass queries Tidal once with the verified ISRC, and the accepted Amazon identity is not
    /// repeated or replaced during recovery.
    /// </summary>
    [Fact]
    public async Task NewVerifiedIsrcRetriesOnlyPreviouslyUnresolvedTargets()
    {
        var harness = new NonYouTubeIsrcHarness();

        var resolution = await harness.CreateResolver().ResolveAsync(NonYouTubeRequest(), CancellationToken.None);

        Assert.Equal(AmazonIsrc, resolution.Isrc);
        Assert.False(string.IsNullOrWhiteSpace(resolution.AmazonId));
        Assert.Equal(TidalTrackId, resolution.TidalId);
        Assert.Contains(resolution.Candidates, c => c.Platform == "tidal" && c.Accepted);
        // Exactly one retry, and it used the verified recording ISRC.
        Assert.Equal(new[] { (string?)AmazonIsrc }, harness.TidalIsrcArgs);
        // The accepted Amazon identity was already there; the recovery pass must not repeat it.
        Assert.Equal(1, harness.AmazonSearchCalls);
    }

    /// <summary>
    /// Two accepted first-pass results carry different ISRCs: the recovery pass starts only for
    /// a single non-conflicting identity, so no second pass begins at all.
    /// </summary>
    [Fact]
    public async Task ConflictingIsrcNeverStartsSecondPass()
    {
        var harness = new NonYouTubeIsrcHarness(qobuz: new FakeQobuzMetadataService(QobuzTrack(QobuzIsrc)));

        var resolution = await harness.CreateResolver().ResolveAsync(
            NonYouTubeRequest(targets: ["tidal", "amazon", "qobuz"]), CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(resolution.Isrc));
        Assert.False(string.IsNullOrWhiteSpace(resolution.AmazonId));
        // Amazon and Qobuz accepted with different recording ISRCs: a second pass may not start.
        Assert.Equal("74444082", resolution.QobuzId);
        Assert.Empty(harness.TidalIsrcArgs);
        Assert.Equal(1, harness.AmazonSearchCalls);
    }

    /// <summary>
    /// During the recovery pass the previously accepted Amazon identity stays the resolution
    /// identity; only the previously unresolved Tidal target is retried, once.
    /// </summary>
    [Fact]
    public async Task AcceptedIdsAreNotReplacedDuringRecovery()
    {
        var harness = new NonYouTubeIsrcHarness();

        var resolution = await harness.CreateResolver().ResolveAsync(NonYouTubeRequest(), CancellationToken.None);

        var amazonCandidate = Assert.Single(resolution.Candidates, c => c.Platform == "amazon");
        Assert.True(amazonCandidate.Accepted);
        Assert.False(string.IsNullOrWhiteSpace(resolution.AmazonId));
        Assert.Equal(AmazonIsrc, resolution.Isrc);
        Assert.Equal(TidalTrackId, resolution.TidalId);
        Assert.Equal(new[] { (string?)AmazonIsrc }, harness.TidalIsrcArgs);
        Assert.Equal(1, harness.AmazonSearchCalls);
    }

    /// <summary>
    /// With no established new ISRC there is no recovery at all: the catalogs are queried once,
    /// nothing loops, and the unresolved Tidal target keeps its normal unresolved evidence.
    /// </summary>
    [Fact]
    public async Task RepeatedEmptyOrFailureCannotLoop()
    {
        var harness = new NonYouTubeIsrcHarness(failTidalIsrcLookup: true);

        var resolution = await harness.CreateResolver().ResolveAsync(NonYouTubeRequest(), CancellationToken.None);

        Assert.Null(resolution.TidalId);
        Assert.False(string.IsNullOrWhiteSpace(resolution.AmazonId));
        // One retry against the verified ISRC; nothing more.
        Assert.Equal(new[] { (string?)AmazonIsrc }, harness.TidalIsrcArgs);
        Assert.Equal(1, harness.AmazonSearchCalls);
    }

    /// <summary>
    /// When the recovery pass's retry also fails, the unresolved state is retained as the
    /// normal unresolved/failure evidence and never upgraded to an "unavailable" absence, while
    /// the accepted Amazon identity and the established ISRC survive.
    /// </summary>
    [Fact]
    public async Task MatrixFailureRetainsStatusAndDoesNotBecomeUnavailable()
    {
        var harness = new NonYouTubeIsrcHarness(failTidalIsrcLookup: true);

        var resolution = await harness.CreateResolver().ResolveAsync(NonYouTubeRequest(), CancellationToken.None);

        Assert.Null(resolution.TidalId);
        Assert.Contains(resolution.Candidates, c => c.Platform == "tidal" && !c.Accepted);
        Assert.False(string.IsNullOrWhiteSpace(resolution.AmazonId));
        Assert.Equal(AmazonIsrc, resolution.Isrc);
    }

    /// <summary>
    /// An ISRC already present on the request came from the caller (a browser), so the recovery
    /// pass cannot run on it: the catalog query happens once with the caller ISRC and ends.
    /// </summary>
    [Fact]
    public async Task YouTubeBrowserIsrcCannotTriggerSecondPass()
    {
        var harness = new NonYouTubeIsrcHarness(failTidalIsrcLookup: true);

        var resolution = await harness.CreateResolver().ResolveAsync(
            NonYouTubeRequest(isrc: AmazonIsrc), CancellationToken.None);

        Assert.Equal(AmazonIsrc, resolution.Isrc);
        Assert.Null(resolution.TidalId);
        // Pass one queried Tidal once with the caller ISRC; no second pass followed.
        Assert.Equal(new[] { (string?)AmazonIsrc }, harness.TidalIsrcArgs);
        Assert.Equal(1, harness.AmazonSearchCalls);
    }

    /// <summary>
    /// An ISRC that the Deezer hydration put into the shared state before the pass is not
    /// proof of recovery: the Amazon pass may be accepted, but the established ISRC predates
    /// the pass, so no second pass starts for Tidal.
    /// </summary>
    [Fact]
    public async Task RejectedCandidateIsrcCannotTriggerSecondPass()
    {
        var harness = new NonYouTubeIsrcHarness(failTidalIsrcLookup: true);
        var session = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance, () => null, () => new DeezerRecoveryHandler());
        var loggedInProperty = typeof(DeezerSessionManager).GetProperty(nameof(DeezerSessionManager.LoggedIn));
        Assert.NotNull(loggedInProperty);
        loggedInProperty.SetValue(session, true);
        var dezzerClient = new DeezerClient(NullLogger<DeezerClient>.Instance, session);
        var auth = new AuthenticatedDeezerService(NullLogger<AuthenticatedDeezerService>.Instance, dezzerClient, new StubLoginStorage());
        var resolver = new TrackIdentityResolver(
            null!, null!, harness.TidalService, harness.QobuzResolver, harness.AmazonService,
            null!, auth, dezzerClient, null, NullLogger<TrackIdentityResolver>.Instance);

        var resolution = await resolver.ResolveAsync(NonYouTubeRequest(deezerId: "4249878541"), CancellationToken.None);

        // Hydration established the ISRC before the pass; the Amazon identity is accepted but
        // neither that predating ISRC nor the rejected Deezer attempt starts a recovery pass,
        // so Tidal is queried with the hydrated ISRC once and no second pass follows.
        Assert.Equal(AmazonIsrc, resolution.Isrc);
        Assert.Equal("2", resolution.DeezerAlbumId);
        Assert.Equal("Album", resolution.DeezerAlbumTitle);
        Assert.False(string.IsNullOrWhiteSpace(resolution.AmazonId));
        Assert.Null(resolution.TidalId);
        Assert.Equal(new[] { (string?)AmazonIsrc }, harness.TidalIsrcArgs);
        Assert.Equal(1, harness.AmazonSearchCalls);
    }

    /// <summary>
    /// Positive provenance control: an ISRC established by an accepted first-pass result (the
    /// Qobuz match) triggers exactly one second pass that queries Tidal with that ISRC.
    /// </summary>
    [Theory]
    [InlineData("https://www.deezer.com/track/1263531492")]
    [InlineData(null)]
    public async Task MatrixAttemptsEveryEnabledPlatformFromTheAvailableSeed(string? seedUrl)
    {
        // A queue item can carry a Deezer id/URL while the page was Qobuz. The saved id is a
        // seed, not a reason to stop resolving the other enabled platforms - and with no seed
        // at all the enabled targets must still be attempted.
        var harness = new NonYouTubeIsrcHarness(new FakeQobuzMetadataService(null));
        var session = new DeezerSessionManager(
            NullLogger<DeezerSessionManager>.Instance, () => null, () => new DeezerRecoveryHandler());
        var deezerClient = new DeezerClient(NullLogger<DeezerClient>.Instance, session);
        var auth = new AuthenticatedDeezerService(
            NullLogger<AuthenticatedDeezerService>.Instance, deezerClient, new StubLoginStorage());
        var resolver = new TrackIdentityResolver(
            null!, null!, harness.TidalService, harness.QobuzResolver, harness.AmazonService,
            null!, auth, deezerClient, null, NullLogger<TrackIdentityResolver>.Instance);
        var request = new TrackIdentityResolutionRequest(
            "deezer", seedUrl,
            "Lady of Neptune", "Tory Lanez", null, "CA5KR2138596", 180000,
            TargetPlatforms: ["deezer", "qobuz", "tidal", "amazon"]);

        await resolver.ResolveAsync(request, CancellationToken.None);

        Assert.NotEmpty(harness.TidalIsrcArgs);
        Assert.True(harness.AmazonSearchCalls > 0, "Amazon Music was never attempted from the Deezer seed.");
        Assert.True(harness.QobuzResolveCalls > 0, "Qobuz was never attempted from the Deezer seed.");
    }

    [Fact]
    public void SavedSpotifyIdentityIsUsedWhenSourceUrlBelongsToAnotherProvider()
    {
        // Anajua/Mutt/Fatuma arrive from Shazam/Deezer/Amazon but carry a saved Spotify ID.
        // The source URL must not shadow that ID, otherwise duration hydration never starts.
        var url = DeezSpoTag.Web.Services.TrackIdentityResolver.ResolveSpotifyHydrationUrl(
            "https://www.shazam.com/track/905530642/anajua", null, "02l3E6vsuk8yrygygbep4g");

        Assert.Equal("https://open.spotify.com/track/02l3E6vsuk8yrygygbep4g", url);
    }

    [Fact]
    public void SpotifySourceUrlIsStillPreferredForSpotifyOrigins()
    {
        const string source = "https://open.spotify.com/track/7puSVBxqYL4iHE3s6Xu7dx";
        Assert.Equal(source, DeezSpoTag.Web.Services.TrackIdentityResolver.ResolveSpotifyHydrationUrl(
            source, null, "7puSVBxqYL4iHE3s6Xu7dx"));
    }

    [Fact]
    public void ValidatedAppleDurationIsRecoveredFromASavedAppleId()
    {
        using var doc = JsonDocument.Parse("""
            {"data":{"id":"386702322","attributes":{
              "name":"Come Over","artistName":"Lutan Fyah","isrc":"US4R31007646","durationInMillis":191797}}}
            """);
        var duration = DeezSpoTag.Web.Services.TrackIdentityResolver.ReadValidatedAppleDuration(
            doc.RootElement, "US4R31007646", "Come Over", "Lutan Fyah", null);
        Assert.Equal(191797, duration);
    }

    [Fact]
    public void ConflictingAppleRecordingOrPreviewDurationIsRejected()
    {
        using var conflicting = JsonDocument.Parse("""
            {"data":{"id":"386702322","attributes":{
              "name":"Come Over","artistName":"Lutan Fyah","isrc":"USXXXXXXXXXX","durationInMillis":191797}}}
            """);
        Assert.Null(DeezSpoTag.Web.Services.TrackIdentityResolver.ReadValidatedAppleDuration(
            conflicting.RootElement, "US4R31007646", "Come Over", "Lutan Fyah", null));

        using var preview = JsonDocument.Parse("""
            {"data":{"id":"386702322","attributes":{
              "name":"Come Over","artistName":"Lutan Fyah","isrc":"US4R31007646","durationInMillis":30000}}}
            """);
        Assert.Null(DeezSpoTag.Web.Services.TrackIdentityResolver.ReadValidatedAppleDuration(
            preview.RootElement, "US4R31007646", "Come Over", "Lutan Fyah", null));
    }

    [Fact]
    public void DeezerFactsAreHydratedWhenDurationIsMissingDespiteExistingIsrc()
    {
        Assert.True(DeezSpoTag.Web.Services.TrackIdentityResolver.ShouldHydrateDeezerFacts(
            "26428111", "US4R31007646", "Come Over", "Lutan Fyah", "Major & Minor Riddim", null));
        Assert.False(DeezSpoTag.Web.Services.TrackIdentityResolver.ShouldHydrateDeezerFacts(
            "26428111", "US4R31007646", "Come Over", "Lutan Fyah", "Major & Minor Riddim", 191797));
        Assert.False(DeezSpoTag.Web.Services.TrackIdentityResolver.ShouldHydrateDeezerFacts(
            null, "US4R31007646", "Come Over", "Lutan Fyah", "Major & Minor Riddim", null));
    }

    [Fact]
    public async Task AcceptedFirstPassIsrcCanTriggerSecondPass()
    {
        var harness = new NonYouTubeIsrcHarness(qobuz: new FakeQobuzMetadataService(QobuzTrack(null)));

        var resolution = await harness.CreateResolver().ResolveAsync(
            NonYouTubeRequest(targets: ["tidal", "amazon", "qobuz"]), CancellationToken.None);

        // Amazon accepted in pass one with the recording ISRC; Qobuz accepted without one, so
        // the single established identity lets the pass start: Tidal is retried once with the
        // Amazon ISRC.
        Assert.Equal("74444082", resolution.QobuzId);
        Assert.True(Assert.Single(resolution.Candidates, c => c.Platform == "qobuz").Accepted);
        Assert.Equal(new[] { (string?)AmazonIsrc }, harness.TidalIsrcArgs);
        Assert.Equal(TidalTrackId, resolution.TidalId);
        Assert.Equal(1, harness.AmazonSearchCalls);
    }

    /// <summary>
    /// A failed lookup cannot lend its recording-specific coverage to another recording.
    /// </summary>
    [Fact]
    public async Task QobuzOperationalCooldownDoesNotSuppressAnotherRecording()
    {
        var harness = new NonYouTubeIsrcHarness(qobuz: new FakeQobuzMetadataService(
            null, failure: new HttpRequestException("403 Forbidden", null, System.Net.HttpStatusCode.Forbidden)));
        var resolver = harness.CreateResolver();
        var request = NonYouTubeRequest(isrc: AmazonIsrc, targets: ["qobuz"]);
        await resolver.ResolveAsync(request, CancellationToken.None);
        var firstCalls = harness.QobuzResolveCalls;

        var other = await resolver.ResolveAsync(request with
        {
            Isrc = QobuzIsrc, Title = "Another Recording"
        }, CancellationToken.None);

        Assert.True(harness.QobuzResolveCalls > firstCalls);
        var candidate = Assert.Single(other.Candidates, c => c.Platform == "qobuz");
        Assert.DoesNotContain(candidate.LookupEvidence!, route => route.DeferredBeforeRequest);
        Assert.Equal(EngineLookupStatus.Failed, candidate.LookupStatus);
    }

    [Theory]
    [InlineData(null, 180000, "recording-evidence-missing", false)]
    [InlineData(AmazonIsrc, null, "recording-evidence-missing", false)]
    [InlineData(null, null, "recording-evidence-missing", false)]
    [InlineData("invalid-isrc", 180000, "recording-evidence-missing", false)]
    [InlineData(AmazonIsrc, 180000, null, true)]
    public async Task AmazonYouTubeStrictVerificationPreservesEvidence(
        string? candidateIsrc, int? candidateDuration, string? reason, bool accepted)
    {
        // The native search card carries duration in its clock text, not a durationMs field.
        var json = AmazonSearchJson.Replace("\"isrc\":\"USABC1234567\"",
            "\"isrc\":" + JsonSerializer.Serialize(candidateIsrc)
            + (candidateDuration is null ? string.Empty : ",\"secondaryText3\":\"3:00\""));
        var harness = new NonYouTubeIsrcHarness(amazonSearchJson: json);
        var resolver = harness.CreateResolver();
        var stateType = typeof(TrackIdentityResolver).GetNestedType("IdentityState", BindingFlags.NonPublic)!;
        var state = stateType.GetMethod("FromRequest")!.Invoke(null,
            [NonYouTubeRequest(isrc: AmazonIsrc) with { SourcePlatform = "ytmusic", DurationMs = 180000 }])!;
        var candidates = new List<PlatformIdentityCandidate>();

        await (Task)typeof(TrackIdentityResolver).GetMethod("ResolveAmazonAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(resolver, [state, candidates, CancellationToken.None])!;

        var candidate = Assert.Single(candidates);
        Assert.Equal(accepted, candidate.Accepted);
        Assert.Equal(reason, candidate.Reason);
        Assert.Equal(accepted ? EngineLookupStatus.Resolved : EngineLookupStatus.Failed, candidate.LookupStatus);
        Assert.NotEmpty(candidate.LookupEvidence!);
        Assert.Contains(candidate.LookupEvidence!, route => route.RouteKey == "amazon:catalog-search"
            && route.Candidates?.Any(verdict => verdict.ProviderId == "B011234567") == true);
        if (!accepted)
        {
            Assert.Null(stateType.GetProperty("AmazonId")!.GetValue(state));
            Assert.Contains(candidate.LookupEvidence!.SelectMany(route => route.Candidates ?? []),
                verdict => verdict.ProviderId == "B011234567"
                    && verdict.Disposition == LookupCandidateDisposition.Unresolved);
            Assert.Equal(FallbackFailureClassifier.IdentityUnresolved, candidate.FailureClass);
        }
    }

    [Fact]
    public async Task QobuzRecordingCooldownEscalatesAndResetsAfterRecovery()
    {
        var provider = new FakeQobuzMetadataService(null,
            failure: new HttpRequestException("503 Unavailable"));
        var resolver = new NonYouTubeIsrcHarness(provider).CreateResolver();
        var request = NonYouTubeRequest(isrc: AmazonIsrc, targets: ["qobuz"]);
        void Expire()
        {
            var cache = (System.Collections.IDictionary)typeof(TrackIdentityResolver)
                .GetField("_qobuzOperationalFailures", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(resolver)!;
            var entry = Assert.Single(cache.Values.Cast<object>());
            entry.GetType().GetField("UntilUtc")!.SetValue(entry, DateTimeOffset.UtcNow.AddSeconds(-1));
        }
        async Task AssertDelay(int minutes)
        {
            var before = DateTimeOffset.UtcNow;
            var result = await resolver.ResolveAsync(request, CancellationToken.None);
            Assert.False(Assert.Single(result.Candidates).Accepted);
            var calls = provider.ResolveCalls;
            var replay = await resolver.ResolveAsync(request, CancellationToken.None);
            var retry = Assert.Single(replay.Candidates).LookupEvidence!
                .Where(route => route.DeferredBeforeRequest).Max(route => route.RetryAfterUtc);
            Assert.NotNull(retry);
            Assert.InRange(retry!.Value, before.AddMinutes(minutes), DateTimeOffset.UtcNow.AddMinutes(minutes));
            Assert.Equal(calls, provider.ResolveCalls);
        }

        await AssertDelay(15);
        Expire();
        await AssertDelay(60);
        Expire();
        await AssertDelay(240);
        Expire();
        provider.Track = QobuzTrack(AmazonIsrc);
        provider.LookupFailure = null;
        Assert.NotNull((await resolver.ResolveAsync(request, CancellationToken.None)).QobuzId);
        provider.Track = null;
        provider.LookupFailure = new HttpRequestException("503 Unavailable");
        await AssertDelay(15);
    }

    [Fact]
    public async Task AmazonYouTubeContradictoryRecordingRemainsRejectedWithNativeVerdict()
    {
        var json = AmazonSearchJson.Replace(AmazonIsrc, QobuzIsrc)
            .Replace("\"isrc\":", "\"secondaryText3\":\"3:00\",\"isrc\":");
        var resolver = new NonYouTubeIsrcHarness(amazonSearchJson: json).CreateResolver();
        var stateType = typeof(TrackIdentityResolver).GetNestedType("IdentityState", BindingFlags.NonPublic)!;
        var state = stateType.GetMethod("FromRequest")!.Invoke(null,
            [NonYouTubeRequest(isrc: AmazonIsrc) with { SourcePlatform = "ytmusic", DurationMs = 180000 }])!;
        var candidates = new List<PlatformIdentityCandidate>();
        await (Task)typeof(TrackIdentityResolver).GetMethod("ResolveAmazonAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(resolver, [state, candidates, CancellationToken.None])!;

        var candidate = Assert.Single(candidates);
        Assert.False(candidate.Accepted);
        Assert.Null(stateType.GetProperty("AmazonId")!.GetValue(state));
        Assert.Contains(candidate.LookupEvidence!.SelectMany(route => route.Candidates ?? []),
            verdict => verdict.ProviderId == "B011234567"
                && verdict.Disposition == LookupCandidateDisposition.DefinitivelyDifferent
                && verdict.Reason == "isrc_mismatch");
    }

    [Fact]
    public async Task QobuzDeadlineRetainsTypedTimeoutEvidenceOnInitialFailureAndReplay()
    {
        var harness = new NonYouTubeIsrcHarness(qobuz: new FakeQobuzMetadataService(
            null, failure: new OperationCanceledException("Fixture provider deadline")));
        var resolver = harness.CreateResolver();
        var request = NonYouTubeRequest(isrc: AmazonIsrc, targets: ["qobuz"]);
        var first = await resolver.ResolveAsync(request, CancellationToken.None);
        var second = await resolver.ResolveAsync(request, CancellationToken.None);
        foreach (var result in new[] { first, second })
        {
            var candidate = Assert.Single(result.Candidates, c => c.Platform == "qobuz");
            Assert.False(candidate.Accepted);
            Assert.Equal(EngineLookupStatus.Failed, candidate.LookupStatus);
            Assert.Equal(FallbackFailureClassifier.ProviderTimeout, candidate.FailureClass);
            Assert.Contains(candidate.LookupEvidence!, route =>
                route.FailureClass == FallbackFailureClassifier.ProviderTimeout && !route.Completed);
        }
        Assert.DoesNotContain(Assert.Single(first.Candidates).LookupEvidence!, route => route.DeferredBeforeRequest);
        Assert.Contains(Assert.Single(second.Candidates).LookupEvidence!, route => route.DeferredBeforeRequest);
    }

    /// <summary>
    /// Equivalent recording retries retain the operational safeguard, while other platforms
    /// still resolve normally.
    /// </summary>
    [Fact]
    public async Task QobuzOperationalFailureIsNotResearchedForTheNextFile()
    {
        var harness = new NonYouTubeIsrcHarness(qobuz: new FakeQobuzMetadataService(
            null,
            failure: new HttpRequestException("403 Forbidden", null, System.Net.HttpStatusCode.Forbidden)));
        var resolver = harness.CreateResolver();

        var first = await resolver.ResolveAsync(
            NonYouTubeRequest(isrc: AmazonIsrc, targets: ["tidal", "amazon", "qobuz"]), CancellationToken.None);
        var callsAfterFirst = harness.QobuzResolveCalls;

        var second = await resolver.ResolveAsync(
            NonYouTubeRequest(isrc: AmazonIsrc, targets: ["tidal", "amazon", "qobuz"]), CancellationToken.None);

        Assert.Null(first.QobuzId);
        Assert.Null(second.QobuzId);
        var secondQobuzCandidate = Assert.Single(second.Candidates, c => c.Platform == "qobuz");
        Assert.False(secondQobuzCandidate.Accepted);
        // The replay dispatched no Qobuz request: its evidence is a local deferral with a
        // future retry instant, so saved-plan attempts do not spend a fresh catalogue failure.
        Assert.Contains(secondQobuzCandidate.LookupEvidence!,
            route => route.DeferredBeforeRequest && route.RetryAfterUtc > DateTimeOffset.UtcNow);
        Assert.True(callsAfterFirst >= 1);
        Assert.Equal(callsAfterFirst, harness.QobuzResolveCalls);
    }

    private sealed class NonYouTubeIsrcHarness
    {
        private readonly TidalRecoveryHandler _tidalHandler;
        private readonly AmazonRecoveryHandler _amazonHandler;
        private readonly FakeQobuzMetadataService? _qobuz;

        public NonYouTubeIsrcHarness(
            FakeQobuzMetadataService? qobuz = null,
            bool failTidalIsrcLookup = false,
            System.Net.HttpStatusCode? tidalIsrcStatus = null,
            string? amazonSearchJson = null)
        {
            _amazonHandler = new AmazonRecoveryHandler(amazonSearchJson ?? AmazonSearchJson);
            _tidalHandler = new TidalRecoveryHandler(failTidalIsrcLookup, tidalIsrcStatus);
            _qobuz = qobuz;
            TidalService = new TidalDownloadService(
                NullLogger<TidalDownloadService>.Instance,
                new TidalApiProviderSource(new EmptyTidalProviderRegistry()),
                new UnauthenticatedTidalAccessTokenProvider(),
                new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance),
                new DeezSpoTag.Integrations.Tidal.TidalCatalogClient(
                    new DeezSpoTag.Integrations.TargetApiTransport(new HttpClient(_tidalHandler))
                    {
                        SkipPacing = true,
                        MaxAttempts = 1
                    },
                    _ => Task.FromResult<DeezSpoTag.Integrations.Tidal.TidalTargetCredentials?>(
                        new DeezSpoTag.Integrations.Tidal.TidalTargetCredentials("app-token", "US"))));
            AmazonService = new AmazonMusicMetadataService(
                new FakeHttpClientFactory(_amazonHandler),
                new PlatformAuthService(
                    new FakeWebHostEnvironment(), NullLogger<PlatformAuthService>.Instance, FakeDataProtectionProvider.Instance),
                NullLogger<AmazonMusicMetadataService>.Instance);
            QobuzResolver = new QobuzTrackResolver(qobuz ?? new FakeQobuzMetadataService(null), Microsoft.Extensions.Options.Options.Create(
                new QobuzApiConfig { DefaultStore = "us-en", PreferredStores = new List<string> { "us-en" } }),
                NullLogger<QobuzTrackResolver>.Instance);
        }

        public TidalDownloadService TidalService { get; }

        public AmazonMusicMetadataService AmazonService { get; }

        public QobuzTrackResolver QobuzResolver { get; }

        public int AmazonSearchCalls => _amazonHandler.SearchCalls;

        public int TidalSearchCalls => _tidalHandler.SearchCalls;

        public IReadOnlyList<string?> TidalIsrcArgs => _tidalHandler.IsrcArgs;

        public int QobuzResolveCalls => _qobuz?.ResolveCalls ?? 0;

        public TrackIdentityResolver CreateResolver()
            => new(
                null!, null!, TidalService, QobuzResolver, AmazonService, null!, null!, null!, null,
                NullLogger<TrackIdentityResolver>.Instance);
    }

    private sealed class TidalRecoveryHandler(
        bool failIsrcLookup, System.Net.HttpStatusCode? isrcStatus = null) : HttpMessageHandler
    {
        public List<string?> IsrcArgs { get; } = [];

        public int SearchCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v2/tracks")
            {
                if (isrcStatus.HasValue)
                {
                    return Task.FromResult(new HttpResponseMessage(isrcStatus.Value)
                    {
                        Content = new StringContent("{}")
                    });
                }
                var match = System.Text.RegularExpressions.Regex.Match(request.RequestUri.Query ?? string.Empty, @"filter\[isrc\]=([^&]+)");
                IsrcArgs.Add(match.Success ? Uri.UnescapeDataString(match.Groups[1].Value) : null);
                return Task.FromResult(Json(failIsrcLookup ? EmptyCatalogJson : IsrcTrackJson));
            }
            if (path == "/v2/searchResults")
            {
                SearchCalls++;
                return Task.FromResult(Json(EmptyCatalogJson));
            }
            return Task.FromResult(Json(EmptyCatalogJson));
        }

        private const string IsrcTrackJson =
            "{\"data\":[{\"type\":\"tracks\",\"id\":\"12345678\",\"attributes\":{"
            + "\"title\":\"Song Title\",\"artist\":\"Artist Name\",\"isrc\":\"" + AmazonIsrc
            + "\",\"duration\":180}}],\"meta\":{\"total\":1}}";
    }

    private sealed class AmazonRecoveryHandler(
        string searchJson, System.Net.HttpStatusCode? searchStatus = null) : HttpMessageHandler
    {
        public int SearchCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/config.json")
            {
                return Task.FromResult(Json(AmazonSessionJson));
            }
            if (path == "/api/searchCatalogTracks")
            {
                SearchCalls++;
                return searchStatus.HasValue
                    ? Task.FromResult(new HttpResponseMessage(searchStatus.Value) { Content = new StringContent("{}") })
                    : Task.FromResult(Json(searchJson));
            }
            return Task.FromResult(Json("{}"));
        }
    }

    private sealed class FakeQobuzMetadataService(
        DeezSpoTag.Core.Models.Qobuz.QobuzTrack? track,
        IReadOnlyList<LookupRouteEvidence>? typedEvidence = null,
        Exception? failure = null) : IQobuzMetadataService
    {
        private DeezSpoTag.Core.Models.Qobuz.QobuzTrack? _track = track;

        public DeezSpoTag.Core.Models.Qobuz.QobuzTrack? Track
        {
            get => _track;
            set => _track = value;
        }

        public int ResolveCalls { get; private set; }
        public Exception? LookupFailure { get; set; } = failure;

        public Task<DeezSpoTag.Core.Models.Qobuz.QobuzTrack?> FindTrackByISRC(string isrc, CancellationToken ct)
        {
            ResolveCalls++;
            return Task.FromResult(Track);
        }

        public Task<CatalogLookupResult<DeezSpoTag.Core.Models.Qobuz.QobuzTrack>> FindTrackByIsrcLookupAsync(
            string isrc, CancellationToken ct)
        {
            ResolveCalls++;
            return LookupFailure is not null
                ? Task.FromException<CatalogLookupResult<DeezSpoTag.Core.Models.Qobuz.QobuzTrack>>(LookupFailure)
                : Task.FromResult(new CatalogLookupResult<DeezSpoTag.Core.Models.Qobuz.QobuzTrack>(
                    track, typedEvidence ?? Array.Empty<LookupRouteEvidence>()));
        }

        public Task<DeezSpoTag.Core.Models.Qobuz.QobuzAlbum?> FindAlbumByUPC(string upc, CancellationToken ct)
            => Task.FromResult<DeezSpoTag.Core.Models.Qobuz.QobuzAlbum?>(null);

        public Task<DeezSpoTag.Core.Models.Qobuz.QobuzArtist?> FindArtistByName(string name, CancellationToken ct)
            => Task.FromResult<DeezSpoTag.Core.Models.Qobuz.QobuzArtist?>(null);

        public Task<List<DeezSpoTag.Core.Models.Qobuz.QobuzTrack>> SearchTracks(string query, CancellationToken ct)
            => Task.FromResult(Track is null
                ? new List<DeezSpoTag.Core.Models.Qobuz.QobuzTrack>()
                : new List<DeezSpoTag.Core.Models.Qobuz.QobuzTrack> { Track });

        public Task<List<DeezSpoTag.Core.Models.Qobuz.QobuzTrack>> SearchAlbumTracks(string query, CancellationToken ct)
            => Task.FromResult(new List<DeezSpoTag.Core.Models.Qobuz.QobuzTrack>());

        public Task<List<DeezSpoTag.Core.Models.Qobuz.QobuzTrack>> SearchTracksAutosuggest(string query, string? store, CancellationToken ct)
            => Task.FromResult(new List<DeezSpoTag.Core.Models.Qobuz.QobuzTrack>());

        public Task<List<DeezSpoTag.Core.Models.Qobuz.QobuzAlbum>> SearchAlbums(string query, CancellationToken ct)
            => Task.FromResult(new List<DeezSpoTag.Core.Models.Qobuz.QobuzAlbum>());

        public Task<List<DeezSpoTag.Core.Models.Qobuz.QobuzArtist>> SearchArtists(string query, CancellationToken ct)
            => Task.FromResult(new List<DeezSpoTag.Core.Models.Qobuz.QobuzArtist>());

        public Task<DeezSpoTag.Core.Models.Qobuz.QobuzArtist?> GetArtistDiscography(int artistId, string store, CancellationToken ct)
            => Task.FromResult<DeezSpoTag.Core.Models.Qobuz.QobuzArtist?>(null);

        public Task<List<DeezSpoTag.Core.Models.Qobuz.QobuzAlbum>> GetArtistAlbums(int artistId, string store, CancellationToken ct)
            => Task.FromResult(new List<DeezSpoTag.Core.Models.Qobuz.QobuzAlbum>());

        public Task<List<DeezSpoTag.Core.Models.Qobuz.QobuzTrack>> GetAlbumPageTracks(string albumUrl, CancellationToken ct)
            => Task.FromResult(new List<DeezSpoTag.Core.Models.Qobuz.QobuzTrack>());

        public Task<DeezSpoTag.Core.Models.Qobuz.QobuzTrack?> GetTrack(int trackId, CancellationToken ct)
            => Task.FromResult(Track);
    }

    private sealed class DeezerRecoveryHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(Json(DeezerTrackJson));

        private const string DeezerTrackJson =
            "{\"id\":\"4249878541\",\"title\":\"Song Title\",\"title_short\":\"Song Title\","
            + "\"isrc\":\"" + AmazonIsrc + "\",\"duration\":180,"
            + "\"link\":\"https://www.deezer.com/track/4249878541\","
            + "\"artist\":{\"id\":\"1\",\"name\":\"Artist Name\"},\"album\":{\"id\":\"2\",\"title\":\"Album\",\"cover_big\":\"https://e-cdns-images.dzcdn.net/images/cover/abc/250x250-000000-80-0-0.jpg\"}}";
    }

    private sealed class StubLoginStorage : ILoginStorageService
    {
        public Task<LoginData?> LoadLoginCredentialsAsync() => Task.FromResult<LoginData?>(null);

        public Task SaveLoginCredentialsAsync(LoginData loginData) => Task.CompletedTask;

        public Task ResetLoginCredentialsAsync() => Task.CompletedTask;

        public Task ForceFixCorruptedFileAsync() => Task.CompletedTask;
    }

    private static HttpResponseMessage Json(string body)
        => new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };

    private sealed class EmptyTidalProviderRegistry : ITidalPublicProviderRegistry
    {
        public IReadOnlyList<TidalPublicProvider> Providers { get; init; } = [];

        public Task<IReadOnlyList<TidalPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult(Providers);

        public Task<IReadOnlyList<TidalPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);

        public Task<TidalPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<TidalPublicProvider?>(null);

        public Task RecordSuccessAsync(string endpoint, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task RecordFailureAsync(string endpoint, string category, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task RecordFailureAsync(
            string endpoint, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class UnauthenticatedTidalAccessTokenProvider : ITidalAccessTokenProvider
    {
        public string SessionToken { get; set; } = "fixture";

        public Task<string> GetAccessTokenAsync(CancellationToken ct) => Task.FromResult(SessionToken);

        public Task<string> GetCatalogAccessTokenAsync(CancellationToken ct) => Task.FromResult(SessionToken);

        public Task<string> GetCountryCodeAsync(CancellationToken ct) => Task.FromResult("US");

        public Task<bool> HasAuthenticatedSessionAsync(CancellationToken ct) => Task.FromResult(true);

        public Task<bool> ValidateCredentialsAsync(CancellationToken ct) => Task.FromResult(false);

        public void Invalidate() { }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FakeWebHostEnvironment : Microsoft.AspNetCore.Hosting.IWebHostEnvironment
    {
        public FakeWebHostEnvironment()
        {
            ContentRootPath = Path.Combine(Path.GetTempPath(), "deezspotag-trackidentity-auth-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(ContentRootPath);
        }

        public string ContentRootPath { get; set; }

        public string WebRootPath { get; set; } = "";

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;

        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = null!;

        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";

        public string EnvironmentName { get; set; } = "Test";
    }

    private sealed class FakeDataProtectionProvider : Microsoft.AspNetCore.DataProtection.IDataProtectionProvider
    {
        public static FakeDataProtectionProvider Instance { get; } = new();

        public Microsoft.AspNetCore.DataProtection.IDataProtector CreateProtector(string purpose) => new FakeDataProtector();
    }

    private sealed class FakeDataProtector : Microsoft.AspNetCore.DataProtection.IDataProtector
    {
        public Microsoft.AspNetCore.DataProtection.IDataProtector CreateProtector(string purpose) => new FakeDataProtector();

        public byte[] Protect(byte[] plaintext) => plaintext;

        public byte[] Unprotect(byte[] protectedData) => protectedData;
    }
}
