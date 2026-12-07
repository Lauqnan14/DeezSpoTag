using System;
using DeezSpoTag.Web.Services;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class WatchlistBatchReleaseTest
{
    private static readonly DateTimeOffset Now = new(2026, 11, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = Now.AddHours(2);

    [Fact]
    public void SnapshotStartsEvenWhileBatchGateIsClosed()
    {
        // Snapshots are read-only playlist checks (fast, at most 4x/day): a closed
        // download batch gate must never defer them. Admission stays gated separately.
        var action = WatchlistRunCoordinator.DecideWaitAction(
            Now,
            Now.AddMinutes(-1),
            batchGateClosed: true,
            missingTracksRemain: true);

        Assert.Equal(WatchlistWaitAction.StartSnapshotRun, action);
    }

    [Fact]
    public void PendingReconciliationStartsSnapshotImmediatelyEvenWhenNotDue()
    {
        // A newly monitored/enabled playlist triggers an immediate reconciliation:
        // library lookup, missing-table population, and queueing must not wait
        // for the next scheduled snapshot run.
        var action = WatchlistRunCoordinator.DecideWaitAction(
            Now,
            Later,
            batchGateClosed: true,
            missingTracksRemain: false,
            hasPendingReconciliation: true);

        Assert.Equal(WatchlistWaitAction.StartSnapshotRun, action);
    }

    [Fact]
    public void DisabledWatchlist_NeverStartsSnapshotRun()
    {
        // When Watchlist is disabled in Settings, no snapshots are taken at all:
        // neither a due cycle nor a pending request starts a run.
        Assert.Equal(WatchlistWaitAction.Wait, WatchlistRunCoordinator.DecideWaitAction(
            Now,
            Now.AddMinutes(-1),
            batchGateClosed: false,
            missingTracksRemain: true,
            hasPendingReconciliation: true,
            watchEnabled: false));
        Assert.Equal(WatchlistWaitAction.Wait, WatchlistRunCoordinator.DecideWaitAction(
            Now,
            Now.AddMinutes(-1),
            batchGateClosed: false,
            missingTracksRemain: false,
            hasPendingReconciliation: false,
            watchEnabled: false));
    }

    [Fact]
    public void OpenGateReleasesNextBatchBeforeTheSnapshotIsDue()
    {
        var action = WatchlistRunCoordinator.DecideWaitAction(
            Now,
            Later,
            batchGateClosed: false,
            missingTracksRemain: true);

        Assert.Equal(WatchlistWaitAction.ReleaseNextBatch, action);
    }

    [Fact]
    public void SnapshotStartsRegardlessOfBatchGateState()
    {
        var waiting = WatchlistRunCoordinator.DecideWaitAction(
            Now,
            Now.AddMinutes(-1),
            batchGateClosed: true,
            missingTracksRemain: false);
        var ready = WatchlistRunCoordinator.DecideWaitAction(
            Now,
            Now.AddMinutes(-1),
            batchGateClosed: false,
            missingTracksRemain: true);

        Assert.Equal(WatchlistWaitAction.StartSnapshotRun, waiting);
        Assert.Equal(WatchlistWaitAction.StartSnapshotRun, ready);
    }

    [Fact]
    public void IdleWatchlistWaitsUntilTheSixHourSnapshot()
    {
        var action = WatchlistRunCoordinator.DecideWaitAction(
            Now,
            Later,
            batchGateClosed: false,
            missingTracksRemain: false);

        Assert.Equal(WatchlistWaitAction.Wait, action);
    }

    // ---------------------------------------------------------------------------
    // Admission gate semantics: `batchGateClosed` means the current batch still has
    // unsettled files (not yet at their destination folders). A partially finished
    // batch stays closed — there is no top-up. The gate never defers a due snapshot:
    // snapshots populate the missing table and run on schedule regardless of batch state.
    // ---------------------------------------------------------------------------

    [Fact]
    public void ClosedGateWaitsBeforeTheSnapshotIsDue()
    {
        var action = WatchlistRunCoordinator.DecideWaitAction(
            Now,
            Later,
            batchGateClosed: true,
            missingTracksRemain: true);

        Assert.Equal(WatchlistWaitAction.Wait, action);
    }

    [Fact]
    public void HistoricalBacklogIsNotAGateClosedReason()
    {
        var action = WatchlistRunCoordinator.DecideWaitAction(
            Now,
            Later,
            batchGateClosed: false,
            missingTracksRemain: true);

        Assert.Equal(WatchlistWaitAction.ReleaseNextBatch, action);
    }

    [Fact]
    public void AttentionRequiredWorkDoesNotHoldTheNextBatch()
    {
        var action = WatchlistRunCoordinator.DecideWaitAction(
            Now,
            Now.AddMinutes(-10),
            batchGateClosed: false,
            missingTracksRemain: false);

        Assert.Equal(WatchlistWaitAction.StartSnapshotRun, action);
    }
}
