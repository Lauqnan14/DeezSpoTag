using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Fallback;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class DeezerFallbackBitrateParityTest
{

    /// <summary>
    /// A Deezer step without a saved ID searches Deezer's own catalogue through the
    /// native metadata resolver: a validated match resolves as an identity, a completed
    /// search that found nothing is a conclusive scoped answer for the step, and an
    /// operational resolver failure propagates for the walk to record with its cause.
    /// </summary>
    [Fact]
    public async Task DeezerStepWithoutSavedId_SearchBehaviorMatchesTheOutcomeContract()
    {
        // The Apple catalog is never consulted for a Deezer step; the Deezer resolver is
        // the engine under test.
        var search = new EngineFallbackSearchService(null!, NullLogger<EngineFallbackSearchService>.Instance,
            deezerFallbackTrackResolver: new FakeDeezerResolver());
        var request = new EngineFallbackSearchRequest(
            "deezer", "", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, null,
            "Song", "Artist", "Album", 200000, string.Empty, "stereo", string.Empty, string.Empty,
            string.Empty, null, string.Empty, true);

        var matched = await search.ResolveAsync(request, CancellationToken.None);
        Assert.Equal(EngineLookupStatus.Resolved, matched.Status);
        Assert.Equal("https://www.deezer.com/track/987654321", matched.ResolvedUrl);

        var emptyRequest = request with { Title = "Absent Song", Artist = "Absent Artist" };
        var empty = await search.ResolveAsync(emptyRequest, CancellationToken.None);
        Assert.Equal(EngineLookupStatus.CompletedEmpty, empty.Status);
        Assert.Null(empty.ResolvedUrl);

        var failing = new EngineFallbackSearchService(null!, NullLogger<EngineFallbackSearchService>.Instance,
            deezerFallbackTrackResolver: new FailingDeezerResolver());
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            failing.ResolveAsync(request with { Title = "Failing Song" }, CancellationToken.None));
    }

    private sealed class FakeDeezerResolver : IDeezerFallbackTrackResolver
    {
        public Task<DeezSpoTag.Core.Models.Deezer.ApiTrack?> ResolveTrackByMetadataAsync(
            string title, string artist, string? album, int? durationMs, CancellationToken cancellationToken)
        {
            if (title == "Absent Song")
            {
                return Task.FromResult<DeezSpoTag.Core.Models.Deezer.ApiTrack?>(null);
            }

            return Task.FromResult<DeezSpoTag.Core.Models.Deezer.ApiTrack?>(new DeezSpoTag.Core.Models.Deezer.ApiTrack
            {
                Id = "987654321",
                Title = "Song",
                Isrc = "",
                Duration = 200,
                Artist = new DeezSpoTag.Core.Models.Deezer.ApiArtist { Name = "Artist" },
                Album = new DeezSpoTag.Core.Models.Deezer.ApiAlbum { Title = "Album" }
            });
        }

        public Task<IReadOnlyList<DeezSpoTag.Core.Models.Deezer.ApiTrack>> ResolveTrackCandidatesByMetadataAsync(
            string title, string artist, string? album, int? durationMs, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<DeezSpoTag.Core.Models.Deezer.ApiTrack>>([]);
    }

    private sealed class FailingDeezerResolver : IDeezerFallbackTrackResolver
    {
        public Task<DeezSpoTag.Core.Models.Deezer.ApiTrack?> ResolveTrackByMetadataAsync(
            string title, string artist, string? album, int? durationMs, CancellationToken cancellationToken)
            => throw new HttpRequestException("Deezer catalogue is unreachable");

        public Task<IReadOnlyList<DeezSpoTag.Core.Models.Deezer.ApiTrack>> ResolveTrackCandidatesByMetadataAsync(
            string title, string artist, string? album, int? durationMs, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<DeezSpoTag.Core.Models.Deezer.ApiTrack>>([]);
    }

    [Fact]
    public void ResolveRequestedBitrate_PrefersExplicitPayloadBitrate()
    {
        var payload = new DeezerQueueItem
        {
            Bitrate = 9,
            Quality = "3"
        };

        var resolved = InvokeResolveRequestedBitrate(payload);

        Assert.Equal(9, resolved);
    }

    [Fact]
    public void ResolveRequestedBitrate_UsesNumericQuality_WhenBitrateMissing()
    {
        var payload = new DeezerQueueItem
        {
            Bitrate = 0,
            Quality = "3"
        };

        var resolved = InvokeResolveRequestedBitrate(payload);

        Assert.Equal(3, resolved);
    }

    [Fact]
    public void ResolveRequestedBitrate_ReturnsZero_WhenQualityIsNotNumeric()
    {
        var payload = new DeezerQueueItem
        {
            Bitrate = 0,
            Quality = "LOSSLESS"
        };

        var resolved = InvokeResolveRequestedBitrate(payload);

        Assert.Equal(0, resolved);
    }

    private static int InvokeResolveRequestedBitrate(DeezerQueueItem payload)
    {
        var method = typeof(DeezerEngineProcessor).GetMethod(
            "ResolveRequestedBitrate",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var result = method!.Invoke(null, new object[] { payload });
        Assert.NotNull(result);
        return (int)result!;
    }
}
