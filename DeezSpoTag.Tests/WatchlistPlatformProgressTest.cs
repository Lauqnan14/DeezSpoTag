using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Covers the platform-level progress and reporting introduced in Stage C.
///
/// The goal is fewer, more meaningful messages: one line per platform rather than one per playlist
/// head request. Critically, this must not be achieved by hiding information -- per-playlist detail
/// has to remain available on cards, in history, and in the logs, and actionable outcomes
/// (failures, truncation) must still surface.
/// </summary>
public sealed class WatchlistPlatformProgressTest
{
    private static string CoordinatorSource()
        => File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..",
            "DeezSpoTag.Web", "Services", "WatchlistRunCoordinator.cs"));

    private static string EngineSource()
        => File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..",
            "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));

    private static string RealtimeSource()
        => File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..",
            "DeezSpoTag.Web", "Services", "ActivitiesRealtimeService.cs"));

    private static string ControllerSource()
        => File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..",
            "DeezSpoTag.Web", "Controllers", "Api", "LibraryPlaylistWatchlistApiController.cs"));

    private static string ScriptSource()
        => File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..",
            "DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js"));

    [Fact]
    public void StreamedHeadsAccumulateCountsAndWorkTime()
    {
        var coordinator = new WatchlistRunCoordinator(
            new ServiceCollection().AddSingleton<DeezSpoTag.Services.Download.Shared.Models.IDeezSpoTagListener>(
                new DeezSpoTag.Services.Download.Shared.Models.DeezSpoTagListener()).BuildServiceProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WatchlistRunCoordinator>.Instance);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(WatchlistRunCoordinator).GetField("_runtimeHealth", flags)!.SetValue(coordinator,
            new WatchlistRuntimeHealth(true, false, null, null, null, 0,
                Platforms: new[] { new WatchlistPlatformProgress("tidal", "Tidal", 2, 0, 0, 0, 0, 0, 0) }));
        var record = typeof(WatchlistRunCoordinator).GetMethod("RecordDiscoveredHeads", flags)!;
        var head = new PlaylistHeadDiscovery("tidal", "one", PlaylistHeadChangeState.New, true, null, null, 10);
        record.Invoke(coordinator, new object[] { new[] { head } });
        record.Invoke(coordinator, new object[] { new[] { head with { SourceId = "two", DurationMs = 20 } } });
        var progress = Assert.Single(coordinator.GetRuntimeHealth().Platforms!);
        Assert.Equal(2, progress.HeadsChecked);
        Assert.Equal(2, progress.New);
        Assert.Equal(30, progress.HeadPhaseMs);
    }

    [Fact]
    public void ReconciliationProgress_UsesWallTimeAndFinishesOnlyAfterEveryPlaylistSettles()
    {
        var coordinator = new WatchlistRunCoordinator(
            new ServiceCollection().AddSingleton<DeezSpoTag.Services.Download.Shared.Models.IDeezSpoTagListener>(
                new DeezSpoTag.Services.Download.Shared.Models.DeezSpoTagListener()).BuildServiceProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WatchlistRunCoordinator>.Instance);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var runtime = typeof(WatchlistRunCoordinator).GetField("_runtimeHealth", flags)!;
        runtime.SetValue(coordinator, new WatchlistRuntimeHealth(true, false, null, null, null, 0,
            Platforms: new[] { new WatchlistPlatformProgress("spotify", "Spotify", 2, 2, 2, 0, 0, 0, 0,
                StartedUtc: DateTimeOffset.UtcNow.AddSeconds(-1), Prepared: 2) }));
        var record = typeof(WatchlistRunCoordinator).GetMethod("RecordPlatformOutcome", flags)!;
        record.Invoke(coordinator, new object[] { "spotify", null, true, false, 100000L, false });
        var first = Assert.Single(coordinator.GetRuntimeHealth().Platforms!);
        Assert.Equal(1, first.Completed);
        Assert.Null(first.CompletedUtc);
        Assert.True(first.TotalMs < 10000);
        record.Invoke(coordinator, new object[] { "spotify", null, true, true, 100000L, false });
        var final = Assert.Single(coordinator.GetRuntimeHealth().Platforms!);
        Assert.Equal(2, final.Settled);
        Assert.Equal(1, final.Incomplete);
        Assert.NotNull(final.CompletedUtc);
        Assert.Equal(200000, final.ReconciliationMs);
        Assert.True(final.TotalMs < final.ReconciliationMs);
    }

    [Fact]
    public void ReconciledExpansionChange_IsCountedAsChangedOnce()
    {
        // Regression: heads that can only be classified RequiresExpansion (no usable
        // change token) reported zero changes even when reconciliation queued tracks
        // for them, so the cycle summary read "1 changed" while several playlist cards
        // showed detected changes. The reconciliation outcome must fold those playlists
        // into Changed exactly once, without double-counting a head already counted.
        var coordinator = new WatchlistRunCoordinator(
            new ServiceCollection().AddSingleton<DeezSpoTag.Services.Download.Shared.Models.IDeezSpoTagListener>(
                new DeezSpoTag.Services.Download.Shared.Models.DeezSpoTagListener()).BuildServiceProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WatchlistRunCoordinator>.Instance);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(WatchlistRunCoordinator).GetField("_runtimeHealth", flags)!.SetValue(coordinator,
            new WatchlistRuntimeHealth(true, false, null, null, null, 0,
                Platforms: new[] { new WatchlistPlatformProgress("spotify", "Spotify", 2, 0, 0, 0, 0, 0, 0) }));

        var recordHeads = typeof(WatchlistRunCoordinator).GetMethod("RecordDiscoveredHeads", flags)!;
        recordHeads.Invoke(coordinator, new object[]
        {
            new[]
            {
                new PlaylistHeadDiscovery("spotify", "one", PlaylistHeadChangeState.RequiresExpansion, true, null, null, 10),
                new PlaylistHeadDiscovery("spotify", "two", PlaylistHeadChangeState.Changed, true, null, null, 10)
            }
        });
        var afterHeads = Assert.Single(coordinator.GetRuntimeHealth().Platforms!);
        Assert.Equal(1, afterHeads.Changed);
        Assert.Equal(1, afterHeads.RequiresExpansion);

        var recordOutcome = typeof(WatchlistRunCoordinator).GetMethod("RecordPlatformOutcome", flags)!;
        // "one" needed expansion; reconciliation found missing tracks: count it as
        // changed and move it out of RequiresExpansion.
        recordOutcome.Invoke(coordinator, new object[] { "spotify", "spotify:one", true, false, 100L, true });
        // "two" was already counted as changed at head time; its outcome must not
        // count it a second time.
        recordOutcome.Invoke(coordinator, new object[] { "spotify", "spotify:two", true, false, 100L, false });

        var final = Assert.Single(coordinator.GetRuntimeHealth().Platforms!);
        Assert.Equal(2, final.Changed);
        Assert.Equal(0, final.RequiresExpansion);
        Assert.Equal(2, final.Completed);
        Assert.Equal(2, final.Settled);

        // The persisted last-cycle change total reads the heads_changed measurement,
        // so the consumer must feed reconciled discoveries into the same counter.
        Assert.Contains("Increment(\"heads_changed\")", CoordinatorSource(), StringComparison.Ordinal);
    }

    [Fact]
    public void ReconciledChangeDiscovery_RequiresMissingTracksAndAnUncountedHead()
    {
        PlaylistReconciliationResult Result(bool success, int missing, bool deferred = false, int selectedForAdmission = 0)
            => new(success, "ok", 10, MissingTracks: missing, IgnoredTracks: 0, LocalTracks: 10 - missing,
                QueuedTracks: 0, CompletedTracks: 10 - missing, FailedTracks: 0, SyncResult: null, Deferred: deferred,
                SelectedForAdmissionTracks: selectedForAdmission);

        Assert.True(WatchlistRunCoordinator.IsReconciledChangeDiscovered(
            Result(true, 3), PlaylistHeadChangeState.RequiresExpansion));
        // Later passes reuse the stored selection, so the delta is zero while the
        // tracks remain selected for admission in the ledger.
        Assert.True(WatchlistRunCoordinator.IsReconciledChangeDiscovered(
            Result(true, 0, selectedForAdmission: 3), PlaylistHeadChangeState.RequiresExpansion));
        Assert.True(WatchlistRunCoordinator.IsReconciledChangeDiscovered(
            Result(true, 3), null));
        Assert.True(WatchlistRunCoordinator.IsReconciledChangeDiscovered(
            Result(true, 3), PlaylistHeadChangeState.Unchanged));
        Assert.False(WatchlistRunCoordinator.IsReconciledChangeDiscovered(
            Result(true, 3), PlaylistHeadChangeState.Changed));
        Assert.False(WatchlistRunCoordinator.IsReconciledChangeDiscovered(
            Result(true, 3), PlaylistHeadChangeState.New));
        Assert.False(WatchlistRunCoordinator.IsReconciledChangeDiscovered(
            Result(true, 0), PlaylistHeadChangeState.RequiresExpansion));
        Assert.False(WatchlistRunCoordinator.IsReconciledChangeDiscovered(
            Result(false, 3), PlaylistHeadChangeState.RequiresExpansion));
        Assert.False(WatchlistRunCoordinator.IsReconciledChangeDiscovered(
            Result(true, 3, deferred: true), PlaylistHeadChangeState.RequiresExpansion));
        Assert.False(WatchlistRunCoordinator.IsReconciledChangeDiscovered(
            null, PlaylistHeadChangeState.RequiresExpansion));
    }

    [Fact]
    public void PreparedProgress_DoesNotPresentQueuedWorkAsCompleted()
    {
        var progress = new WatchlistPlatformProgress("spotify", "Spotify", 5, 5, 5, 0, 0, 0, 0,
            Prepared: 5, Reconciling: 1);
        Assert.Contains("5 prepared", progress.Summary);
        Assert.Contains("1 reconciling", progress.Summary);
        Assert.Equal(0, progress.Completed);
        Assert.Null(progress.CompletedUtc);
    }

    [Fact]
    public void PlatformProgress_UsesProviderWallTimeRatherThanConcurrentRequestSum()
    {
        var property = typeof(PlaylistHeadDiscovery).GetProperty("PlatformHeadElapsedMs");
        Assert.NotNull(property);
        var first = new PlaylistHeadDiscovery("spotify", "one", PlaylistHeadChangeState.Unchanged, false, null, null, 100);
        var second = first with { SourceId = "two", DurationMs = 100 };
        property!.SetValue(first, (long?)120);
        property.SetValue(second, (long?)120);
        var build = typeof(WatchlistRunCoordinator).GetMethod("BuildPlatformProgress", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var progress = (IReadOnlyList<WatchlistPlatformProgress>)build.Invoke(null, new object[] { new[] { first, second } })!;
        Assert.Equal(200, progress[0].HeadPhaseMs);
        Assert.Equal(120, progress[0].TotalMs);
    }

    [Fact]
    public void ProgressIsStructuredRatherThanFreeText()
    {
        var progress = typeof(WatchlistPlatformProgress);
        foreach (var property in new[]
                 {
                     nameof(WatchlistPlatformProgress.Source),
                     nameof(WatchlistPlatformProgress.Label),
                     nameof(WatchlistPlatformProgress.TotalPlaylists),
                     nameof(WatchlistPlatformProgress.HeadsChecked),
                     nameof(WatchlistPlatformProgress.Unchanged),
                     nameof(WatchlistPlatformProgress.Changed),
                     nameof(WatchlistPlatformProgress.New),
                     nameof(WatchlistPlatformProgress.RequiresExpansion),
                     nameof(WatchlistPlatformProgress.Failed),
                     nameof(WatchlistPlatformProgress.Completed),
                     nameof(WatchlistPlatformProgress.Incomplete)
                 })
        {
            Assert.NotNull(progress.GetProperty(property));
        }

        // Timing and lifecycle stamps travel with the structured record.
        Assert.NotNull(progress.GetProperty(nameof(WatchlistPlatformProgress.StartedUtc)));
        Assert.NotNull(progress.GetProperty(nameof(WatchlistPlatformProgress.CompletedUtc)));
        Assert.NotNull(progress.GetProperty(nameof(WatchlistPlatformProgress.HeadPhaseMs)));
        Assert.NotNull(progress.GetProperty(nameof(WatchlistPlatformProgress.TotalMs)));
    }

    private static WatchlistPlatformProgress Progress(
        string source,
        string label,
        int total,
        int checkedCount,
        int unchanged = 0,
        int changed = 0,
        int newCount = 0,
        int requiresExpansion = 0,
        int failed = 0,
        int incomplete = 0)
        => new(
            source,
            label,
            total,
            checkedCount,
            unchanged,
            changed,
            newCount,
            requiresExpansion,
            failed,
            Completed: 0,
            incomplete);

    [Fact]
    public void SummaryReadsAsOneLinePerPlatform()
    {
        var progress = Progress("spotify", "Spotify", 20, 20, unchanged: 18, changed: 2);

        var summary = progress.Summary;
        Assert.Contains("20/20 checked", summary, StringComparison.Ordinal);
        Assert.Contains("2 changed", summary, StringComparison.Ordinal);
        // An all-clear run must not pad the line with zeroes.
        Assert.DoesNotContain("0 failed", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("0 incomplete", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void ActionableOutcomesAreAlwaysSurfaced()
    {
        // Failures and truncation are never hidden, however small the counts are.
        var failed = Progress("deezer", "Deezer", 12, 12, failed: 1).Summary;
        Assert.Contains("1 failed", failed, StringComparison.Ordinal);

        var truncated = Progress("apple", "Apple Music", 8, 8, incomplete: 3).Summary;
        Assert.Contains("3 incomplete", truncated, StringComparison.Ordinal);
    }

    [Fact]
    public void ProgressIsCarriedOnTheExistingRuntimeHealthContract()
    {
        // Extended the existing record rather than introducing a parallel status framework.
        Assert.NotNull(typeof(WatchlistRuntimeHealth).GetProperty("Platforms"));
        Assert.NotNull(typeof(WatchlistRuntimeHealth).GetProperty(nameof(WatchlistRuntimeHealth.PlatformProgress)));
    }

    [Fact]
    public void PlatformProgressIsNeverNull()
    {
        // Callers and serializers must not each need their own null handling.
        var health = new WatchlistRuntimeHealth(false, false, null, null, null, 0);
        Assert.NotNull(health.PlatformProgress);
        Assert.Empty(health.PlatformProgress);
    }

    [Fact]
    public void ProgressIsPublishedOncePerPlatformNotPerPlaylist()
    {
        var realtime = RealtimeSource();
        Assert.Contains("PublishWatchlistPlatformProgressChanged", realtime, StringComparison.Ordinal);

        // A single event carrying the whole platform list, not one event per playlist.
        Assert.Equal(
            1,
            realtime.Split("watchlistPlatformProgressChanged", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void ProgressReusesTheExistingRealtimeService()
    {
        var realtime = RealtimeSource();

        // No parallel notification framework was introduced.
        Assert.Contains("IHubContext<ActivitiesHub>", realtime, StringComparison.Ordinal);
        Assert.Contains("PublishAsync(", realtime, StringComparison.Ordinal);
        Assert.DoesNotContain("class ActivitiesRealtimeService2", realtime, StringComparison.Ordinal);
        Assert.DoesNotContain("IHubContext<", realtime.Replace("IHubContext<ActivitiesHub>", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void ProgressIsExposedByTheExistingRuntimeEndpoint()
    {
        var controller = ControllerSource();
        Assert.Contains("runtime?.PlatformProgress", controller, StringComparison.Ordinal);
        Assert.Contains("platformsForPayload", controller, StringComparison.Ordinal);
        Assert.Contains("LastCyclePlatformsJson", controller, StringComparison.Ordinal);

        // The UI contract must include the summary plus the actionable counters.
        Assert.Contains("summary = platform.Summary", controller, StringComparison.Ordinal);
        Assert.Contains("failed = platform.Failed", controller, StringComparison.Ordinal);
        Assert.Contains("incomplete = platform.Incomplete", controller, StringComparison.Ordinal);
        Assert.Contains("changed = platform.Changed", controller, StringComparison.Ordinal);
    }

    [Fact]
    public void TheUiRendersOneLinePerPlatform()
    {
        var script = ScriptSource();
        // The runtime payload can be absent (the fetch resolves to null on failure),
        // so the summary helper must keep tolerating that instead of throwing.
        Assert.Contains("runtime?.platforms", script, StringComparison.Ordinal);
        Assert.Contains("runtime?.runtime", script, StringComparison.Ordinal);
        Assert.Contains("runtime?.claims", script, StringComparison.Ordinal);
        Assert.Contains("runtime?.targetSyncJobs", script, StringComparison.Ordinal);
        Assert.Contains("runtime?.presentation", script, StringComparison.Ordinal);
        Assert.Contains("platform.label", script, StringComparison.Ordinal);
        Assert.Contains("platform.summary", script, StringComparison.Ordinal);

        // The UI must not iterate playlists to build progress messages.
        Assert.DoesNotContain("items.forEach(item => showToast", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ProgressReportingCanNeverFailAWatchRun()
    {
        var coordinator = CoordinatorSource();
        Assert.Contains("Publishing Watchlist platform progress failed.", coordinator, StringComparison.Ordinal);
        Assert.Contains("catch (Exception ex) when (ex is not OperationCanceledException)", coordinator, StringComparison.Ordinal);
    }

    [Fact]
    public void DiscoveryProgressCountsAreAggregatedPerPlatform()
    {
        var coordinator = CoordinatorSource();
        Assert.Contains("BuildPlatformProgress", coordinator, StringComparison.Ordinal);
        Assert.Contains("GroupBy(static discovery => discovery.Source", coordinator, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryPlatformHasAReadableLabel()
    {
        foreach (var (source, expected) in new[]
                 {
                     ("spotify", "Spotify"),
                     ("deezer", "Deezer"),
                     ("apple", "Apple Music"),
                     ("tidal", "Tidal"),
                     ("qobuz", "Qobuz"),
                     ("boomplay", "Boomplay"),
                     ("ytmusic", "YouTube Music")
                 })
        {
            Assert.Equal(expected, WatchlistRunCoordinator.PlatformLabel(source));
        }

        // Unknown and blank sources still produce something printable.
        Assert.Equal("Unknown", WatchlistRunCoordinator.PlatformLabel(string.Empty));
        Assert.Equal("Unknown", WatchlistRunCoordinator.PlatformLabel(null!));
        Assert.Equal("SomeFuturePlatform", WatchlistRunCoordinator.PlatformLabel("SomeFuturePlatform"));
    }

    [Fact]
    public void LabelsAreCaseInsensitive()
    {
        Assert.Equal("Apple Music", WatchlistRunCoordinator.PlatformLabel("APPLE"));
        Assert.Equal("Spotify", WatchlistRunCoordinator.PlatformLabel("  Spotify  "));
    }

    [Fact]
    public void SnapshotTimingIsInstrumented()
    {
        var engine = EngineSource();

        // Per-playlist snapshot timing, so real per-provider cost can be measured later rather than
        // estimated. Reuse, change, completeness and truncation are all reported.
        Assert.Contains("Playlist snapshot phase completed.", engine, StringComparison.Ordinal);
        Assert.Contains("TotalSnapshotMs={TotalSnapshotMs}", engine, StringComparison.Ordinal);
        Assert.Contains("SnapshotReused={SnapshotReused}", engine, StringComparison.Ordinal);
        Assert.Contains("SnapshotChanged={SnapshotChanged}", engine, StringComparison.Ordinal);
        Assert.Contains("SnapshotComplete={SnapshotComplete}", engine, StringComparison.Ordinal);
        Assert.Contains("Truncated={Truncated}", engine, StringComparison.Ordinal);
        Assert.Contains("FetchedTrackCount={FetchedTrackCount}", engine, StringComparison.Ordinal);
    }

    [Fact]
    public void PlatformHeadTimingIsInstrumented()
    {
        var platform = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..",
            "DeezSpoTag.Web", "Services", "PlaylistPlatformSnapshotCoordinator.cs"));

        Assert.Contains("HeadPhaseMs={HeadPhaseMs}", platform, StringComparison.Ordinal);
        Assert.Contains("TotalMs={TotalMs}", platform, StringComparison.Ordinal);
        Assert.Contains("Playlists={PlaylistCount}", platform, StringComparison.Ordinal);
    }

    [Fact]
    public void InstrumentationLogsNoCredentials()
    {
        foreach (var source in new[] { EngineSource(), CoordinatorSource(), RealtimeSource() })
        {
            Assert.DoesNotContain("access_token", source, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Authorization:", source, StringComparison.Ordinal);
            Assert.DoesNotContain("Cookie:", source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PerPlaylistHistoryIsStillWritten()
    {
        var engine = EngineSource();

        // Reducing UI noise must not mean dropping per-playlist audit history.
        Assert.Contains("RecordPlaylistSelectionHistoryAsync", engine, StringComparison.Ordinal);
        Assert.Contains("WatchlistHistoryStatus.SkippedAlreadyAvailable", engine, StringComparison.Ordinal);
        Assert.Contains("WatchlistHistoryStatus.SkippedBlocked", engine, StringComparison.Ordinal);
        Assert.Contains("AddPlaylistWatchHistoryAsync", engine, StringComparison.Ordinal);
    }

    [Fact]
    public void PerPlaylistFailureDetailIsStillPersisted()
    {
        var engine = EngineSource();
        var coordinator = CoordinatorSource();

        // Individual failures remain discoverable in playlist state even though the headline is
        // now platform-level. Source failures are raised by the engine; backoff is applied by the
        // coordinator, so both are checked where they actually live.
        Assert.Contains("WatchlistPlaylistState.SourceFailure", engine, StringComparison.Ordinal);
        Assert.Contains("WatchlistPlaylistState.Backoff", coordinator, StringComparison.Ordinal);
        Assert.Contains("FailureFingerprint", engine, StringComparison.Ordinal);
    }

    [Fact]
    public void HistoryRealtimeIsNotSuppressed()
    {
        var realtime = RealtimeSource();

        // The existing per-entry history event must remain: the history page still refreshes live.
        Assert.Contains("PublishWatchlistHistoryChanged", realtime, StringComparison.Ordinal);
        Assert.Contains("watchlistHistoryChanged", realtime, StringComparison.Ordinal);
    }
}
