using System;
using System.Linq;
using DeezSpoTag.Services.Library.Dj;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class DjStrategySetupTest
{
    private const string Coverage = "Only {0:0.#}% of the candidate tracks have sonic embeddings, so this set was chosen from a smaller pool than intended.";

    [Fact]
    public void NullRequest_IsRejected()
        => Assert.Throws<ArgumentNullException>(() => DjStrategySetup.Prepare(null!, false, Coverage));

    [Fact]
    public void TrackCountIsNeverNegative()
        => Assert.Equal(0, DjStrategySetup.Prepare(Request(trackCount: -5), false, Coverage).TrackCount);

    [Fact]
    public void SeedsOutsideThePoolAreExcluded()
    {
        var prepared = DjStrategySetup.Prepare(Request(candidates: [1, 2], seeds: [1, 99]), false, Coverage);
        Assert.Equal(new long[] { 1 }, prepared.Seeds);
        Assert.Equal(new long[] { 1, 2 }, prepared.CandidatePool);
    }

    [Fact]
    public void LowCoverage_AddsFormattedDiagnostic()
    {
        var prepared = DjStrategySetup.Prepare(Request(coverage: 42.56), true, Coverage);
        Assert.Contains("42.6%", Assert.Single(prepared.Diagnostics), StringComparison.Ordinal);
    }

    [Fact]
    public void FullCoverage_HasNoDiagnostics()
        => Assert.Empty(DjStrategySetup.Prepare(Request(coverage: 100), false, Coverage).Diagnostics);

    [Fact]
    public void Failure_UsesTheStrategySuppliedDiagnostic()
        => Assert.Equal("no seeds", Assert.Single(DjStrategySetup.Failure("no seeds").Diagnostics));

    private static DjStrategyRequest Request(
        int trackCount = 3,
        long[]? candidates = null,
        long[]? seeds = null,
        double coverage = 100)
        => new()
        {
            Definition = new DjDefinitionDto { DjDefinitionId = "setup-test", Name = "Setup Test", MinTracks = 1, MaxTracks = 10 },
            Seeds = (seeds ?? [1]).Select(seedId => new DjSeed(seedId, 1d, true)).ToList(),
            CandidateTrackIds = candidates ?? [1, 2, 3],
            TrackCount = trackCount,
            SonicCoveragePercent = coverage,
            OccurrenceKey = "setup-test"
        };
}
