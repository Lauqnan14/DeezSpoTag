using System;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Pins the matrix-only identity lookup contract and the Qobuz route backoff.
///
/// The fallback walk ("other fallback plan") may only reuse identities the matrix minted;
/// with the "Fallback Search" switch off (its default, and the live value) it must never
/// issue a catalog search for any public-API engine. The Qobuz identity route escalates
/// its operational cooldown (15 → 60 → 240 minutes) instead of re-firing a fixed five-minute
/// search forever — that fixed window is how the egress IP's reputation burned down.
/// </summary>
public sealed class MatrixOnlyIdentityLookupTest
{
    private static string ViewSource(string relativePath)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../", relativePath));

    [Fact]
    public void FallbackSearch_DefaultsToOff_AndSwitchGatesEveryCatalogEngineStep()
    {
        var settings = ViewSource("DeezSpoTag.Core/Models/Settings/DeezSpoTagSettings.cs");
        Assert.Contains("public bool FallbackSearch { get; set; } = false;", settings, StringComparison.Ordinal);

        var walk = ViewSource("DeezSpoTag.Services/Download/Fallback/EngineFallbackSearchService.cs");
        // Qobuz / Deezer / Amazon / Tidal / Apple steps must consult the switch before any
        // catalog discovery; SoundCloud is native acquisition (permalink resolution), not a
        // catalog identity search, and stays available.
        Assert.Contains("FallbackSearchEnabled", walk, StringComparison.Ordinal);
        Assert.Matches(@"(?s)private async Task<EngineFallbackSearchResult\?> ResolveQobuzStepAsync.*?request\.FallbackSearchEnabled", walk);
        Assert.Matches(@"(?s)private async Task<EngineFallbackSearchResult\?> ResolveAmazonStepAsync.*?request\.FallbackSearchEnabled", walk);
        Assert.Matches(@"(?s)private async Task<AppleFallbackResolution> TryBuildAppleFallbackUrlAsync.*?if \(!request\.FallbackSearchEnabled\)", walk);
    }

    [Fact]
    public void AppleStep_KeepsSavedIdentityZeroLookup_WhileGatingCatalogDiscovery()
    {
        var walk = ViewSource("DeezSpoTag.Services/Download/Fallback/EngineFallbackSearchService.cs");
        // Scope to TryBuildAppleFallbackUrlAsync: the seed (saved Apple ID) path must be
        // resolved BEFORE the switch gate, so a matrix-minted Apple identity is still
        // reusable with the switch off.
        var start = walk.IndexOf("private async Task<AppleFallbackResolution> TryBuildAppleFallbackUrlAsync", StringComparison.Ordinal);
        Assert.True(start >= 0, "TryBuildAppleFallbackUrlAsync must exist");
        var end = walk.IndexOf("\n    private ", start + 1, StringComparison.Ordinal);
        var body = end > start ? walk[start..end] : walk[start..];
        var seedIndex = body.IndexOf("var appleId = ResolveSeedAppleId(request);", StringComparison.Ordinal);
        var gateIndex = body.IndexOf("if (!request.FallbackSearchEnabled)", StringComparison.Ordinal);
        Assert.True(seedIndex >= 0 && gateIndex > seedIndex,
            "saved Apple ID reuse must stay available when the switch is off");
    }

    [Fact]
    public void Matrix_AlwaysResolvesAllSixPlatforms_RegardlessOfEnabledEngines()
    {
        var source = ViewSource("DeezSpoTag.Web/Services/DownloadIntentService.cs");
        // BuildIdentityTargetsForDownload unconditionally seeds the full platform set: a user's
        // engine/quality preferences then choose what to use, but the matrix always answers
        // every platform (manual downloads, watchlist and Atmos helpers all go through it).
        Assert.Contains(
            "[SpotifyPlatform, DeezerPlatform, ApplePlatform, QobuzPlatform, TidalPlatform, AmazonPlatform]",
            source, StringComparison.Ordinal);
        var callers = new[]
        {
            "BuildIdentityTargetsForDownload(settings, fallbackPlan.Select(step => step.Engine))",
            "BuildIdentityTargetsForDownload(request.Settings, new[] { ApplePlatform })",
            "BuildIdentityTargetsForDownload(request.Settings, new[] { TidalPlatform })",
            "BuildIdentityTargetsForDownload(request.Settings, new[] { AmazonPlatform })"
        };
        foreach (var caller in callers)
        {
            Assert.Contains(caller, source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SavedPlan_DispatchesAReadyCurrentStepBeforeAnyMatrixPass()
    {
        var source = ViewSource("DeezSpoTag.Web/Services/DownloadIntentService.cs");
        // The unconditional pre-loop full-matrix wait is gone: a current step that already has
        // an approved ID dispatches, while a missing one joins the shared preparation flight.
        Assert.Contains("var currentHasIdentity = currentStepEligible", source, StringComparison.Ordinal);
        Assert.Contains("var currentIsMissing = currentStepEligible", source, StringComparison.Ordinal);
        Assert.Contains("if (currentIsMissing && _preparationCoordinator is not null)", source, StringComparison.Ordinal);
        Assert.Contains("_preparationCoordinator.PrepareAsync(", source, StringComparison.Ordinal);
    }

    [Fact]
    public void QobuzRouteBackoff_EscalatesWithConsecutiveFailures()
    {
        Assert.Equal(TimeSpan.FromMinutes(15),
            DeezSpoTag.Web.Services.TrackIdentityResolver.QobuzOperationalBackoffDelay(1));
        Assert.Equal(TimeSpan.FromMinutes(60),
            DeezSpoTag.Web.Services.TrackIdentityResolver.QobuzOperationalBackoffDelay(2));
        Assert.Equal(TimeSpan.FromMinutes(240),
            DeezSpoTag.Web.Services.TrackIdentityResolver.QobuzOperationalBackoffDelay(3));
        Assert.Equal(TimeSpan.FromMinutes(240),
            DeezSpoTag.Web.Services.TrackIdentityResolver.QobuzOperationalBackoffDelay(10));
        // The fixed five-minute re-fire window is gone: the resolver escalates instead.
        var resolver = ViewSource("DeezSpoTag.Web/Services/TrackIdentityResolver.cs");
        Assert.Contains("QobuzOperationalBackoffDelay", resolver, StringComparison.Ordinal);
        Assert.Contains("_qobuzOperationalFailureStreak", resolver, StringComparison.Ordinal);
    }

    [Fact]
    public void QobuzRouteBackoff_ResetsOnSuccess()
    {
        var resolver = ViewSource("DeezSpoTag.Web/Services/TrackIdentityResolver.cs");
        // The success path (state.QobuzId assigned) clears the failure state so the next
        // outage starts a fresh escalation instead of inheriting the old streak.
        var successIndex = resolver.IndexOf("state.QobuzId = resolved.Track.Id.ToString", StringComparison.Ordinal);
        var resetIndex = resolver.IndexOf("_qobuzOperationalFailureStreak = 0;", StringComparison.Ordinal);
        Assert.True(successIndex >= 0 && resetIndex > successIndex,
            "a successful matrix lookup must reset the operational backoff streak");
    }
}
