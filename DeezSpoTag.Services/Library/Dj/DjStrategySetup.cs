using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace DeezSpoTag.Services.Library.Dj;

/// <summary>
/// The shared prelude for DJ strategies: normalize the request, resolve the seeds that are
/// actually in the candidate pool, and start the diagnostics list with the sonic-coverage
/// warning. Each strategy still owns its own thin-input diagnostics and checks.
/// </summary>
public sealed record DjStrategyPreparedRequest(
    int TrackCount,
    HashSet<long> CandidatePool,
    IReadOnlyList<DjSeed> RequestedSeeds,
    HashSet<long> Seeds,
    List<string> Diagnostics);

public static class DjStrategySetup
{
    public static DjStrategyPreparedRequest Prepare(DjStrategyRequest request, bool lowSonicCoverage, string coverageDiagnostic)
    {
        ArgumentNullException.ThrowIfNull(request);
        var trackCount = Math.Max(0, request.TrackCount);
        var candidatePool = new HashSet<long>(request.CandidateTrackIds ?? Array.Empty<long>());
        var requestedSeeds = request.Seeds ?? Array.Empty<DjSeed>();
        var seeds = requestedSeeds
            .Select(seed => seed.TrackId)
            .Where(candidatePool.Contains)
            .ToHashSet();
        var diagnostics = new List<string>();
        if (lowSonicCoverage)
        {
            diagnostics.Add(string.Format(
                CultureInfo.InvariantCulture,
                coverageDiagnostic,
                request.SonicCoveragePercent));
        }
        return new DjStrategyPreparedRequest(trackCount, candidatePool, requestedSeeds, seeds, diagnostics);
    }

    public static DjStrategyResult Failure(string diagnostic)
        => new()
        {
            Candidates = Array.Empty<DjCandidate>(),
            Diagnostics = new[] { diagnostic }
        };
}
