using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Behaviour of the shared five-track identity preparation lifecycle: it runs ahead of the
/// audio worker, prepares strictly in queue order, shares one flight per exact recording
/// revision, reuses durable evidence after a restart, honours a user pause and shuts down
/// within a bounded time.
/// </summary>
[Collection("Settings Config Isolation")]
public sealed class QueueIdentityPreparationServiceTest
{
    [Fact]
    public async Task FiveTrackWindowIsPreparedAheadOfTheRunningItem()
    {
        await using var context = CreateContext();
        var rows = await EnqueueTracksAsync(context, 40);
        _ = await context.QueueRepository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None);
        var resolver = new ScriptedIdentityResolver();
        await using var harness = CreateHarness(context, resolver);

        await harness.StartAsync();
        await WaitUntilAsync(
            async () => await PreparedCountAsync(context, rows.Skip(1).Take(5)) == 5,
            "the five-track window to be prepared",
            () => $"started=[{string.Join(",", resolver.StartedTitles)}] logs=[{harness.Logs}]");

        Assert.DoesNotContain("Track 07", resolver.StartedTitles);
        Assert.Equal(
            rows.Skip(1).Take(5).Select(row => row.TrackTitle),
            resolver.StartedTitles.Take(5));
    }

    /// <summary>
    /// A wake arriving during an idle stretch is served without waiting out the idle delay:
    /// the empty-queue first pass idles, and the row enqueued mid-idle is prepared promptly.
    /// </summary>
    [Fact]
    public async Task WakeDuringIdleStretchIsServedWithoutTheFullIdleDelay()
    {
        await using var context = CreateContext();
        var resolver = new ScriptedIdentityResolver();
        await using var harness = CreateHarness(context, resolver);

        await harness.StartAsync();
        await Task.Delay(300); // The service reaches its idle branch on an empty queue.

        var rows = await EnqueueTracksAsync(context, 1);
        harness.Service.Wake();

        // Bound: the previous idle branch paid a 5-second delay before re-evaluating.
        await WaitUntilAsync(
            async () => await PreparedCountAsync(context, rows) == 1,
            "the wake during idle to be served promptly",
            () => $"started=[{string.Join(",", resolver.StartedTitles)}] logs=[{harness.Logs}]",
            timeoutMs: 2_500);
    }

    [Fact]
    public async Task NextTrackStartsOnlyAfterThePreviousMatrixCompletes()
    {
        await using var context = CreateContext();
        var rows = await EnqueueTracksAsync(context, 10);
        _ = await context.QueueRepository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None);
        var resolver = new ScriptedIdentityResolver { BlockedTitle = "Track 02" };
        await using var harness = CreateHarness(context, resolver);

        await harness.StartAsync();
        await WaitUntilAsync(() => Task.FromResult(resolver.StartedTitles.Contains("Track 02")), "Track 02 to start");
        await Task.Delay(250);
        Assert.DoesNotContain("Track 03", resolver.StartedTitles);

        resolver.Release();
        await WaitUntilAsync(() => Task.FromResult(resolver.StartedTitles.Contains("Track 03")), "Track 03 to start");

        var events = resolver.Events;
        Assert.True(
            events.ToList().IndexOf(("start", "Track 03")) > events.ToList().IndexOf(("finish", "Track 02")),
            string.Join(", ", events.Select(entry => $"{entry.Action}:{entry.Title}")));
    }

    [Fact]
    public async Task SixthUpcomingRowWaitsUntilTheWindowMoves()
    {
        await using var context = CreateContext();
        var rows = await EnqueueTracksAsync(context, 40);
        _ = await context.QueueRepository.DequeueNextAnyAsync(newestFirst: false, CancellationToken.None);
        var resolver = new ScriptedIdentityResolver();
        await using var harness = CreateHarness(context, resolver);

        await harness.StartAsync();
        await WaitUntilAsync(
            async () => await PreparedCountAsync(context, rows.Skip(1).Take(5)) == 5,
            "the five-track window to be prepared");
        Assert.DoesNotContain("Track 07", resolver.StartedTitles);

        await context.QueueRepository.UpdateStatusAsync(
            rows[1].QueueUuid, "completed", null, cancellationToken: CancellationToken.None);
        harness.Service.Wake();

        await WaitUntilAsync(() => Task.FromResult(resolver.StartedTitles.Contains("Track 07")), "Track 07 to start");
    }

    [Fact]
    public async Task RestartReusesCompletedProviderEvidence()
    {
        await using var context = CreateContext();
        for (var index = 1; index <= 3; index++)
        {
            var payload = new JsonObject
            {
                ["Title"] = $"Track {index:D2}",
                ["Artist"] = "Artist",
                ["Isrc"] = $"ISRC{index:D5}",
                ["RecordingRevision"] = $"rev-{index:D2}",
                ["QobuzId"] = $"qobuz-{index}",
                ["MatrixOutcomes"] = new JsonArray(new JsonObject
                {
                    ["Platform"] = "qobuz",
                    ["Status"] = MatrixPlatformOutcome.Resolved
                })
            };
            await context.QueueRepository.EnqueueAsync(
                CreateQueueItem($"uuid-{index:D2}", "qobuz", payload.ToJsonString()),
                skipDuplicateCheck: true,
                CancellationToken.None);
        }

        var resolver = new ScriptedIdentityResolver();
        await using var harness = CreateHarness(context, resolver);
        await harness.StartAsync();
        await Task.Delay(500);

        Assert.Equal(0, resolver.Calls);
    }

    [Fact]
    public async Task DifferentRecordingVersionsNeverShareAFlight()
    {
        await using var context = CreateContext();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("uuid-a", "qobuz", TrackPayload("Shared Title", "rev-a", "ISRCAAAAAAA")),
            skipDuplicateCheck: true, CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("uuid-b", "qobuz", TrackPayload("Shared Title", "rev-b", "ISRCBBBBBBB")),
            skipDuplicateCheck: true, CancellationToken.None);
        var resolver = new ScriptedIdentityResolver();
        await using var harness = CreateHarness(context, resolver);

        await harness.StartAsync();
        await WaitUntilAsync(() => Task.FromResult(resolver.Calls == 2), "both versions to resolve");

        Assert.Equal(2, resolver.Calls);
    }

    [Fact]
    public async Task OverlappingTargetsShareOneFlight()
    {
        await using var context = CreateContext();
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("uuid-a", "qobuz", TrackPayload("Same Song", "rev-same", "ISRCSAME01")),
            skipDuplicateCheck: true, CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(
            CreateQueueItem("uuid-b", "qobuz", TrackPayload("Same Song", "rev-same", "ISRCSAME01")),
            skipDuplicateCheck: true, CancellationToken.None);
        var resolver = new ScriptedIdentityResolver();
        await using var harness = CreateHarness(context, resolver);

        await harness.StartAsync();
        await WaitUntilAsync(
            async () => await PreparedCountAsync(context, [
                (await context.QueueRepository.GetByUuidAsync("uuid-a", CancellationToken.None))!,
                (await context.QueueRepository.GetByUuidAsync("uuid-b", CancellationToken.None))!
            ]) == 2,
            "both rows to be prepared");
        await Task.Delay(250);

        Assert.Equal(1, resolver.Calls);
    }

    [Fact]
    public async Task FinalShortWindowDrains()
    {
        await using var context = CreateContext();
        var rows = await EnqueueTracksAsync(context, 3);
        var resolver = new ScriptedIdentityResolver();
        await using var harness = CreateHarness(context, resolver);

        await harness.StartAsync();
        await WaitUntilAsync(
            async () => await PreparedCountAsync(context, rows) == 3,
            "the short window to drain");

        Assert.Equal(3, resolver.Calls);
    }

    [Fact]
    public async Task PreparationRespectsAClosedGate()
    {
        await using var context = CreateContext();
        var rows = await EnqueueTracksAsync(context, 3);
        var resolver = new ScriptedIdentityResolver();
        var gate = new MutableGate { Allowed = false };
        await using var harness = CreateHarness(context, resolver, gate: gate);

        await harness.StartAsync();
        await Task.Delay(400);
        Assert.Equal(0, resolver.Calls);

        gate.Allowed = true;
        harness.Service.Wake();
        await WaitUntilAsync(
            async () => await PreparedCountAsync(context, rows) == 3,
            "preparation to resume after the gate opens");
    }

    /// <summary>
    /// Connected path: real queue repository, real window planner, real preparation service.
    /// A validated Qobuz identity becomes durable and is returned to its consumer while the
    /// unrelated Amazon lookup is still blocked; preparation then continues for Amazon.
    /// </summary>
    [Fact]
    public async Task ValidatedIdentityIsDurableAndDispatchesWhileAnotherPlatformIsBlocked()
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("uuid-connected", "qobuz", new JsonObject
        {
            ["Title"] = "Connected Song",
            ["Artist"] = "Artist",
            ["Isrc"] = "ISRCCONNECT",
            ["RecordingRevision"] = "rev-connected",
            ["ResolutionStatus"] = "pending",
            ["FallbackPlan"] = new JsonArray(
                new JsonObject
                {
                    ["StepId"] = "step-0", ["Engine"] = "qobuz", ["Quality"] = "7",
                    ["RequiredInputs"] = new JsonArray(), ["ResolutionStrategy"] = "isrc"
                },
                new JsonObject
                {
                    ["StepId"] = "step-1", ["Engine"] = "amazon", ["Quality"] = "ULTRA_HD_FLAC",
                    ["RequiredInputs"] = new JsonArray(), ["ResolutionStrategy"] = "mapped_url"
                })
        }.ToJsonString());
        item = item with { TrackTitle = "Connected Song" };
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);

        var resolver = new ProgressiveIdentityResolver();
        await using var harness = CreateHarness(context, resolver);
        try
        {
            await harness.StartAsync();
            // The background flight owns the row's persistence sink; prove Amazon is actually
            // in progress before invoking the foreground Qobuz dispatch.
            await resolver.AmazonStarted.WaitAsync(TimeSpan.FromSeconds(20));

            var request = new TrackIdentityResolutionRequest(
                "qobuz", null, "Connected Song", "Artist", "Album", "ISRCCONNECT", 180000,
                TargetPlatforms: ["qobuz"]);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var prepared = await harness.Service.PrepareAsync(request, "rev-connected", deadline.Token);

            Assert.NotNull(prepared);
            Assert.True(
                prepared!.QobuzId == "qobuz-Connected Song",
                $"qobuz={prepared.QobuzId ?? "null"} published=[{string.Join(",", resolver.Published.Select(snapshot => snapshot.QobuzId ?? "null"))}] logs=[{harness.Logs}]");
            Assert.Equal(1, resolver.QobuzLookupCount);
            Assert.Equal(1, resolver.AmazonLookupCount);
            Assert.False(resolver.AmazonReleased);
            var stored = await context.QueueRepository.GetByUuidAsync("uuid-connected", CancellationToken.None);
            var storedPayload = QueuePreResolutionPayload.ParseOrEmpty(stored!.PayloadJson);
            Assert.True(
                storedPayload["QobuzId"]?.ToString() == "qobuz-Connected Song",
                $"stored={stored.PayloadJson![..Math.Min(600, stored.PayloadJson.Length)]} logs=[{harness.Logs}]");
            Assert.Contains(QueuePreResolutionPayload.ReadMatrixOutcomes(storedPayload),
                outcome => outcome.Platform == "qobuz" && outcome.Status == MatrixPlatformOutcome.Resolved);

            resolver.ReleaseAmazon();
            await WaitUntilAsync(async () =>
            {
                var latest = await context.QueueRepository.GetByUuidAsync("uuid-connected", CancellationToken.None);
                return QueuePreResolutionPayload.ReadMatrixOutcomes(QueuePreResolutionPayload.ParseOrEmpty(latest!.PayloadJson))
                    .Any(outcome => outcome.Platform == "amazon");
            }, "Amazon preparation to continue after release", () => harness.Logs);
        }
        finally
        {
            resolver.ReleaseAmazon();
        }
    }

    /// <summary>
    /// When foreground Qobuz resolution starts first, it answers promptly, the caller's
    /// durable merge (the production contract for coordinator callers) records the validated
    /// identity, and later background preparation reuses that result without another Qobuz
    /// search.
    /// </summary>
    [Fact]
    public async Task ForegroundQobuzResolutionReusesResultForLaterBackgroundPreparation()
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("uuid-foreground-first", "qobuz", new JsonObject
        {
            ["Title"] = "Foreground Song",
            ["Artist"] = "Artist",
            ["Isrc"] = "ISRCFOREGROUND",
            ["RecordingRevision"] = "rev-foreground",
            ["ResolutionStatus"] = "pending",
            ["FallbackPlan"] = new JsonArray(
                new JsonObject
                {
                    ["StepId"] = "step-0", ["Engine"] = "qobuz", ["Quality"] = "7",
                    ["RequiredInputs"] = new JsonArray(), ["ResolutionStrategy"] = "isrc"
                },
                new JsonObject
                {
                    ["StepId"] = "step-1", ["Engine"] = "amazon", ["Quality"] = "ULTRA_HD_FLAC",
                    ["RequiredInputs"] = new JsonArray(), ["ResolutionStrategy"] = "mapped_url"
                })
        }.ToJsonString()) with { TrackTitle = "Foreground Song" };
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);

        var resolver = new ProgressiveIdentityResolver();
        await using var harness = CreateHarness(context, resolver);
        try
        {
            var request = new TrackIdentityResolutionRequest(
                "qobuz", null, "Foreground Song", "Artist", "Album", "ISRCFOREGROUND", 180000,
                TargetPlatforms: ["qobuz"]);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var prepared = await harness.Service.PrepareAsync(request, "rev-foreground", deadline.Token);

            Assert.NotNull(prepared);
            Assert.Equal("qobuz-Foreground Song", prepared!.QobuzId);
            Assert.Equal(1, resolver.QobuzLookupCount);
            Assert.Equal(0, resolver.AmazonLookupCount);
            Assert.False(resolver.AmazonReleased);

            // The production contract: the coordinator returns the validated answer to its
            // caller, and the caller merges it durably before use — the row loop's own sink
            // merges each validated pass this way, and the saved-plan walk performs the same
            // durable-before-dispatch merge on the returned answer.
            var applied = await context.QueueRepository.MergeMatrixPreparationAsync(
                "uuid-foreground-first",
                "rev-foreground",
                new ScriptedRequestSource().ToPreparationProgress(prepared!, stage: null),
                CancellationToken.None);
            Assert.True(applied);
            var durable = await context.QueueRepository.GetByUuidAsync("uuid-foreground-first", CancellationToken.None);
            var durablePayload = QueuePreResolutionPayload.ParseOrEmpty(durable!.PayloadJson);
            Assert.Equal("qobuz-Foreground Song", durablePayload["QobuzId"]?.ToString());
            Assert.Contains(QueuePreResolutionPayload.ReadMatrixOutcomes(durablePayload),
                outcome => outcome.Platform == "qobuz" && outcome.Status == MatrixPlatformOutcome.Resolved);

            await harness.StartAsync();
            await WaitUntilAsync(() => Task.FromResult(resolver.AmazonLookupCount == 1),
                "background preparation to start the remaining Amazon lookup", () => harness.Logs);

            // Background preparation reuses the durably validated Qobuz answer: one Qobuz
            // lookup served the foreground dispatch and preparation stays one lookup total.
            Assert.Equal(1, resolver.QobuzLookupCount);
            Assert.False(resolver.AmazonReleased);

            resolver.ReleaseAmazon();
            await WaitUntilAsync(async () =>
            {
                var latest = await context.QueueRepository.GetByUuidAsync("uuid-foreground-first", CancellationToken.None);
                var payload = QueuePreResolutionPayload.ParseOrEmpty(latest!.PayloadJson);
                return payload["QobuzId"]?.ToString() == "qobuz-Foreground Song"
                       && payload["AmazonId"]?.ToString() == "amazon-Foreground Song"
                       && QueuePreResolutionPayload.ReadMatrixOutcomes(payload)
                           .Any(outcome => outcome.Platform == "amazon" && outcome.Status == MatrixPlatformOutcome.Resolved);
            }, "background preparation to complete Amazon while reusing Qobuz", () => harness.Logs);

            Assert.Equal(1, resolver.QobuzLookupCount);
            Assert.Equal(1, resolver.AmazonLookupCount);
        }
        finally
        {
            resolver.ReleaseAmazon();
        }
    }

    /// <summary>
    /// Replays the ten-track acceptance dataset through the preparation window. All ten rows
    /// enter the queue (including one that a personal library would dedupe), known IDs are
    /// seeded exactly - case preserved - and blank IDs stay unresolved rather than fabricated.
    /// Rows whose saved plan identities are complete issue no provider lookup at all.
    /// </summary>
    [Fact]
    public async Task TenTrackDatasetSeedsKnownIdsAndLeavesBlanksUnresolved()
    {
        await using var context = CreateContext();
        var dataset = DatasetTracks();
        foreach (var track in dataset)
        {
            var completePlanIdentity = !string.IsNullOrWhiteSpace(track.QobuzId)
                                        && !string.IsNullOrWhiteSpace(track.TidalId)
                                        && !string.IsNullOrWhiteSpace(track.AmazonId);
            var payload = new JsonObject
            {
                ["Title"] = track.Title,
                ["Artist"] = track.Artist,
                ["Isrc"] = track.Isrc,
                ["RecordingRevision"] = "rev-" + track.Isrc,
                ["SourceUrl"] = track.SourceUrl,
                ["QobuzId"] = track.QobuzId,
                ["TidalId"] = track.TidalId,
                ["AmazonId"] = track.AmazonId,
                ["AppleId"] = track.AppleId,
                ["DeezerId"] = track.DeezerId,
                ["SpotifyId"] = track.SpotifyId,
                // A row whose saved plan identities are complete is already resolved for the
                // queue, so it never occupies the preparation window (order-independent).
                ["ResolutionStatus"] = completePlanIdentity ? "resolved" : "pending",
                ["ResolvedSourceUrl"] = completePlanIdentity ? track.SourceUrl : null,
                ["FallbackPlan"] = new JsonArray(
                    new JsonObject { ["StepId"] = "step-0", ["Engine"] = "qobuz", ["Quality"] = "7", ["RequiredInputs"] = new JsonArray(), ["ResolutionStrategy"] = "isrc" },
                    new JsonObject { ["StepId"] = "step-1", ["Engine"] = "tidal", ["Quality"] = "HI_RES", ["RequiredInputs"] = new JsonArray(), ["ResolutionStrategy"] = "isrc" },
                    new JsonObject { ["StepId"] = "step-2", ["Engine"] = "amazon", ["Quality"] = "ULTRA_HD_FLAC", ["RequiredInputs"] = new JsonArray(), ["ResolutionStrategy"] = "mapped_url" })
            };
            await context.QueueRepository.EnqueueAsync(
                CreateQueueItem("dataset-" + track.Isrc, "qobuz", payload.ToJsonString()) with { TrackTitle = track.Title },
                skipDuplicateCheck: true,
                CancellationToken.None);
        }

        var source = new ScriptedRequestSource();
        var resolver = new ScriptedIdentityResolver();
        await using var harness = CreateHarness(context, resolver, requestSource: source);
        await harness.StartAsync();

        // Only the five rows missing at least one plan identity issue a lookup; the five with
        // complete saved identities dispatch from them and never search.
        await WaitUntilAsync(
            () => Task.FromResult(dataset.Take(5).All(track => source.Requests.Any(request =>
                string.Equals(request.Isrc, track.Isrc, StringComparison.OrdinalIgnoreCase)))),
            "the five incomplete rows to be prepared",
            () => harness.Logs,
            // Five sequential rows with three targets each and real SQLite merges: the poll
            // bound must survive a loaded host (the live app runs on this machine).
            timeoutMs: 60_000);

        var byIsrc = source.Requests
            .Where(request => !string.IsNullOrWhiteSpace(request.Isrc))
            .GroupBy(request => request.Isrc!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(5, byIsrc.Count);
        static string? Expected(string id) => string.IsNullOrWhiteSpace(id) ? null : id;
        foreach (var track in dataset.Take(5))
        {
            var request = byIsrc[track.Isrc];
            // Known IDs are seeded exactly (case preserved); a blank is unresolved, never a
            // fabricated identity or an absence verdict.
            Assert.Equal(Expected(track.SpotifyId), request.SpotifyId);
            Assert.Equal(Expected(track.DeezerId), request.DeezerId);
            Assert.Equal(Expected(track.AppleId), request.AppleId);
            Assert.Equal(Expected(track.QobuzId), request.QobuzId);
            Assert.Equal(Expected(track.TidalId), request.TidalId);
            Assert.Equal(Expected(track.AmazonId), request.AmazonId);
        }

        Assert.All(dataset.Skip(5), track => Assert.DoesNotContain(track.Isrc, byIsrc.Keys));
    }

    private sealed record DatasetTrack(
        string Title, string Artist, string Isrc, string SourceUrl,
        string SpotifyId, string DeezerId, string AppleId, string QobuzId, string TidalId, string AmazonId);

    private static IReadOnlyList<DatasetTrack> DatasetTracks() =>
    [
        new("Natamani", "Mb Dogg, Dunga, Enika", "QZHN82398772", "https://www.deezer.com/track/2236149137", "1XkM4rDtS1Jd5ZYFYRndAI", "2236149137", "1682179279", "", "", ""),
        new("Tena", "Darassa, Marioo, Harmonize", "ZA56E2641472", "https://www.deezer.com/track/4386610211", "6EUuuSXbWg7BSsciqvWb8G", "4386610211", "", "472274465", "", ""),
        new("Si Ni Mbegu", "Sailors 254", "USA2P2699533", "https://www.deezer.com/track/4456225102", "3222ZMAYBORbIrPBhc5uoT", "4456225102", "", "473014411", "", ""),
        new("Common Mwananchi", "4Mr Frank White", "QT6EB2521562", "https://www.deezer.com/track/3653028312", "2GOD89bRWHJspmzgLze4CK", "3653028312", "1853617634", "", "", ""),
        new("Nimekumiss", "Malkia Karen, Rayvanny", "QZW9K2623329", "https://www.deezer.com/track/4467821532", "1p87oXWjYkmr9keh8s9aI3", "4467821532", "", "474806878", "", ""),
        new("KANAIRO", "Matata", "QTAJG2639832", "https://music.amazon.com/tracks/B0HVD36X5H", "6HtmJJTLBprPhsWrEpCKUD", "4466969692", "6845035862", "474717409", "586413275", "B0HVD36X5H"),
        new("Nyanyaburi", "Winyo", "GBF9G2600002", "https://music.amazon.com/tracks/B0HW8PHCBJ", "5Nkr2K5i8CmwJcKIRGQzy4", "4480020502", "", "476347074", "588022946", "B0HW8PHCBJ"),
        new("Kagawa", "Alikiba", "ZA40S2601567", "https://music.amazon.com/tracks/B0HTFDV7X7", "6j0yDYJoo9sdTwPJGLsIiu", "4450291131", "6841412804", "472167201", "583926849", "B0HTFDV7X7"),
        new("IZO", "Mbosso, Lava Lava, S2kizzy, Mfana Kah Gogo, Chino Kidd, Deestar ZA", "USA2P2702163", "https://music.amazon.com/tracks/B0HW4KTRTS", "4yXTXLRObQ6pN95HRQ1OK0", "4478041582", "6847273549", "476077736", "587757851", "B0HW4KTRTS"),
        new("No Wahala", "Lony Bway", "QZW9K2618786", "https://music.amazon.com/tracks/B0HV7SCXWG", "5a7lHkiJ1WsJT3wmtNsIKA", "4464493702", "6844514286", "474177440", "586074262", "B0HV7SCXWG")
    ];

    private sealed class ProgressiveIdentityResolver : ITrackIdentityResolver
    {
        private readonly TaskCompletionSource<bool> _amazonGate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource<bool> _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource<bool> _amazonStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _qobuzLookups;
        private int _amazonLookups;

        public bool AmazonReleased => _amazonGate.Task.IsCompleted;
        public List<TrackIdentityResolution> Published { get; } = new();
        public Task Started => _started.Task;
        public Task AmazonStarted => _amazonStarted.Task;
        public int QobuzLookupCount => _qobuzLookups;
        public int AmazonLookupCount => _amazonLookups;

        public void ReleaseAmazon() => _amazonGate.TrySetResult(true);

        public Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request,
            CancellationToken cancellationToken)
            => ResolveAsync(request, null, cancellationToken);

        public async Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request,
            Func<TrackIdentityResolution, CancellationToken, Task>? onValidatedProgress,
            CancellationToken cancellationToken)
        {
            _started.TrySetResult(true);
            var resolution = TrackIdentityResolution.Empty(request);
            var candidates = new List<PlatformIdentityCandidate>();
            foreach (var target in request.TargetPlatforms ?? [])
            {
                if (string.Equals(target, "qobuz", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref _qobuzLookups);
                }

                if (string.Equals(target, "amazon", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref _amazonLookups);
                    _amazonStarted.TrySetResult(true);
                    await _amazonGate.Task.WaitAsync(cancellationToken);
                }

                var id = $"{target}-{request.Title}";
                candidates.Add(new PlatformIdentityCandidate(target, id, $"https://{target}.example/{id}", "central", true));
                resolution = target.ToLowerInvariant() switch
                {
                    "qobuz" => resolution with { QobuzId = id, QobuzUrl = $"https://qobuz.example/{id}" },
                    "amazon" => resolution with { AmazonId = id, AmazonUrl = $"https://amazon.example/{id}" },
                    _ => resolution
                } with { Candidates = candidates.ToArray() };
                if (onValidatedProgress is not null)
                {
                    Published.Add(resolution);
                    await onValidatedProgress(resolution, cancellationToken);
                }
            }

            return resolution;
        }
    }

    [Fact]
    public async Task ShutdownIsBoundedWhileAResolutionIsBlocked()
    {
        await using var context = CreateContext();
        await EnqueueTracksAsync(context, 3);
        var resolver = new ScriptedIdentityResolver { BlockedTitle = "Track 01" };
        // Disposed with the test: its config-root scope is process-wide and must not leak into
        // parallel collections.
        await using var harness = CreateHarness(context, resolver);

        await harness.StartAsync();
        await WaitUntilAsync(() => Task.FromResult(resolver.StartedTitles.Contains("Track 01")), "Track 01 to start");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await harness.Service.StopAsync(deadline.Token);

        Assert.Contains("Track 01", resolver.StartedTitles);
    }

    /// <summary>
    /// Canceling one waiter stops only that caller; the shared flight keeps working for a
    /// second consumer of the same recording.
    /// </summary>
    [Fact]
    public async Task ACallerCancellationStopsOnlyThatWaiter()
    {
        await using var context = CreateContext();
        await EnqueueTracksAsync(context, 1);
        var resolver = new ScriptedIdentityResolver { BlockedTitle = "Track 01" };
        await using var harness = CreateHarness(context, resolver);

        var request = new TrackIdentityResolutionRequest(
            "qobuz", null, "Track 01", "Artist", "Album", "ISRC00001", 180000,
            TargetPlatforms: ["qobuz"]);
        using var canceled = new CancellationTokenSource();
        var first = harness.Service.PrepareAsync(request, "rev-cancel", canceled.Token);
        await WaitUntilAsync(() => Task.FromResult(resolver.StartedTitles.Contains("Track 01")), "the flight to start");
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var second = harness.Service.PrepareAsync(request, "rev-cancel", deadline.Token);
        resolver.Release();
        var prepared = await second;

        Assert.Equal("qobuz-Track 01", prepared?.QobuzId);
    }

    /// <summary>A flight failure reaches its waiters instead of leaving them waiting forever.</summary>
    [Fact]
    public async Task AFlightFailureReachesItsWaiters()
    {
        await using var context = CreateContext();
        await EnqueueTracksAsync(context, 1);
        await using var harness = CreateHarness(context, new ThrowingIdentityResolver());

        var request = new TrackIdentityResolutionRequest(
            "qobuz", null, "Track 01", "Artist", "Album", "ISRC00001", 180000,
            TargetPlatforms: ["qobuz"]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Service.PrepareAsync(request, "rev-fail", deadline.Token));
    }

    /// <summary>A failed flight is not reused: a later permitted retry searches again.</summary>
    [Fact]
    public async Task AFailedFlightIsNotReusedForALaterRetry()
    {
        await using var context = CreateContext();
        await EnqueueTracksAsync(context, 1);
        var resolver = new FailOnceIdentityResolver();
        await using var harness = CreateHarness(context, resolver);

        var request = new TrackIdentityResolutionRequest(
            "qobuz", null, "Track 01", "Artist", "Album", "ISRC00001", 180000,
            TargetPlatforms: ["qobuz"]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Service.PrepareAsync(request, "rev-retry", deadline.Token));

        var second = await harness.Service.PrepareAsync(request, "rev-retry", deadline.Token);

        Assert.Equal(2, resolver.Calls);
        Assert.Equal("qobuz-Track 01", second?.QobuzId);
    }

    /// <summary>
    /// A later target-limited pass is merged over earlier answers: the snapshot never loses an
    /// identity an earlier pass established.
    /// </summary>
    [Fact]
    public async Task LaterPassesAccumulateEarlierAnswers()
    {
        await using var context = CreateContext();
        await EnqueueTracksAsync(context, 1);
        var resolver = new TwoPassIdentityResolver();
        await using var harness = CreateHarness(context, resolver);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var qobuzRequest = new TrackIdentityResolutionRequest(
            "qobuz", null, "Track 01", "Artist", "Album", "ISRC00001", 180000,
            TargetPlatforms: ["qobuz"]);
        var first = await harness.Service.PrepareAsync(qobuzRequest, "rev-two-pass", deadline.Token);
        Assert.Equal("qobuz-1", first?.QobuzId);

        var amazonRequest = qobuzRequest with { TargetPlatforms = ["amazon"] };
        var second = harness.Service.PrepareAsync(amazonRequest, "rev-two-pass", deadline.Token);
        resolver.ReleaseFirstPass();
        var prepared = await second;

        Assert.Equal("qobuz-1", prepared?.QobuzId);
        Assert.Equal("amazon-1", prepared?.AmazonId);
    }

    /// <summary>
    /// The deferred Atmos path keeps its current behavior: primary preparation never resolves
    /// or persists identities for Atmos rows.
    /// </summary>
    [Fact]
    public async Task AtmosRowsAreNotPreparedByThePrimaryPath()
    {
        await using var context = CreateContext();
        var stereo = CreateQueueItem("uuid-stereo", "qobuz", TrackPayload("Stereo Track", "rev-s", "ISRCS")) with
        {
            TrackTitle = "Stereo Track"
        };
        var atmos = CreateQueueItem("uuid-atmos", "qobuz", new JsonObject
        {
            ["Title"] = "Atmos Track",
            ["Artist"] = "Artist",
            ["Isrc"] = "ISRCA",
            ["RecordingRevision"] = "rev-a",
            ["ContentType"] = "atmos",
            ["ResolutionStatus"] = "pending",
            ["FallbackPlan"] = new JsonArray(new JsonObject
            {
                ["StepId"] = "step-0", ["Engine"] = "qobuz", ["Quality"] = "7",
                ["RequiredInputs"] = new JsonArray(), ["ResolutionStrategy"] = "direct_url"
            })
        }.ToJsonString()) with { TrackTitle = "Atmos Track" };
        await context.QueueRepository.EnqueueAsync(stereo, skipDuplicateCheck: true, CancellationToken.None);
        await context.QueueRepository.EnqueueAsync(atmos, skipDuplicateCheck: true, CancellationToken.None);
        var resolver = new ScriptedIdentityResolver();
        await using var harness = CreateHarness(context, resolver);

        await harness.StartAsync();
        await WaitUntilAsync(async () => await PreparedCountAsync(context, [stereo]) == 1, "the stereo row to be prepared");

        Assert.DoesNotContain("Atmos Track", resolver.StartedTitles);
        var storedAtmos = await context.QueueRepository.GetByUuidAsync(atmos.QueueUuid, CancellationToken.None);
        Assert.Empty(QueuePreResolutionPayload.ReadMatrixOutcomes(
            QueuePreResolutionPayload.ParseOrEmpty(storedAtmos!.PayloadJson)));
    }

    /// <summary>
    /// A definitive negative is published as soon as its provider finishes: a step waiting on
    /// Qobuz is released while the unrelated Amazon lookup is still blocked, and the durable
    /// row records the completed negative.
    /// </summary>
    [Fact]
    public async Task DefinitiveNegativeReleasesTheWaiterBeforeUnrelatedPlatformsFinish()
    {
        await using var context = CreateContext();
        var item = CreateQueueItem("uuid-negative", "qobuz", new JsonObject
        {
            ["Title"] = "Negative Song",
            ["Artist"] = "Artist",
            ["Isrc"] = "ISRCNEGATIVE",
            ["RecordingRevision"] = "rev-negative",
            ["ResolutionStatus"] = "pending",
            ["FallbackPlan"] = new JsonArray(
                new JsonObject { ["StepId"] = "step-0", ["Engine"] = "qobuz", ["Quality"] = "7", ["RequiredInputs"] = new JsonArray(), ["ResolutionStrategy"] = "isrc" },
                new JsonObject { ["StepId"] = "step-1", ["Engine"] = "amazon", ["Quality"] = "ULTRA_HD_FLAC", ["RequiredInputs"] = new JsonArray(), ["ResolutionStrategy"] = "mapped_url" })
        }.ToJsonString()) with { TrackTitle = "Negative Song" };
        await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);

        var resolver = new NegativeThenBlockedResolver();
        await using var harness = CreateHarness(context, resolver);
        await harness.StartAsync();
        // Wait until the background flight (which owns the persistence sink) has started,
        // so the consumer joins it instead of creating a sink-less flight first.
        await resolver.Started.WaitAsync(TimeSpan.FromSeconds(15));

        var request = new TrackIdentityResolutionRequest(
            "qobuz", null, "Negative Song", "Artist", "Album", "ISRCNEGATIVE", 180000,
            TargetPlatforms: ["qobuz"]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var prepared = await harness.Service.PrepareAsync(request, "rev-negative", deadline.Token);

        Assert.NotNull(prepared);
        Assert.Null(prepared!.QobuzId);
        Assert.Contains(prepared.Candidates, candidate =>
            candidate.Platform == "qobuz"
            && candidate.LookupStatus == DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedEmpty);
        Assert.False(resolver.AmazonReleased);

        var stored = await context.QueueRepository.GetByUuidAsync("uuid-negative", CancellationToken.None);
        var payload = QueuePreResolutionPayload.ParseOrEmpty(stored!.PayloadJson);
        var qobuzOutcome = QueuePreResolutionPayload.ReadMatrixOutcome(payload, "qobuz");
        Assert.True(
            qobuzOutcome is not null,
            $"qobuz outcome missing; stored={stored.PayloadJson} published=[{string.Join(",", harness.Logs)}]");
        Assert.Equal(MatrixPlatformOutcome.CompletedEmpty, qobuzOutcome!.Status);

        resolver.ReleaseAmazon();
    }

    // ------------------------------------------------------------------ helpers

    private static string TrackPayload(string title, string revision, string isrc)
        => new JsonObject
        {
            ["Title"] = title,
            ["Artist"] = "Artist",
            ["Isrc"] = isrc,
            ["DurationSeconds"] = 180,
            ["RecordingRevision"] = revision,
            ["ResolutionStatus"] = "pending",
            ["FallbackPlan"] = new JsonArray(new JsonObject
            {
                ["StepId"] = "step-0",
                ["Engine"] = "qobuz",
                ["Quality"] = "7",
                ["RequiredInputs"] = new JsonArray(),
                ["ResolutionStrategy"] = "direct_url"
            })
        }.ToJsonString();

    private static async Task<List<DownloadQueueItem>> EnqueueTracksAsync(TestContext context, int count)
    {
        var rows = new List<DownloadQueueItem>(count);
        for (var index = 1; index <= count; index++)
        {
            var item = CreateQueueItem(
                $"uuid-{index:D2}",
                "qobuz",
                TrackPayload($"Track {index:D2}", $"rev-{index:D2}", $"ISRC{index:D5}")) with
            {
                TrackTitle = $"Track {index:D2}"
            };
            await context.QueueRepository.EnqueueAsync(item, skipDuplicateCheck: true, CancellationToken.None);
            rows.Add(item);
        }

        return rows;
    }

    private static async Task<int> PreparedCountAsync(TestContext context, IEnumerable<DownloadQueueItem> rows)
    {
        var prepared = 0;
        foreach (var row in rows)
        {
            var stored = await context.QueueRepository.GetByUuidAsync(row.QueueUuid, CancellationToken.None);
            var payload = QueuePreResolutionPayload.ParseOrEmpty(stored?.PayloadJson);
            if (QueuePreResolutionPayload.ReadMatrixOutcomes(payload).Count > 0)
            {
                prepared++;
            }
        }

        return prepared;
    }

    private static async Task WaitUntilAsync(
        Func<Task<bool>> condition,
        string because,
        Func<string>? diagnostics = null,
        int timeoutMs = 20_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException(
            $"Timed out waiting for {because}.{(diagnostics is null ? string.Empty : " Diagnostics: " + diagnostics())}");
    }

    private static DownloadQueueItem CreateQueueItem(string queueUuid, string engine, string payloadJson)
        => new(
            Id: 0,
            QueueUuid: queueUuid,
            Engine: engine,
            ArtistName: "Artist",
            TrackTitle: queueUuid,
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
            QualityRank: 50,
            QueueOrder: null,
            ContentType: "stereo",
            Status: "queued",
            PayloadJson: payloadJson,
            Progress: 0,
            Downloaded: 0,
            Failed: 0,
            Error: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);

    private static TestContext CreateContext()
    {
        var tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-preparation-tests-" + Path.GetRandomFileName());
        Directory.CreateDirectory(tempRoot);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(tempRoot, "queue.db")}",
                ["DataDirectory"] = tempRoot
            })
            .Build();
        var repository = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);
        return new TestContext(tempRoot, repository);
    }

    private static Harness CreateHarness(
        TestContext context,
        ITrackIdentityResolver resolver,
        MutableGate? gate = null,
        IQueueIdentityPreparationRequestSource? requestSource = null)
    {
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var logger = new CaptureLogger<QueueIdentityPreparationService>();
        var service = new QueueIdentityPreparationService(
            context.QueueRepository,
            settings,
            new DownloadQueueWakeSignal(),
            gate ?? new MutableGate(),
            resolver,
            requestSource ?? new ScriptedRequestSource(),
            logger);
        return new Harness(service, context.TempRoot, logger);
    }

    private sealed class CaptureLogger<T> : ILogger<T>
    {
        private readonly object _sync = new();
        private readonly List<string> _entries = new();

        public string Entries
        {
            get
            {
                lock (_sync)
                {
                    return string.Join(" | ", _entries);
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_sync)
            {
                _entries.Add($"{logLevel}: {formatter(state, exception)}{(exception is null ? string.Empty : " => " + exception.GetType().Name + ": " + exception.Message)}");
            }
        }
    }

    private sealed class ScriptedRequestSource : IQueueIdentityPreparationRequestSource
    {
        private readonly object _sync = new();
        private readonly List<TrackIdentityResolutionRequest> _requests = new();

        public IReadOnlyList<TrackIdentityResolutionRequest> Requests
        {
            get
            {
                lock (_sync)
                {
                    return _requests.ToArray();
                }
            }
        }

        public TrackIdentityResolutionRequest? BuildRequest(
            DownloadQueueItem item,
            DeezSpoTagSettings settings,
            IReadOnlyCollection<string> targets)
        {
            var payload = QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson);
            string? Read(string key) => payload[key]?.ToString() is { Length: > 0 } value ? value : null;
            var request = new TrackIdentityResolutionRequest(
                "qobuz", Read("SourceUrl"), item.TrackTitle, "Artist", "Album", Read("Isrc") ?? item.Isrc, 180000,
                SpotifyId: Read("SpotifyId"),
                DeezerId: Read("DeezerId"),
                AppleId: Read("AppleId"),
                QobuzId: Read("QobuzId"),
                TidalId: Read("TidalId"),
                AmazonId: Read("AmazonId"),
                TargetPlatforms: targets.ToArray());
            lock (_sync)
            {
                _requests.Add(request);
            }

            return request;
        }

        public MatrixPreparationProgress ToPreparationProgress(TrackIdentityResolution resolution, string? stage)
            => new(
                resolution,
                resolution.Candidates
                    .Where(candidate => !string.IsNullOrWhiteSpace(candidate.Platform))
                    .Select(candidate => new MatrixPlatformOutcome(
                        candidate.Platform,
                        candidate.Accepted
                            ? MatrixPlatformOutcome.Resolved
                            : candidate.LookupStatus switch
                            {
                                DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedEmpty =>
                                    MatrixPlatformOutcome.CompletedEmpty,
                                DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedQualityUnavailable =>
                                    MatrixPlatformOutcome.CompletedQualityUnavailable,
                                _ => MatrixPlatformOutcome.Failed
                            }))
                    .ToArray(),
                stage);
    }

    private sealed class ScriptedIdentityResolver : ITrackIdentityResolver
    {
        private readonly object _sync = new();
        private readonly List<(string Action, string Title)> _events = new();
        private readonly TaskCompletionSource<bool> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? BlockedTitle { get; init; }

        public int Calls
        {
            get
            {
                lock (_sync)
                {
                    return _events.Count(entry => entry.Action == "start");
                }
            }
        }

        public IReadOnlyList<string> StartedTitles
        {
            get
            {
                lock (_sync)
                {
                    return _events.Where(entry => entry.Action == "start").Select(entry => entry.Title).ToArray();
                }
            }
        }

        public IReadOnlyList<(string Action, string Title)> Events
        {
            get
            {
                lock (_sync)
                {
                    return _events.ToArray();
                }
            }
        }

        public void Release() => _release.TrySetResult(true);

        public Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request,
            CancellationToken cancellationToken)
            => ResolveAsync(request, null, cancellationToken);

        public async Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request,
            Func<TrackIdentityResolution, CancellationToken, Task>? onValidatedProgress,
            CancellationToken cancellationToken)
        {
            var title = request.Title ?? string.Empty;
            lock (_sync)
            {
                _events.Add(("start", title));
            }

            if (string.Equals(title, BlockedTitle, StringComparison.Ordinal))
            {
                await _release.Task.WaitAsync(cancellationToken);
            }

            var resolution = TrackIdentityResolution.Empty(request) with
            {
                QobuzId = "qobuz-" + title,
                QobuzUrl = "https://play.qobuz.com/track/1",
                Candidates =
                [
                    new PlatformIdentityCandidate(
                        "qobuz", "qobuz-" + title, "https://play.qobuz.com/track/1", "central", true)
                ]
            };
            if (onValidatedProgress is not null)
            {
                await onValidatedProgress(resolution, cancellationToken);
            }

            lock (_sync)
            {
                _events.Add(("finish", title));
            }

            return resolution;
        }
    }

    private sealed class ThrowingIdentityResolver : ITrackIdentityResolver
    {
        public Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("catalog lookup failed");
    }

    private sealed class FailOnceIdentityResolver : ITrackIdentityResolver
    {
        private int _calls;

        public int Calls => _calls;

        public Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                throw new InvalidOperationException("first lookup failed");
            }

            return Task.FromResult(TrackIdentityResolution.Empty(request) with
            {
                QobuzId = "qobuz-" + request.Title,
                QobuzUrl = "https://qobuz.example/1",
                Candidates =
                [
                    new PlatformIdentityCandidate("qobuz", "qobuz-" + request.Title, "https://qobuz.example/1", "central", true)
                ]
            });
        }
    }

    /// <summary>Publishes Qobuz, holds the first pass open, then answers a later Amazon pass only.</summary>
    private sealed class TwoPassIdentityResolver : ITrackIdentityResolver
    {
        private readonly TaskCompletionSource<bool> _releaseFirstPass =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public void ReleaseFirstPass() => _releaseFirstPass.TrySetResult(true);

        public Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request,
            CancellationToken cancellationToken)
            => ResolveAsync(request, null, cancellationToken);

        public async Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request,
            Func<TrackIdentityResolution, CancellationToken, Task>? onValidatedProgress,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                var first = TrackIdentityResolution.Empty(request) with
                {
                    QobuzId = "qobuz-1",
                    QobuzUrl = "https://qobuz.example/1",
                    Candidates =
                    [
                        new PlatformIdentityCandidate("qobuz", "qobuz-1", "https://qobuz.example/1", "central", true)
                    ]
                };
                if (onValidatedProgress is not null)
                {
                    await onValidatedProgress(first, cancellationToken);
                }

                await _releaseFirstPass.Task.WaitAsync(cancellationToken);
                return first;
            }

            return TrackIdentityResolution.Empty(request) with
            {
                AmazonId = "amazon-1",
                AmazonUrl = "https://amazon.example/1",
                Candidates =
                [
                    new PlatformIdentityCandidate("amazon", "amazon-1", "https://amazon.example/1", "central", true)
                ]
            };
        }
    }

    /// <summary>Publishes a conclusive Qobuz negative, then blocks the Amazon lookup.</summary>
    private sealed class NegativeThenBlockedResolver : ITrackIdentityResolver
    {
        private readonly TaskCompletionSource<bool> _amazonGate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public bool AmazonReleased => _amazonGate.Task.IsCompleted;

        public void ReleaseAmazon() => _amazonGate.TrySetResult(true);

        public Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request,
            CancellationToken cancellationToken)
            => ResolveAsync(request, null, cancellationToken);

        public async Task<TrackIdentityResolution> ResolveAsync(
            TrackIdentityResolutionRequest request,
            Func<TrackIdentityResolution, CancellationToken, Task>? onValidatedProgress,
            CancellationToken cancellationToken)
        {
            _started.TrySetResult(true);
            var resolution = TrackIdentityResolution.Empty(request);
            foreach (var target in request.TargetPlatforms ?? [])
            {
                if (string.Equals(target, "amazon", StringComparison.OrdinalIgnoreCase))
                {
                    await _amazonGate.Task.WaitAsync(cancellationToken);
                    continue;
                }

                if (string.Equals(target, "qobuz", StringComparison.OrdinalIgnoreCase))
                {
                    resolution = resolution with
                    {
                        Candidates =
                        [
                            new PlatformIdentityCandidate(
                                "qobuz", null, null, "qobuz-native", false,
                                Reason: "no matching qobuz recording",
                                LookupStatus: DeezSpoTag.Services.Download.Fallback.EngineLookupStatus.CompletedEmpty)
                        ]
                    };
                    if (onValidatedProgress is not null)
                    {
                        await onValidatedProgress(resolution, cancellationToken);
                    }
                }
            }

            return resolution;
        }
    }

    private sealed class MutableGate : IDownloadQueueExecutionGate
    {
        public bool Allowed { get; set; } = true;

        public Task<DownloadQueueExecutionDecision> EvaluateDownloadExecutionAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(new DownloadQueueExecutionDecision(
                Allowed, Allowed ? "allowed" : "paused", Allowed ? "ready" : "paused by user"));
    }

    private sealed class Harness(
        QueueIdentityPreparationService service,
        string configRoot,
        CaptureLogger<QueueIdentityPreparationService> logger) : IAsyncDisposable
    {
        private readonly TestConfigRootScope _configScope = new(configRoot);

        public QueueIdentityPreparationService Service { get; } = service;
        public string Logs => logger.Entries;

        public Task StartAsync() => Service.StartAsync(CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await Service.StopAsync(deadline.Token);
            }
            catch (Exception)
            {
                // The shutdown assertion lives in the dedicated test.
            }

            Service.Dispose();
            _configScope.Dispose();
        }
    }

    private sealed class TestContext(string tempRoot, DownloadQueueRepository queueRepository) : IAsyncDisposable
    {
        public string TempRoot { get; } = tempRoot;
        public DownloadQueueRepository QueueRepository { get; } = queueRepository;

        public ValueTask DisposeAsync()
        {
            try
            {
                if (Directory.Exists(TempRoot))
                {
                    Directory.Delete(TempRoot, recursive: true);
                }
            }
            catch
            {
                // Best effort cleanup.
            }

            return ValueTask.CompletedTask;
        }
    }
}
