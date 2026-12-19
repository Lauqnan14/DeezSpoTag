using System;
using System.Collections.Generic;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;

namespace DeezSpoTag.Tests;

/// <summary>
/// In-memory cache double that records the retention passed to Set, so tests can
/// assert how long a provider keeps its last snapshot without waiting for expiry.
/// </summary>
internal sealed class RecordingMemoryCache : IMemoryCache
{
    public Dictionary<object, (object? Value, TimeSpan? Ttl)> Entries { get; } = new();

    public ICacheEntry CreateEntry(object key) => new RecordingEntry(this, key);

    public void Remove(object key) => Entries.Remove(key);

    public bool TryGetValue(object key, out object? value)
    {
        if (Entries.TryGetValue(key, out var entry))
        {
            value = entry.Value;
            return true;
        }
        value = null;
        return false;
    }

    public void Dispose() { }

    private sealed class RecordingEntry : ICacheEntry
    {
        private readonly RecordingMemoryCache _owner;
        private readonly object _key;

        public RecordingEntry(RecordingMemoryCache owner, object key)
        {
            _owner = owner;
            _key = key;
        }

        public object Key => _key;
        public object? Value { get; set; }
        public DateTimeOffset? AbsoluteExpiration { get; set; }
        public TimeSpan? AbsoluteExpirationRelativeToNow { get; set; }
        public IList<IChangeToken> ExpirationTokens { get; } = new List<IChangeToken>();
        public IList<PostEvictionCallbackRegistration> PostEvictionCallbacks { get; } = new List<PostEvictionCallbackRegistration>();
        public CacheItemPriority Priority { get; set; }
        public long? Size { get; set; }
        public TimeSpan? SlidingExpiration { get; set; }

        public void Dispose() => _owner.Entries[_key] = (Value, AbsoluteExpirationRelativeToNow);
    }
}
