// Native Apple account state located under DeezSpoTag's canonical data
// root (shared by the Web and Workers processes). Ported counterpart pieces
// live in this folder; see LICENSE.amcore-hiro-go.txt in the sibling
// FairPlay directory for the upstream license text.

using DeezSpoTag.Services.Utils;

namespace DeezSpoTag.Services.Download.Apple.Account;

/// <summary>
/// Resolves and opens the in-process native Apple account state
/// (device.json, session.json, fps_cert.der) stored under the app data root.
/// </summary>
public static class AppleNativeAccountSessionLoader
{
    private static readonly object CacheLock = new();
    private static AppleNativeAccountClient? CachedClient;
    private static string? CachedStateDir;

    /// <summary>Returns the native Apple account state directory.</summary>
    public static string ResolveStateDir()
    {
        try
        {
            var root = AppDataPathResolver.ResolveDataRootOrDefault(
                AppDataPathResolver.GetDefaultWorkersDataDir());
            return Path.Combine(root, "apple-music", "account");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var configured = Environment.GetEnvironmentVariable(AppDataPathResolver.DataDirEnvVar);
            if (!string.IsNullOrWhiteSpace(configured))
            {
                return Path.Combine(configured.Trim(), "apple-music", "account");
            }

            return Path.GetFullPath(Path.Join("DeezSpoTag.Workers", "Data", "apple-music", "account"));
        }
    }

    /// <summary>Reports whether native device profile and session files exist.</summary>
    public static bool HasNativeSession(string? stateDir = null)
    {
        var directory = stateDir ?? ResolveStateDir();
        return File.Exists(Path.Combine(directory, "device.json"))
            && (File.Exists(Path.Combine(directory, "session.json"))
                || File.Exists(Path.Combine(directory, "store.json")));
    }

    /// <summary>Loads the persisted store session, or null when absent/unreadable.</summary>
    public static AppleAccountStoreSession? TryLoadSession(string? stateDir = null)
    {
        try
        {
            var directory = stateDir ?? ResolveStateDir();
            var sessionPath = Path.Combine(directory, "session.json");
            if (!File.Exists(sessionPath))
            {
                sessionPath = Path.Combine(directory, "store.json");
            }

            return File.Exists(sessionPath)
                ? AppleAccountStoreSession.LoadStoreSession(sessionPath)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Loads the persisted device profile, or null when absent/unreadable.</summary>
    public static AppleAccountDeviceProfile? TryLoadProfile(string? stateDir = null)
    {
        try
        {
            var directory = stateDir ?? ResolveStateDir();
            var profilePath = Path.Combine(directory, "device.json");
            return File.Exists(profilePath)
                ? AppleAccountDeviceProfile.LoadProfile(profilePath)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Opens a native client from the persisted state, or null when not signed in.</summary>
    public static AppleNativeAccountClient? TryOpenClient(HttpClient httpClient, HttpClient? noRedirectClient = null)
    {
        try
        {
            var stateDir = ResolveStateDir();
            return HasNativeSession(stateDir)
                ? AppleNativeAccountClient.OpenStateDir(stateDir, httpClient, noRedirectClient)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Returns the process-cached native client for the current state dir,
    /// or null when not signed in. Callers must not dispose the returned client.
    /// </summary>
    public static AppleNativeAccountClient? GetOrCreateClient(HttpClient httpClient)
    {
        var stateDir = ResolveStateDir();
        lock (CacheLock)
        {
            if (CachedClient is not null && string.Equals(CachedStateDir, stateDir, StringComparison.Ordinal))
            {
                return CachedClient;
            }

            // Do not cache the not-signed-in case: login may complete later
            // in another process (Web) on the same state directory.
            CachedClient = TryOpenClient(httpClient);
            CachedStateDir = stateDir;
            return CachedClient;
        }
    }

    /// <summary>Drops the cached client (after login/logout state changes).</summary>
    public static void InvalidateCachedClient()
    {
        lock (CacheLock)
        {
            CachedClient = null;
            CachedStateDir = null;
        }
    }
}
