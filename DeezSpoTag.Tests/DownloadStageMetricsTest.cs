using System;
using System.Linq;
using DeezSpoTag.Services.Download.Shared;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>Per-stage download timing aggregation used by diagnostics and tests.</summary>
public sealed class DownloadStageMetricsTest
{
    [Fact]
    public void Record_AccumulatesCountAndTotalPerStage()
    {
        DownloadStageMetrics.Reset();
        try
        {
            DownloadStageMetrics.Record("identity_lookup", 120);
            DownloadStageMetrics.Record("identity_lookup", 80);
            DownloadStageMetrics.Record("artwork", 40);

            var snapshot = DownloadStageMetrics.Snapshot();
            var identity = Assert.Single(snapshot, sample => sample.Stage == "identity_lookup");
            Assert.Equal(2, identity.Count);
            Assert.Equal(200, identity.TotalMs);
            var artwork = Assert.Single(snapshot, sample => sample.Stage == "artwork");
            Assert.Equal(1, artwork.Count);
        }
        finally
        {
            DownloadStageMetrics.Reset();
        }
    }

    [Theory]
    [InlineData("", 100)]
    [InlineData("   ", 100)]
    [InlineData("stage", -1)]
    public void Record_IgnoresBlankStagesAndNegativeElapsed(string stage, long elapsedMs)
    {
        DownloadStageMetrics.Reset();
        try
        {
            DownloadStageMetrics.Record(stage, elapsedMs);
            Assert.Empty(DownloadStageMetrics.Snapshot());
        }
        finally
        {
            DownloadStageMetrics.Reset();
        }
    }
}
