using System.Collections.Concurrent;

namespace DeezSpoTag.Services.Security;

/// <summary>
/// Process-wide gate per credential file. The settings service and the
/// platform-auth service both read and write applemusic.json with different
/// primary locks, so without a shared gate one writer can interleave with the
/// other and lose a token. Async callers must await the gate; synchronous
/// callers may block on it.
/// </summary>
public static class CredentialFileLock
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    public static SemaphoreSlim For(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var key = Path.GetFullPath(path);
        return Gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
    }
}
