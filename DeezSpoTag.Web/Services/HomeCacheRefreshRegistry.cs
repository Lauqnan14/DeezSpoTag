using System.Collections.Concurrent;

namespace DeezSpoTag.Web.Services;

/// <summary>One homepage cache scope seen by the foreground API.</summary>
public sealed record HomeCacheRefreshRequest(string CacheKey, string? TimeZone, string CacheScope);

/// <summary>
/// Remembers which homepage cache scopes were recently used so the background
/// refresh can keep them warm every eight hours, even when nobody has the page
/// open. Scopes not seen for a week are pruned.
/// </summary>
public sealed class HomeCacheRefreshRegistry
{
    private sealed record Entry(HomeCacheRefreshRequest Request, DateTimeOffset LastSeen);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public void Touch(HomeCacheRefreshRequest request) =>
        _entries[request.CacheKey] = new Entry(request, DateTimeOffset.UtcNow);

    public IReadOnlyList<HomeCacheRefreshRequest> Snapshot() =>
        _entries.Values.Select(entry => entry.Request).ToArray();

    public void Prune(DateTimeOffset olderThan)
    {
        foreach (var entry in _entries)
        {
            if (entry.Value.LastSeen < olderThan)
            {
                _entries.TryRemove(entry.Key, out _);
            }
        }
    }

    public void Clear() => _entries.Clear();

    public int Count => _entries.Count;
}
