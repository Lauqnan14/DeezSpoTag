using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Soulseek;
using DeezSpoTag.Web.Services;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
///     Why a Soulseek item must never be reported as an unresolvable engine mapping.
/// </summary>
/// <remarks>
///     <para>
///         A Soulseek download is a peer search, not a catalogue lookup, so it has no store URL to resolve.
///         The fallback service answers such a step with an obviously-fake sentinel, and the engine runs the
///         search itself when the item downloads.
///     </para>
///     <para>
///         The sentinel was recognised nowhere, so it read as a store link belonging to some other service:
///         the resolution reported a mapping failure, the item was filed as unavailable - terminal, never
///         retried - and a perfectly good Soulseek download never started. That is what a queue full of
///         UNAVAILABLE items meant.
///     </para>
/// </remarks>
public sealed class SoulseekPeerSearchResolutionGuardrailTest
{
    private static readonly MethodInfo IsServiceUrlMatchMethod =
        typeof(DownloadIntentService).GetMethod(
            "IsServiceUrlMatch",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("DownloadIntentService.IsServiceUrlMatch not found.");

    [Fact]
    public void ThePeerSearchSentinelIsSoulseeksOwnResolution()
    {
        var matches = Assert.IsType<bool>(IsServiceUrlMatchMethod.Invoke(
            null,
            [SoulseekQueueItem.PeerSearchResolutionSentinel, SoulseekQueueItem.EngineId]));

        Assert.True(
            matches,
            "The sentinel is what the fallback service returns for a Soulseek step, so it has to count as a "
            + "match for the Soulseek engine rather than as a foreign store URL.");
    }

    [Fact]
    public async Task TheSentinelIsTheOneTheFallbackServiceActuallyReturns()
    {
        // If the two ever drift, the sentinel stops matching again and Soulseek items go unavailable. The
        // fallback service's own constant is private, so it is compared through the value it produces.
        var produced = await ResolveSoulseekFallbackUrl();

        Assert.Equal(SoulseekQueueItem.PeerSearchResolutionSentinel, produced);
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("deezer")]
    [InlineData("tidal")]
    [InlineData("amazon")]
    [InlineData("qobuz")]
    public void TheSoulseekSentinelIsNotAnotherEnginesStoreUrl(string engine)
    {
        var matches = Assert.IsType<bool>(IsServiceUrlMatchMethod.Invoke(
            null,
            [SoulseekQueueItem.PeerSearchResolutionSentinel, engine]));

        Assert.False(matches, "A peer-search sentinel is not a store URL for any catalogue engine.");
    }

    private static async Task<string> ResolveSoulseekFallbackUrl()
    {
        // A Soulseek step is answered before any catalogue is consulted, so the service is built with an
        // uninitialized catalogue: if it reaches for that dependency, the test fails loudly.
        var appleCatalog = (AppleMusicCatalogService)RuntimeHelpers.GetUninitializedObject(typeof(AppleMusicCatalogService));
        var service = new EngineFallbackSearchService(
            appleCatalog,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EngineFallbackSearchService>.Instance);

        var result = await service.ResolveAsync(new EngineFallbackSearchRequest(
            Engine: SoulseekQueueItem.EngineId,
            SourceUrl: string.Empty,
            SpotifyId: string.Empty,
            AppleId: string.Empty,
            QobuzId: string.Empty,
            TidalId: string.Empty,
            AmazonId: string.Empty,
            Isrc: null,
            Title: "Roygbiv",
            Artist: "Boards of Canada",
            Album: string.Empty,
            DurationMs: null,
            DeezerId: string.Empty,
            Quality: "FLAC",
            ContentType: "stereo",
            Storefront: "us",
            Language: "en-US",
            MediaUserToken: null,
            UserCountry: "us",
            FallbackSearchEnabled: true),
            CancellationToken.None);

        return result.ResolvedUrl ?? string.Empty;
    }
}
