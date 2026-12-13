using System;
using System.IO;
using System.Linq;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class SpotifyRecommendationSyncGuardrailTest
{
    [Fact]
    public void SpotifyRecommendationCardsHaveNoSyncOrMonitorButtons()
    {
        var view = ReadSource("DeezSpoTag.Web", "Views", "Tracklist", "Index.cshtml");

        // The Sync to Navidrome / Monitor buttons were removed entirely from
        // recommendation cards (albums and playlists alike): no markup, no
        // handler, no click delegation, no styling — while the cards
        // themselves still render and navigate.
        Assert.Contains("function renderSpotifyRecommendationItem(item)", view, StringComparison.Ordinal);
        Assert.DoesNotContain("Sync to Navidrome", view, StringComparison.Ordinal);
        Assert.DoesNotContain("spotify-recommendation-sync-btn", view, StringComparison.Ordinal);
        Assert.DoesNotContain("spotify-recommendation-actions", view, StringComparison.Ordinal);
        Assert.DoesNotContain("function syncSpotifyRecommendationPlaylistToNavidrome(button)", view, StringComparison.Ordinal);
        Assert.DoesNotContain("data-action=\"monitor\"", view, StringComparison.Ordinal);
    }

    [Fact]
    public void SpotifyRecommendationSyncEndpointUsesExistingPlaylistSyncPipeline()
    {
        var controller = ReadSource("DeezSpoTag.Web", "Controllers", "Api", "SpotifyDiscoveryTracklistApiController.cs");
        var service = ReadSource("DeezSpoTag.Web", "Services", "PlaylistSyncService.cs");

        Assert.Contains("[HttpPost(\"/api/spotify/recommendations/playlists/{playlistId}/sync\")]", controller, StringComparison.Ordinal);
        Assert.Contains("SyncSpotifyRecommendationPlaylistToNavidromeAsync", controller, StringComparison.Ordinal);
        Assert.Contains("SyncSpotifyRecommendationPlaylistToNavidromeAsync", service, StringComparison.Ordinal);
        Assert.Contains("LoadTracksForSyncAsync(playlist, trackCandidates: null, cancellationToken)", service, StringComparison.Ordinal);
        Assert.Contains("SyncPlaylistToTargetAsync(\n            NavidromeService,", service.Replace("\r\n", "\n"), StringComparison.Ordinal);
        Assert.Contains("InspectSourceArtworkAsync(\n                SpotifySource,", service.Replace("\r\n", "\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("ResolveManagedVisualUrlAsync", service, StringComparison.Ordinal);
    }

    private static string ReadSource(params string[] relativeParts)
    {
        var root = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(root))
        {
            var candidate = Path.Combine(new[] { root }.Concat(relativeParts).ToArray());
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            root = Directory.GetParent(root)?.FullName;
        }

        throw new FileNotFoundException("Unable to locate source file.", Path.Combine(relativeParts));
    }
}
