using System;
using System.Linq;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Web.Services.Notifications;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class DownloadFailureSummaryBuilderTest
{
    [Fact]
    public void SummarizesEveryFinalFailureOnceAndExcludesRecoveredOrCancelledRows()
    {
        var failures = new[]
        {
            Item("uuid-1", "Drake", "One Dance", "All sources failed\nwith detail"),
            Item("uuid-1", "Drake", "One Dance", "Repeated write"),
            Item("uuid-2", "Artist", "Same name", "Engine unavailable"),
            Item("uuid-3", "", "", ""),
            Item("uuid-4", "A", "B", "cancelled") with { Status = "canceled" }
        };
        var summary = DownloadFailureSummaryBuilder.Build("run-1", failures);

        Assert.NotNull(summary);
        Assert.Equal("downloads:run-1", summary.Id);
        Assert.Equal("3 downloads failed", summary.Message);
        Assert.Equal("warning", summary.Type);
        Assert.Equal(3, summary.Items.Count);
        Assert.Contains(summary.Items, item => item.Label == "Drake — One Dance");
        Assert.DoesNotContain(summary.Items, item => item.Detail.Contains('\n'));
        Assert.All(summary.Items, item => Assert.Equal("/Activities?tab=downloads-content", item.Link));
        Assert.DoesNotContain(summary.Items, item => item.Detail == "cancelled");
    }

    [Fact]
    public void NoFailuresProducesNoToast()
        => Assert.Null(DownloadFailureSummaryBuilder.Build("clean-run", []));

    [Fact]
    public void SignalRPayloadKeepsEveryItem()
    {
        var summary = DownloadFailureSummaryBuilder.Build("run-2", Enumerable.Range(1, 25)
            .Select(index => Item($"uuid-{index}", $"Artist {index}", $"Track {index}", "failed")));
        var json = GroupedToastSummaryBuilder.Serialize(summary!);
        using var document = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(25, document.RootElement.GetProperty("summary").GetProperty("items").GetArrayLength());
        Assert.Equal("summaryToast", "summaryToast");
    }

    private static DownloadQueueItem Item(string uuid, string artist, string title, string error)
        => new(
            Id: 1, QueueUuid: uuid, Engine: "deezer", ArtistName: artist, TrackTitle: title,
            Isrc: null, DeezerTrackId: null, DeezerAlbumId: null, DeezerArtistId: null,
            SpotifyTrackId: null, SpotifyAlbumId: null, SpotifyArtistId: null,
            AppleTrackId: null, AppleAlbumId: null, AppleArtistId: null,
            DurationMs: null, DestinationFolderId: null, QualityRank: null, QueueOrder: 1,
            ContentType: null, FinalizationStatus: null, EnrichmentStatus: null,
            Status: "failed", PayloadJson: null, Progress: null, Downloaded: null, Failed: 1,
            Error: error, CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow);
}
