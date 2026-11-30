using DeezSpoTag.Core.Models.Qobuz;
using DeezSpoTag.Services.Download.Identity;

namespace DeezSpoTag.Services.Metadata.Qobuz;

/// <summary>
/// Caller-scoped reuse of equivalent Qobuz identity discovery. A single instance is created by
/// the caller for one saved-plan walk (one retry generation) and shared by every quality step
/// that asks about the same recording, so the same native question is issued once instead of
/// once per quality/consumer. It holds only discovery work (in-flight and completed) and never
/// a quality decision, an acquisition result or an availability verdict.
///
/// Equivalence is enforced on two axes:
///   - the market/authentication <see cref="ContextKey"/> is fixed for the whole context;
///   - recording identity and validation facts form the per-identity scope key.
/// Different identities, markets or authentication contexts never share discovery.
///
/// Lifetime is the caller's generation: a new context is created for every walk, so a failed
/// lookup or a completed absence can never be carried into a new generation. Faulted tasks are
/// evicted so a provider failure is retried rather than reused as an empty result.
/// </summary>
public sealed class QobuzDiscoveryContext
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DiscoveryScope> _scopes = new(StringComparer.Ordinal);

    public QobuzDiscoveryContext(string contextKey = "")
    {
        ContextKey = contextKey ?? string.Empty;
    }

    /// <summary>Market/authentication scope token supplied by the caller.</summary>
    public string ContextKey { get; }

    /// <summary>Returns the discovery scope whose identity facts match the supplied signature.</summary>
    public DiscoveryScope For(string identitySignature)
    {
        var key = ContextKey + "|" + identitySignature;
        lock (_gate)
        {
            if (!_scopes.TryGetValue(key, out var scope))
            {
                scope = new DiscoveryScope();
                _scopes.Add(key, scope);
            }

            return scope;
        }
    }

    /// <summary>
    /// Discovery work for one recording. The track-query dictionary is consumed directly by
    /// the resolver's query cache; the ISRC and album lookups are appended through atomic
    /// helpers so concurrent equivalent requests collapse onto one in-flight task.
    /// </summary>
    public sealed class DiscoveryScope
    {
        private readonly object _isrcGate = new();
        private readonly object _albumGate = new();
        private readonly Dictionary<string, Task<CatalogLookupResult<QobuzTrack>>> _isrc = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Task<CatalogLookupResult<List<QobuzTrack>>>> _album = new(StringComparer.Ordinal);

        // Route evidence belongs to every caller of a shared lookup, not just the one whose
        // factory ran first. Without this side channel, an equivalent second quality step would
        // receive cached tracks but no evidence and could lose its CompletedEmpty classification.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<LookupRouteEvidence>> _evidence =
            new(StringComparer.Ordinal);

        public void RememberEvidence(string key, IReadOnlyList<LookupRouteEvidence> evidence)
            => _evidence[key] = evidence;

        public IReadOnlyList<LookupRouteEvidence>? EvidenceFor(string key)
            => _evidence.TryGetValue(key, out var evidence) ? evidence : null;

        /// <summary>Shared with the resolver's existing per-query cache (guarded by the resolver).</summary>
        public IDictionary<string, Task<List<QobuzTrack>>> TrackQueries { get; } =
            new Dictionary<string, Task<List<QobuzTrack>>>(StringComparer.Ordinal);

        public Task<CatalogLookupResult<QobuzTrack>> Isrc(string key, Func<Task<CatalogLookupResult<QobuzTrack>>> factory)
            => GetOrAdd(_isrc, _isrcGate, "isrc|" + key, factory, result => result.Failure is not null);

        public Task<CatalogLookupResult<List<QobuzTrack>>> Album(string key, Func<Task<CatalogLookupResult<List<QobuzTrack>>>> factory)
            => GetOrAdd(_album, _albumGate, "album|" + key, factory, result => result.Failure is not null);

        private static Task<T> GetOrAdd<T>(
            Dictionary<string, Task<T>> cache, object gate, string key, Func<Task<T>> factory,
            Func<T, bool>? evictWhen = null)
        {
            lock (gate)
            {
                if (cache.TryGetValue(key, out var existing))
                {
                    return existing;
                }

                var task = factory();
                cache[key] = task;
                // A provider/transport failure must never be reused as an empty result. Evict a
                // faulted or cancelled task so the next quality step issues a fresh attempt.
                // Register after insertion: an already-faulted task runs this synchronously.
                _ = task.ContinueWith((completed, state) =>
                {
                    if (completed.IsFaulted || completed.IsCanceled
                        || (evictWhen is not null && completed.Status == TaskStatus.RanToCompletion
                            && evictWhen(completed.Result)))
                    {
                        var (dictionary, cacheKey, lockObject, _) =
                            ((Dictionary<string, Task<T>>, string, object, Func<T, bool>?))state!;
                        lock (lockObject)
                        {
                            if (dictionary.TryGetValue(cacheKey, out var cached) && ReferenceEquals(cached, completed))
                            {
                                dictionary.Remove(cacheKey);
                            }
                        }
                    }
                }, (cache, key, gate, evictWhen), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return task;
            }
        }
    }
}
