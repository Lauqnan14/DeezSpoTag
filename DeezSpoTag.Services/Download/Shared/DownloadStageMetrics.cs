using System.Collections.Concurrent;

namespace DeezSpoTag.Services.Download.Shared;

/// <summary>
/// Aggregate per-stage download timings, shared by the identity/preparation, resolution and
/// acquisition paths. Records are additive and cheap; the snapshots back diagnostics and
/// tests. Engine-level acquisition stages (session/bootstrap, ticket, descriptor, media)
/// already carry elapsed-ms acquisition logs and record here at the same points.
/// Never record secrets, tokens or URLs as a stage key or detail.
/// </summary>
public static class DownloadStageMetrics
{
    public sealed record StageSample(string Stage, long Count, long TotalMs);

    private static readonly ConcurrentDictionary<string, (long Count, long TotalMs)> Stages = new(StringComparer.Ordinal);

    public static void Record(string stage, long elapsedMs)
    {
        if (string.IsNullOrWhiteSpace(stage) || elapsedMs < 0)
        {
            return;
        }

        Stages.AddOrUpdate(
            stage.Trim(),
            static (_, ms) => (1, ms),
            static (_, current, ms) => (current.Count + 1, current.TotalMs + ms),
            elapsedMs);
    }

    public static IReadOnlyList<StageSample> Snapshot()
        => Stages
            .Select(entry => new StageSample(entry.Key, entry.Value.Count, entry.Value.TotalMs))
            .OrderBy(sample => sample.Stage, StringComparer.Ordinal)
            .ToList();

    public static (long Count, long TotalMs) Sample(string stage)
        => Stages.TryGetValue(stage, out var value) ? value : (0, 0);

    public static void Reset() => Stages.Clear();
}
