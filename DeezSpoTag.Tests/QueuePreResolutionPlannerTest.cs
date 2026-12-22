using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using DeezSpoTag.Services.Download.Queue;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class QueuePreResolutionPlannerTest
{
    [Fact]
    public void SelectNext_UsesFirstUnresolvedItemInsideTenItemWindow()
    {
        var now = DateTimeOffset.UtcNow;
        var tasks = new List<DownloadQueueItem>();
        for (var i = 1; i <= 12; i++)
        {
            tasks.Add(CreateItem(i, i <= 9 ? ResolvedPayload() : "{}"));
        }

        var selected = QueuePreResolutionPlanner.SelectNext(
            tasks,
            "fifo",
            10,
            TimeSpan.FromMinutes(2),
            now);

        Assert.NotNull(selected);
        Assert.Equal("queue-10", selected!.QueueUuid);
    }

    [Fact]
    public void SelectNext_WhenFirstResolvedItemLeavesQueuedWindow_SelectsEleventhItem()
    {
        var now = DateTimeOffset.UtcNow;
        var tasks = new List<DownloadQueueItem>();
        tasks.Add(CreateItem(1, ResolvedPayload(), status: "running"));
        for (var i = 2; i <= 11; i++)
        {
            tasks.Add(CreateItem(i, i <= 10 ? ResolvedPayload() : "{}"));
        }

        var selected = QueuePreResolutionPlanner.SelectNext(
            tasks,
            "fifo",
            10,
            TimeSpan.FromMinutes(2),
            now);

        Assert.NotNull(selected);
        Assert.Equal("queue-11", selected!.QueueUuid);
    }

    [Fact]
    public void SelectNext_SkipsResolvingAndFailedItemsOnCooldown()
    {
        var now = DateTimeOffset.UtcNow;
        var failedPayload = new JsonObject();
        QueuePreResolutionPayload.ApplyFailed(failedPayload, "temporary", now.AddSeconds(-30));
        var tasks = new List<DownloadQueueItem>
        {
            CreateItem(1, ResolvingPayload()),
            CreateItem(2, failedPayload.ToJsonString()),
            CreateItem(3, "{}")
        };

        var selected = QueuePreResolutionPlanner.SelectNext(
            tasks,
            "fifo",
            10,
            TimeSpan.FromMinutes(2),
            now);

        Assert.NotNull(selected);
        Assert.Equal("queue-3", selected!.QueueUuid);
    }

    [Fact]
    public void SelectWindow_ExcludesTheCurrentItemAndIsBoundedToTheLookahead()
    {
        var now = DateTimeOffset.UtcNow;
        var tasks = new List<DownloadQueueItem>
        {
            CreateItem(1, "{}", status: "running"),
            CreateItem(2, "{}"),
            CreateItem(3, "{}"),
            CreateItem(4, "{}"),
            CreateItem(5, "{}"),
            CreateItem(6, "{}"),
            CreateItem(7, "{}")
        };

        var window = QueuePreResolutionPlanner.SelectWindow(
            tasks, "fifo", 5, TimeSpan.FromMinutes(2), now, currentQueueUuid: "queue-2");

        Assert.Equal(["queue-3", "queue-4", "queue-5", "queue-6", "queue-7"],
            window.Select(item => item.QueueUuid));
    }

    [Fact]
    public void SelectWindow_RespectsRetryDeadlinesAndResolvedRows()
    {
        var now = DateTimeOffset.UtcNow;
        var tasks = new List<DownloadQueueItem>
        {
            CreateItem(1, ResolvedPayload()),
            CreateItem(2, "{}") with { RetryNextAtUtc = now.AddMinutes(3) },
            CreateItem(3, ResolvingPayload()),
            CreateItem(4, "{}"),
            CreateItem(5, "{}")
        };

        var window = QueuePreResolutionPlanner.SelectWindow(
            tasks, "fifo", 5, TimeSpan.FromMinutes(2), now);

        Assert.Equal(["queue-4", "queue-5"], window.Select(item => item.QueueUuid));
    }

    [Fact]
    public void SelectWindow_RecentOrderReversesTheWindow()
    {
        var now = DateTimeOffset.UtcNow;
        var tasks = Enumerable.Range(1, 8)
            .Select(index => CreateItem(index, "{}"))
            .ToList();

        var window = QueuePreResolutionPlanner.SelectWindow(
            tasks, "recent", 5, TimeSpan.FromMinutes(2), now);

        Assert.Equal(["queue-8", "queue-7", "queue-6", "queue-5", "queue-4"],
            window.Select(item => item.QueueUuid));
    }

    [Fact]
    public void SelectWindow_DoesNotSlidePastAFixedLookaheadWhenRowsAreAlreadyPrepared()
    {
        var now = DateTimeOffset.UtcNow;
        var tasks = new List<DownloadQueueItem>();
        for (var index = 1; index <= 8; index++)
        {
            tasks.Add(CreateItem(index, index <= 5 ? ResolvedPayload() : "{}"));
        }

        var window = QueuePreResolutionPlanner.SelectWindow(
            tasks, "fifo", 5, TimeSpan.FromMinutes(2), now);

        // The first five queued positions remain the window even when they need no work:
        // preparation does not slide ahead of acquisition merely because rows are prepared.
        Assert.Empty(window);
    }

    private static string ResolvedPayload()
    {
        var payload = new JsonObject();
        QueuePreResolutionPayload.ApplyResolved(
            payload,
            new QueuePreResolutionPayload.ResolutionResult(
                "deezer",
                "https://www.deezer.com/track/1",
                "9",
                0,
                null,
                null),
            DateTimeOffset.UtcNow);
        return payload.ToJsonString();
    }

    private static string ResolvingPayload()
    {
        var payload = new JsonObject();
        QueuePreResolutionPayload.MarkResolving(payload, DateTimeOffset.UtcNow);
        return payload.ToJsonString();
    }

    private static DownloadQueueItem CreateItem(int order, string payloadJson, string status = "queued")
        => new(
            Id: order,
            QueueUuid: $"queue-{order}",
            Engine: "deezer",
            ArtistName: "Artist",
            TrackTitle: $"Track {order}",
            Isrc: null,
            DeezerTrackId: null,
            DeezerAlbumId: null,
            DeezerArtistId: null,
            SpotifyTrackId: null,
            SpotifyAlbumId: null,
            SpotifyArtistId: null,
            AppleTrackId: null,
            AppleAlbumId: null,
            AppleArtistId: null,
            DurationMs: 180000,
            DestinationFolderId: null,
            QualityRank: null,
            QueueOrder: order,
            ContentType: "stereo",
            Status: status,
            PayloadJson: payloadJson,
            Progress: 0,
            Downloaded: 0,
            Failed: 0,
            Error: null,
            CreatedAt: DateTimeOffset.UtcNow.AddSeconds(order),
            UpdatedAt: DateTimeOffset.UtcNow.AddSeconds(order));
}
