using System.Linq;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.Notifications;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class WatchlistRunSummaryBuilderTest
{
    [Fact]
    public void SummarizesOneWholeRunIncludingAllSourcesArtistsAndQueuedTracks()
    {
        var platforms = new[]
        {
            new WatchlistPlatformProgress("spotify", "Spotify", 12, 12, 9, 2, 1, 0, 0),
            new WatchlistPlatformProgress("apple", "Apple Music", 8, 8, 7, 1, 0, 0, 0)
        };
        var summary = WatchlistRunSummaryBuilder.Build("completed", platforms, 5, 8, 7, 1)!;

        Assert.StartsWith("watchlist:", summary.Id);
        Assert.Equal(26, summary.Id.Length);
        Assert.Equal("info", summary.Type);
        Assert.Contains("20 checked", summary.Message);
        Assert.Contains("3 changed", summary.Message);
        Assert.Contains("1 new", summary.Message);
        Assert.Equal(4, summary!.Items.Count);
        Assert.Contains(summary.Items, item => item.Label == "Spotify");
        Assert.Contains(summary.Items, item => item.Label == "Monitored artists");
        Assert.Contains(summary.Items, item => item.Label == "Queued tracks");
        Assert.DoesNotContain("downloaded", summary.Items.Single(item => item.Label == "Queued tracks").Detail);
    }

    [Fact]
    public void ActualPerItemResultsArePreservedInTheDetails()
    {
        var details = new[]
        {
            new GroupedToastSummaryBuilder.Item("Playlist A", "Playlist success · 3 queued"),
            new GroupedToastSummaryBuilder.Item("Playlist B", "Playlist failure · 0 queued · incomplete"),
            new GroupedToastSummaryBuilder.Item("Artist C", "Artist success"),
            new GroupedToastSummaryBuilder.Item("Artist D", "Artist failure")
        };
        var summary = WatchlistRunSummaryBuilder.Build("completed", [], 3, 2, 1, 1, details)!;
        Assert.Equal(details.Length + 1, summary.Items.Count); // details + queued-tracks line
        Assert.All(details, detail => Assert.Contains(summary.Items, item =>
            item.Label == detail.Label && item.Detail == detail.Detail));
        Assert.Contains(summary.Items, item => item.Detail == "3 queued");
        Assert.Contains("3 queued", summary.Items.Single(item => item.Label == "Queued tracks").Detail);
    }

    [Fact]
    public void FailedAndCancelledRunsAreReportedTruthfully()
    {
        var cancelled = WatchlistRunSummaryBuilder.Build("cancelled", [], 0, 0, 0, 0);
        var failed = WatchlistRunSummaryBuilder.Build("failed", [], 0, 0, 0, 0);
        Assert.Contains("cancelled", cancelled!.Message);
        Assert.Equal("warning", cancelled.Type);
        Assert.Contains("failed", failed!.Message);
        Assert.Single(failed.Items);
    }

    [Fact]
    public void IdenticalContentProducesTheSameIdentityAndDifferentContentDiffers()
    {
        var platforms = new[]
        {
            new WatchlistPlatformProgress("spotify", "Spotify", 12, 12, 9, 2, 1, 0, 0)
        };

        var first = WatchlistRunSummaryBuilder.Build("completed", platforms, 5, 8, 7, 1)!;
        var second = WatchlistRunSummaryBuilder.Build("completed", platforms, 5, 8, 7, 1)!;
        Assert.Equal(first.Id, second.Id);

        var differentQueue = WatchlistRunSummaryBuilder.Build("completed", platforms, 6, 8, 7, 1)!;
        Assert.NotEqual(first.Id, differentQueue.Id);

        var differentOutcome = WatchlistRunSummaryBuilder.Build("failed", platforms, 5, 8, 7, 1)!;
        Assert.NotEqual(first.Id, differentOutcome.Id);
    }
}
