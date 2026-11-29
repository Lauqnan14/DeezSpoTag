using System;
using DeezSpoTag.Web.Services.Notifications;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class DownloadWorkloadWindowTest
{
    [Fact]
    public void EarlyFailureRemainsInTheWorkloadAfterLaterGateEvaluations()
    {
        var start = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
        var window = new DownloadWorkloadWindow();

        window.Start(start);
        var earlyFailure = start.AddSeconds(5);
        window.Start(start.AddSeconds(6)); // next dequeue's gate evaluation
        window.Start(start.AddSeconds(7));

        var captured = window.Capture();
        Assert.NotNull(captured);
        Assert.Equal(start, captured.Value.Start);
        Assert.Equal(3, captured.Value.Generation);
        Assert.True(earlyFailure >= captured.Value.Start, "The early failure must stay inside the failure window.");
    }

    [Fact]
    public void ConcurrentRestartRejectsTheStaleFlush()
    {
        var start = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
        var window = new DownloadWorkloadWindow();
        window.Start(start);
        var captured = window.Capture()!.Value;

        window.Start(start.AddSeconds(30)); // new work arrived before the flush completed

        Assert.False(window.TryClose(captured.Start, captured.Generation));
        Assert.Equal(start, window.Capture()!.Value.Start);
        Assert.True(window.TryClose(window.Capture()!.Value.Start, window.Capture()!.Value.Generation));
    }

    [Fact]
    public void ClosedWindowReopensAtTheNextWorkloadStart()
    {
        var start = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
        var window = new DownloadWorkloadWindow();
        window.Start(start);
        Assert.True(window.TryClose(start, 1));
        Assert.Null(window.Capture());

        var next = start.AddHours(1);
        window.Start(next);
        Assert.Equal(next, window.Capture()!.Value.Start);
        Assert.Equal(2, window.Capture()!.Value.Generation); // generations stay monotonic
    }
}
