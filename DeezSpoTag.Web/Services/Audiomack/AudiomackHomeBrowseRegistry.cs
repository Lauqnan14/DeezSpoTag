using System.Collections.Concurrent;
using DeezSpoTag.Web.Services;

namespace DeezSpoTag.Web.Services.Audiomack;

/// <summary>Homepage browse families that are refreshed independently per market.</summary>
internal enum AudiomackHomeBrowseKind
{
    Trending,
    Playlists,
    Categories
}

/// <summary>
/// Refresh deadlines for one Audiomack homepage market. A market is tracked when a
/// browser asks for it (its timezone often differs from the configured country), so
/// the background worker can keep every active market fresh on the same schedule.
/// </summary>
internal sealed class AudiomackHomeMarketState(string countryCode)
{
    private long _lastSeenTicks = DateTimeOffset.UtcNow.UtcTicks;

    public string CountryCode { get; } = countryCode;

    public BrowseRefreshSchedule TrendingSchedule { get; } = new(TimeSpan.FromHours(8), TimeSpan.FromMinutes(1));

    public BrowseRefreshSchedule PlaylistsSchedule { get; } = new(TimeSpan.FromHours(8), TimeSpan.FromMinutes(1));

    public BrowseRefreshSchedule CategoriesSchedule { get; } = new(TimeSpan.FromHours(24), TimeSpan.FromMinutes(1));

    public DateTimeOffset LastSeen => new(Interlocked.Read(ref _lastSeenTicks), TimeSpan.Zero);

    public BrowseRefreshSchedule ScheduleFor(AudiomackHomeBrowseKind kind) => kind switch
    {
        AudiomackHomeBrowseKind.Trending => TrendingSchedule,
        AudiomackHomeBrowseKind.Playlists => PlaylistsSchedule,
        _ => CategoriesSchedule
    };

    public void Touch() => Interlocked.Exchange(ref _lastSeenTicks, DateTimeOffset.UtcNow.UtcTicks);

    public TimeSpan DelayUntil(DateTimeOffset now)
    {
        var delay = TrendingSchedule.DelayUntil(now);
        if (PlaylistsSchedule.DelayUntil(now) < delay) delay = PlaylistsSchedule.DelayUntil(now);
        if (CategoriesSchedule.DelayUntil(now) < delay) delay = CategoriesSchedule.DelayUntil(now);
        return delay;
    }
}

/// <summary>
/// Process-wide registry of Audiomack homepage markets seen by the browse API.
/// Entries not seen for a week are pruned by the refresh worker.
/// </summary>
internal static class AudiomackHomeBrowseRegistry
{
    private static readonly ConcurrentDictionary<string, AudiomackHomeMarketState> Markets = new(StringComparer.OrdinalIgnoreCase);

    public static AudiomackHomeMarketState Track(string countryCode)
    {
        var state = Markets.GetOrAdd(countryCode, code => new AudiomackHomeMarketState(code));
        state.Touch();
        return state;
    }

    public static IReadOnlyList<AudiomackHomeMarketState> Snapshot() => Markets.Values.ToArray();

    public static void PruneOlderThan(DateTimeOffset cutoff)
    {
        foreach (var pair in Markets)
        {
            if (pair.Value.LastSeen < cutoff)
            {
                Markets.TryRemove(pair.Key, out _);
            }
        }
    }

    public static void Clear() => Markets.Clear();

    public static int Count => Markets.Count;
}
