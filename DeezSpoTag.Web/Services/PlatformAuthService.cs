using System.Text.Json;
using System.Text.Json.Nodes;
using DeezSpoTag.Services.Security;
using DeezSpoTag.Services.Utils;
using Microsoft.AspNetCore.DataProtection;

namespace DeezSpoTag.Web.Services;

public class YTMusicAuth
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? RefreshToken { get; set; }
    public string? AccessToken { get; set; }
    public DateTimeOffset? AccessTokenExpiresAtUtc { get; set; }
    public string? TokenUrl { get; set; }
    public string? ChannelId { get; set; }
    public string? DisplayName { get; set; }
    public string? AvatarUrl { get; set; }
    public bool? CredentialsValid { get; set; }
}

public class PlatformAuthState
{
    public YTMusicAuth? YTMusic { get; set; }

    public SpotifyConfig? Spotify { get; set; }
    public DiscogsAuth? Discogs { get; set; }
    public LastFmAuth? LastFm { get; set; }
    public BpmSupremeAuth? BpmSupreme { get; set; }
    public PlexAuth? Plex { get; set; }
    public JellyfinAuth? Jellyfin { get; set; }
    public NavidromeAuth? Navidrome { get; set; }
    public AppleMusicAuth? AppleMusic { get; set; }
    public QobuzAuth? Qobuz { get; set; }
    public TidalAuth? Tidal { get; set; }
    public AmazonMusicAuth? AmazonMusic { get; set; }
    public SoulseekAuth? Soulseek { get; set; }

    /// <summary>
    ///     SoundCloud is optional. Public tracks resolve and download without it; a saved token only adds
    ///     accessible private tracks and the advertised Go+ hq stream.
    /// </summary>
    public SoundCloudAuth? SoundCloud { get; set; }
    public BoomplayAuth? Boomplay { get; set; }
    public BeatportAuth? Beatport { get; set; }
}

public class SpotifyConfig
{
    public string? ActiveAccount { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public List<SpotifyAccount> Accounts { get; set; } = new();
    public string? WebPlayerSpDc { get; set; }
    public string? WebPlayerUserAgent { get; set; }
}

public class SpotifyAccount
{
    public string Name { get; set; } = string.Empty;
    public string? Region { get; set; }
    public string? BlobPath { get; set; }
    public string? LibrespotBlobPath { get; set; }
    public string? WebPlayerBlobPath { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public class DiscogsAuth
{
    public string? Token { get; set; }
    public string? Username { get; set; }
    public string? AvatarUrl { get; set; }
    public string? Location { get; set; }
}

public class LastFmAuth
{
    public string? ApiKey { get; set; }
    public string? Username { get; set; }
}

public class BpmSupremeAuth
{
    public string? Email { get; set; }
    public string? Password { get; set; }
    public string? Library { get; set; }
}

public class PlexAuth
{
    public string? Url { get; set; }
    public string? Token { get; set; }
    public string? ServerName { get; set; }
    public string? MachineIdentifier { get; set; }
    public string? Version { get; set; }
    public string? Username { get; set; }
    public string? AvatarUrl { get; set; }
}

public class JellyfinAuth
{
    public string? Url { get; set; }
    public string? ApiKey { get; set; }
    public string? Username { get; set; }
    public string? UserId { get; set; }
    public string? ServerName { get; set; }
    public string? Version { get; set; }
    public string? AvatarUrl { get; set; }
}

public class NavidromeAuth
{
    public string? Url { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? ServerName { get; set; }
    public string? Version { get; set; }
}

public class AppleMusicAuth
{
    public string? Email { get; set; }
    public string? MediaUserToken { get; set; }
    public string? AuthorizationToken { get; set; }
    public bool SessionReady { get; set; }
    public DateTimeOffset? SessionLoggedInAt { get; set; }
}

public class QobuzAuth
{
    public string? AppId { get; set; }
    public string? AuthToken { get; set; }
    public string? AppSecret { get; set; }
    public string? UserId { get; set; }
    public string? DisplayName { get; set; }
    public string? Country { get; set; }
    public string? Zone { get; set; }
    public string? CredentialLabel { get; set; }
    public string? SubscriptionOffer { get; set; }
    public bool? AuthTokenValid { get; set; }
    public DateTimeOffset? AccountRefreshedAt { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DownloadSecret { get; set; }
}

public class TidalAuth
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? AccessToken { get; set; }
    public string? RefreshToken { get; set; }
    public string? UserId { get; set; }
    public string? CountryCode { get; set; }
    public bool? CredentialsValid { get; set; }
    public DateTimeOffset? ValidatedAt { get; set; }
}

public class AmazonMusicAuth
{
    public string? Host { get; set; }
    public string? Locale { get; set; }
    public string? Cookie { get; set; }
    public DateTimeOffset? SavedAt { get; set; }
}

public class SoulseekAuth
{
    public string? BaseUrl { get; set; }
    public string? ApiKey { get; set; }
    public string? Username { get; set; }
    public bool? ConnectionValid { get; set; }
    public string? LastStatus { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? CheckedAt { get; set; }
}

/// <summary>
///     The saved SoundCloud OAuth token and its last validation state.
/// </summary>
/// <remarks>
///     The token is never returned by the public auth API or written to a log. Only the connection state is
///     exposed, which is what the login UI renders.
/// </remarks>
public class SoundCloudAuth
{
    /// <summary>Gets or sets the OAuth token. Protected at rest and never exposed publicly.</summary>
    public string? OAuthToken { get; set; }

    /// <summary>Gets or sets whether the last validation succeeded.</summary>
    public bool? CredentialsValid { get; set; }

    /// <summary>Gets or sets the last connection state, matching the other platforms' vocabulary.</summary>
    public string? LastStatus { get; set; }

    /// <summary>Gets or sets a safe message from the last check.</summary>
    public string? LastError { get; set; }

    /// <summary>Gets or sets when the token was last checked.</summary>
    public DateTimeOffset? CheckedAt { get; set; }
}

public class BoomplayAuth
{
    public string? Cookie { get; set; }
    public string? UserAgent { get; set; }

    /// <summary>
    /// Validity of the ORIGINAL logged-in session (the saved browser cookie). Only the
    /// explicit save/validation flow and disconnect manage this flag — Cloudflare
    /// challenges must never touch it.
    /// </summary>
    public bool? SessionValid { get; set; }

    /// <summary>
    /// State of the separate Cloudflare/clearance session. A managed challenge on a web
    /// fetch marks THIS flag, never <see cref="SessionValid"/> — the two session types
    /// are independent.
    /// </summary>
    public bool? CloudflareChallenged { get; set; }

    public string? LastStatus { get; set; }
    public DateTimeOffset? SavedAt { get; set; }
}

public sealed class BeatportAuth
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? RedirectUri { get; set; }
    public string? Scope { get; set; }
    public string? AccessToken { get; set; }
    public string? RefreshToken { get; set; }
    public DateTimeOffset? ExpiresAtUtc { get; set; }
}

public class PlatformAuthService
{
    private const string QobuzProtectionPurpose = "DeezSpoTag.PlatformAuth.Qobuz";
    private const string AppleMusicProtectionPurpose = "DeezSpoTag.PlatformAuth.AppleMusic";
    private const string TidalProtectionPurpose = "DeezSpoTag.PlatformAuth.Tidal";
    private const string AmazonMusicProtectionPurpose = "DeezSpoTag.PlatformAuth.AmazonMusic";
    private const string SoulseekProtectionPurpose = "DeezSpoTag.PlatformAuth.Soulseek";

    /// <summary>
    ///     A distinct protection purpose, so a SoundCloud token is encrypted under its own key. Sharing one
    ///     with another platform would mean a change to that platform's key silently invalidating this token.
    /// </summary>
    private const string SoundCloudProtectionPurpose = "DeezSpoTag.PlatformAuth.SoundCloud";
    private const string BoomplayProtectionPurpose = "DeezSpoTag.PlatformAuth.Boomplay";
    private const string NavidromeProtectionPurpose = "DeezSpoTag.PlatformAuth.Navidrome";
    private const string BeatportProtectionPurpose = "DeezSpoTag.PlatformAuth.Beatport";
    private const string SpotifyFileName = "spotify.json";
    private const string DiscogsFileName = "discogs.json";
    private const string LastFmFileName = "lastfm.json";
    private const string BpmSupremeFileName = "bpmsupreme.json";
    private const string PlexFileName = "plex.json";
    private const string JellyfinFileName = "jellyfin.json";
    private const string NavidromeFileName = "navidrome.json";
    private const string YTMusicFileName = "ytmusic.json";
    private const string AppleMusicFileName = "applemusic.json";
    private const string QobuzFileName = "qobuz.json";
    private const string TidalFileName = "tidal.json";
    private const string BeatportFileName = "beatport.json";
    private const string AmazonMusicFileName = "amazonmusic.json";
    private const string SoulseekFileName = "soulseek.json";
    private const string SoundCloudFileName = "soundcloud.json";
    private const string BoomplayFileName = "boomplay.json";
    private const string LegacyAggregateFileName = "platform-auth.json";
    private const string AutotagDirectory = "autotag";
    private const string MissingStatus = "missing";
    private const string PresentStatus = "present";
    private const string LegacyWebDataMarker = "/DeezSpoTag.Web/Data";

    private readonly ILogger<PlatformAuthService> _logger;
    private readonly string _contentRoot;
    private readonly string _dataRoot;
    private readonly string _authDirectory;
    private readonly string _legacyAggregateFilePath;
    private readonly string[] _legacyAggregateFileCandidates;
    private readonly ProtectedCredentialFileStore _qobuzCredentialStore;
    private readonly ProtectedCredentialFileStore _appleMusicCredentialStore;
    private readonly ProtectedCredentialFileStore _tidalCredentialStore;
    private readonly ProtectedCredentialFileStore _beatportCredentialStore;
    private readonly ProtectedCredentialFileStore _amazonMusicCredentialStore;
    private readonly ProtectedCredentialFileStore _soulseekCredentialStore;
    private readonly ProtectedCredentialFileStore _soundCloudCredentialStore;
    private readonly ProtectedCredentialFileStore _boomplayCredentialStore;
    private readonly ProtectedCredentialFileStore _navidromeCredentialStore;
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly object _statusLock = new();
    private string? _lastStatusSignature;
    private readonly record struct AuthStatusSnapshot(
        bool SpotifyConfigured,
        string? SpotifyAccount,
        string? SpotifyWebPlayerBlob,
        bool DiscogsConfigured,
        bool LastFmConfigured,
        bool BpmSupremeConfigured,
        bool PlexConfigured,
        bool JellyfinConfigured,
        bool NavidromeConfigured,
        bool AppleConfigured,
        bool AmazonMusicConfigured,
        bool BoomplayConfigured);
    private readonly record struct AuthStatusLogFields(
        string SpotifyAccount,
        string SpotifyBlob,
        string Discogs,
        string LastFm,
        string BpmSupreme,
        string Plex,
        string Jellyfin,
        string Navidrome,
        string AppleMusic,
        string AmazonMusic,
        string Boomplay);
    private static readonly string[] PlatformFileNames =
    {
        SpotifyFileName,
        DiscogsFileName,
        LastFmFileName,
        BpmSupremeFileName,
        PlexFileName,
        JellyfinFileName,
        NavidromeFileName,
        YTMusicFileName,
        AppleMusicFileName,
        QobuzFileName,
        TidalFileName,
        BeatportFileName,
        AmazonMusicFileName,
        SoulseekFileName,
        SoundCloudFileName,
        BoomplayFileName
    };
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public PlatformAuthService(
        IWebHostEnvironment env,
        ILogger<PlatformAuthService> logger,
        IDataProtectionProvider dataProtectionProvider)
    {
        _logger = logger;
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        _contentRoot = env.ContentRootPath;
        _dataRoot = AppDataPaths.GetDataRoot(env);
        _authDirectory = Path.Join(_dataRoot, AutotagDirectory);
        Directory.CreateDirectory(_authDirectory);
        _legacyAggregateFilePath = Path.Join(_authDirectory, LegacyAggregateFileName);
        _legacyAggregateFileCandidates = BuildLegacyAggregateCandidates();
        _qobuzCredentialStore = new ProtectedCredentialFileStore(
            dataProtectionProvider,
            QobuzProtectionPurpose);
        _appleMusicCredentialStore = new ProtectedCredentialFileStore(
            dataProtectionProvider,
            AppleMusicProtectionPurpose);
        _tidalCredentialStore = new ProtectedCredentialFileStore(
            dataProtectionProvider,
            TidalProtectionPurpose);
        _beatportCredentialStore = new ProtectedCredentialFileStore(dataProtectionProvider, BeatportProtectionPurpose);
        _amazonMusicCredentialStore = new ProtectedCredentialFileStore(
            dataProtectionProvider,
            AmazonMusicProtectionPurpose);
        _soulseekCredentialStore = new ProtectedCredentialFileStore(
            dataProtectionProvider,
            SoulseekProtectionPurpose);
        _soundCloudCredentialStore = new ProtectedCredentialFileStore(
            dataProtectionProvider,
            SoundCloudProtectionPurpose);
        _boomplayCredentialStore = new ProtectedCredentialFileStore(
            dataProtectionProvider,
            BoomplayProtectionPurpose);
        _navidromeCredentialStore = new ProtectedCredentialFileStore(
            dataProtectionProvider,
            NavidromeProtectionPurpose);
    }

    public async Task<PlatformAuthState> LoadAsync()
    {
        await _fileLock.WaitAsync();
        try
        {
            return await LoadNoLockAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load platform auth state");
            return new PlatformAuthState();
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<T> UpdateAsync<T>(Func<PlatformAuthState, T> update)
    {
        ArgumentNullException.ThrowIfNull(update);

        await _fileLock.WaitAsync();
        try
        {
            var state = await LoadNoLockAsync();
            var result = update(state);
            await SaveNoLockAsync(state);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException("Failed to update platform auth state", ex);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task SaveAsync(PlatformAuthState state)
    {
        await _fileLock.WaitAsync();
        try
        {
            await SaveNoLockAsync(state);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException("Failed to save platform auth state", ex);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    private async Task SaveNoLockAsync(PlatformAuthState state)
    {
        await SavePlatformSectionNoLockAsync(SpotifyFileName, state.Spotify);
        await SavePlatformSectionNoLockAsync(DiscogsFileName, state.Discogs);
        await SavePlatformSectionNoLockAsync(LastFmFileName, state.LastFm);
        await SavePlatformSectionNoLockAsync(BpmSupremeFileName, state.BpmSupreme);
        await SavePlatformSectionNoLockAsync(PlexFileName, state.Plex);
        await SavePlatformSectionNoLockAsync(JellyfinFileName, state.Jellyfin);
        await SaveNavidromeNoLockAsync(state.Navidrome);
        await SaveYTMusicNoLockAsync(state.YTMusic);
        await SaveAppleMusicNoLockAsync(state.AppleMusic);
        await SaveQobuzNoLockAsync(state.Qobuz);
        await SaveTidalNoLockAsync(state.Tidal);
        await SaveBeatportNoLockAsync(state.Beatport);
        await SaveAmazonMusicNoLockAsync(state.AmazonMusic);
        await SaveSoulseekNoLockAsync(state.Soulseek);
        await SaveSoundCloudNoLockAsync(state.SoundCloud);
        await SaveBoomplayNoLockAsync(state.Boomplay);
        TryRetireLegacyAggregateStateNoLock();
        LogAuthStatus(state);
    }

    private async Task<PlatformAuthState> LoadNoLockAsync()
    {
        await TryMigrateLegacyAuthStateNoLockAsync();

        var state = new PlatformAuthState
        {
            Spotify = await LoadPlatformSectionNoLockAsync<SpotifyConfig>(SpotifyFileName),
            Discogs = await LoadPlatformSectionNoLockAsync<DiscogsAuth>(DiscogsFileName),
            LastFm = await LoadPlatformSectionNoLockAsync<LastFmAuth>(LastFmFileName),
            BpmSupreme = await LoadPlatformSectionNoLockAsync<BpmSupremeAuth>(BpmSupremeFileName),
            Plex = await LoadPlatformSectionNoLockAsync<PlexAuth>(PlexFileName),
            Jellyfin = await LoadPlatformSectionNoLockAsync<JellyfinAuth>(JellyfinFileName),
            Navidrome = await LoadNavidromeNoLockAsync(),
            YTMusic = await LoadYTMusicNoLockAsync(),
            AppleMusic = await LoadAppleMusicNoLockAsync(),
            Qobuz = await LoadQobuzNoLockAsync(),
            Tidal = await LoadTidalNoLockAsync(),
            Beatport = await LoadBeatportNoLockAsync(),
            AmazonMusic = await LoadAmazonMusicNoLockAsync(),
            Soulseek = await LoadSoulseekNoLockAsync(),
            SoundCloud = await LoadSoundCloudNoLockAsync(),
            Boomplay = await LoadBoomplayNoLockAsync()
        };

        if (NormalizeSpotifyBlobPaths(state))
        {
            await SaveNoLockAsync(state);
        }

        LogAuthStatus(state);
        return state;
    }

    private async Task<T?> LoadPlatformSectionNoLockAsync<T>(string fileName)
        where T : class
    {
        return await LoadJsonFileNoLockAsync<T>(GetPlatformFilePath(fileName));
    }

    private async Task<AppleMusicAuth?> LoadAppleMusicNoLockAsync()
    {
        var path = GetPlatformFilePath(AppleMusicFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var gate = CredentialFileLock.For(path);
            await gate.WaitAsync();
            try
            {
                var json = await _appleMusicCredentialStore.ReadTextAndMigrateAsync(path);
                HardenCredentialFilePermissions(path, "Apple Music");
                if (string.IsNullOrWhiteSpace(json))
                {
                    _logger.LogWarning("Apple Music auth section is empty at {Path}", path);
                    return null;
                }

                return DeserializeAppleMusicAuth(json);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (JsonException ex)
        {
            MoveCorruptAuthFileNoLock(path, ex);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load protected Apple Music auth section from {Path}", path);
            return null;
        }
    }

    /// <summary>
    /// Reads the native session fields, accepting the legacy external-wrapper
    /// key names once so existing credential files keep their signed-in state.
    /// The next save rewrites only the native names.
    /// </summary>
    private AppleMusicAuth? DeserializeAppleMusicAuth(string json)
    {
        var node = JsonNode.Parse(json) as JsonObject;
        if (node is not null)
        {
            if (node["sessionReady"] is null && node["wrapperReady"] is JsonNode legacyReady)
            {
                node.Remove("wrapperReady");
                node["sessionReady"] = legacyReady.DeepClone();
            }

            if (node["sessionLoggedInAt"] is null && node["wrapperLoggedInAt"] is JsonNode legacyLoggedInAt)
            {
                node.Remove("wrapperLoggedInAt");
                node["sessionLoggedInAt"] = legacyLoggedInAt.DeepClone();
            }
        }

        return node?.Deserialize<AppleMusicAuth>(_jsonOptions);
    }

    private async Task SaveAppleMusicNoLockAsync(AppleMusicAuth? auth)
    {
        var path = GetPlatformFilePath(AppleMusicFileName);
        if (auth is null)
        {
            TryDeletePlatformSectionNoLock(path);
            return;
        }

        var gate = CredentialFileLock.For(path);
        await gate.WaitAsync();
        try
        {
            await _appleMusicCredentialStore.WriteTextAsync(path, JsonSerializer.Serialize(auth, _jsonOptions));
            HardenCredentialFilePermissions(path, "Apple Music");
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<QobuzAuth?> LoadQobuzNoLockAsync()
    {
        var path = GetPlatformFilePath(QobuzFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var json = await _qobuzCredentialStore.ReadTextAndMigrateAsync(path);
            HardenQobuzCredentialFilePermissions(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                _logger.LogWarning("Qobuz auth section is empty at {Path}", path);
                return null;
            }

            return JsonSerializer.Deserialize<QobuzAuth>(json, _jsonOptions);
        }
        catch (JsonException ex)
        {
            MoveCorruptAuthFileNoLock(path, ex);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load protected Qobuz auth section from {Path}", path);
            return null;
        }
    }

    private async Task SaveQobuzNoLockAsync(QobuzAuth? auth)
    {
        var path = GetPlatformFilePath(QobuzFileName);
        if (auth is null)
        {
            TryDeletePlatformSectionNoLock(path);
            return;
        }

        var json = JsonSerializer.Serialize(auth, _jsonOptions);
        await _qobuzCredentialStore.WriteTextAsync(path, json);
        HardenQobuzCredentialFilePermissions(path);
    }

    private async Task<TidalAuth?> LoadTidalNoLockAsync()
    {
        var path = GetPlatformFilePath(TidalFileName);
        if (!File.Exists(path)) return null;

        try
        {
            var json = await _tidalCredentialStore.ReadTextAndMigrateAsync(path);
            HardenCredentialFilePermissions(path, "Tidal");
            return string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize<TidalAuth>(json, _jsonOptions);
        }
        catch (JsonException ex)
        {
            MoveCorruptAuthFileNoLock(path, ex);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load protected Tidal auth section from {Path}", path);
            return null;
        }
    }

    private async Task SaveTidalNoLockAsync(TidalAuth? auth)
    {
        var path = GetPlatformFilePath(TidalFileName);
        if (auth is null)
        {
            TryDeletePlatformSectionNoLock(path);
            return;
        }

        await _tidalCredentialStore.WriteTextAsync(path, JsonSerializer.Serialize(auth, _jsonOptions));
        HardenCredentialFilePermissions(path, "Tidal");
    }

    private async Task<BeatportAuth?> LoadBeatportNoLockAsync()
    {
        var path = GetPlatformFilePath(BeatportFileName);
        if (!File.Exists(path)) return null;
        try
        {
            var json = await _beatportCredentialStore.ReadTextAndMigrateAsync(path);
            HardenCredentialFilePermissions(path, "Beatport");
            return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<BeatportAuth>(json, _jsonOptions);
        }
        catch (JsonException ex) { MoveCorruptAuthFileNoLock(path, ex); return null; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { _logger.LogWarning(ex, "Failed to load protected Beatport auth section from {Path}", path); return null; }
    }

    private async Task SaveBeatportNoLockAsync(BeatportAuth? auth)
    {
        var path = GetPlatformFilePath(BeatportFileName);
        if (auth is null) { TryDeletePlatformSectionNoLock(path); return; }
        await _beatportCredentialStore.WriteTextAsync(path, JsonSerializer.Serialize(auth, _jsonOptions));
        HardenCredentialFilePermissions(path, "Beatport");
    }

    private async Task<AmazonMusicAuth?> LoadAmazonMusicNoLockAsync()
    {
        var path = GetPlatformFilePath(AmazonMusicFileName);
        if (!File.Exists(path)) return null;

        try
        {
            var json = await _amazonMusicCredentialStore.ReadTextAndMigrateAsync(path);
            HardenCredentialFilePermissions(path, "Amazon Music");
            return string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize<AmazonMusicAuth>(json, _jsonOptions);
        }
        catch (JsonException ex)
        {
            MoveCorruptAuthFileNoLock(path, ex);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load protected Amazon Music auth section from {Path}", path);
            return null;
        }
    }

    private async Task SaveAmazonMusicNoLockAsync(AmazonMusicAuth? auth)
    {
        var path = GetPlatformFilePath(AmazonMusicFileName);
        if (auth is null)
        {
            TryDeletePlatformSectionNoLock(path);
            return;
        }

        await _amazonMusicCredentialStore.WriteTextAsync(path, JsonSerializer.Serialize(auth, _jsonOptions));
        HardenCredentialFilePermissions(path, "Amazon Music");
    }

    private async Task<SoulseekAuth?> LoadSoulseekNoLockAsync()
    {
        var path = GetPlatformFilePath(SoulseekFileName);
        if (!File.Exists(path)) return null;

        try
        {
            var json = await _soulseekCredentialStore.ReadTextAndMigrateAsync(path);
            HardenCredentialFilePermissions(path, "Soulseek");
            return string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize<SoulseekAuth>(json, _jsonOptions);
        }
        catch (JsonException ex)
        {
            MoveCorruptAuthFileNoLock(path, ex);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load protected Soulseek auth section from {Path}", path);
            return null;
        }
    }

    private async Task SaveSoulseekNoLockAsync(SoulseekAuth? auth)
    {
        var path = GetPlatformFilePath(SoulseekFileName);
        if (auth is null)
        {
            TryDeletePlatformSectionNoLock(path);
            return;
        }

        await _soulseekCredentialStore.WriteTextAsync(path, JsonSerializer.Serialize(auth, _jsonOptions));
        HardenCredentialFilePermissions(path, "Soulseek");
    }

    private async Task<SoundCloudAuth?> LoadSoundCloudNoLockAsync()
    {
        var path = GetPlatformFilePath(SoundCloudFileName);
        if (!File.Exists(path)) return null;

        try
        {
            var json = await _soundCloudCredentialStore.ReadTextAndMigrateAsync(path);
            HardenCredentialFilePermissions(path, "SoundCloud");
            return string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize<SoundCloudAuth>(json, _jsonOptions);
        }
        catch (JsonException ex)
        {
            MoveCorruptAuthFileNoLock(path, ex);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The path is logged but never the contents: a failure here must not print the token.
            _logger.LogWarning(ex, "Failed to load protected SoundCloud auth section from {Path}", path);
            return null;
        }
    }

    /// <summary>
    ///     Saves the SoundCloud section, preserving an existing token when the replacement is blank.
    /// </summary>
    /// <remarks>
    ///     A status-only save arrives from the connection check with no token in the body. Writing that blank
    ///     over the stored token would silently disconnect a working account, so an empty replacement is
    ///     treated as "keep what is saved" rather than "clear it". Clearing is an explicit delete instead.
    /// </remarks>
    private async Task SaveSoundCloudNoLockAsync(SoundCloudAuth? auth)
    {
        var path = GetPlatformFilePath(SoundCloudFileName);
        if (auth is null)
        {
            TryDeletePlatformSectionNoLock(path);
            return;
        }

        if (string.IsNullOrWhiteSpace(auth.OAuthToken))
        {
            var existing = await LoadSoundCloudNoLockAsync();
            if (!string.IsNullOrWhiteSpace(existing?.OAuthToken))
            {
                auth.OAuthToken = existing.OAuthToken;
            }
            else
            {
                // Nothing saved and nothing supplied: there is no state worth persisting.
                TryDeletePlatformSectionNoLock(path);
                return;
            }
        }

        await _soundCloudCredentialStore.WriteTextAsync(path, JsonSerializer.Serialize(auth, _jsonOptions));
        HardenCredentialFilePermissions(path, "SoundCloud");
    }

    private async Task<BoomplayAuth?> LoadBoomplayNoLockAsync()
    {
        var path = GetPlatformFilePath(BoomplayFileName);
        if (!File.Exists(path)) return null;

        try
        {
            var json = await _boomplayCredentialStore.ReadTextAndMigrateAsync(path);
            HardenCredentialFilePermissions(path, "Boomplay");
            return string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize<BoomplayAuth>(json, _jsonOptions);
        }
        catch (JsonException ex)
        {
            MoveCorruptAuthFileNoLock(path, ex);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load protected Boomplay auth section from {Path}", path);
            return null;
        }
    }

    private async Task SaveBoomplayNoLockAsync(BoomplayAuth? auth)
    {
        var path = GetPlatformFilePath(BoomplayFileName);
        if (auth is null)
        {
            TryDeletePlatformSectionNoLock(path);
            return;
        }

        await _boomplayCredentialStore.WriteTextAsync(path, JsonSerializer.Serialize(auth, _jsonOptions));
        HardenCredentialFilePermissions(path, "Boomplay");
    }

    private async Task<NavidromeAuth?> LoadNavidromeNoLockAsync()
    {
        var path = GetPlatformFilePath(NavidromeFileName);
        if (!File.Exists(path)) return null;

        try
        {
            var json = await _navidromeCredentialStore.ReadTextAndMigrateAsync(path);
            HardenCredentialFilePermissions(path, "Navidrome");
            return string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize<NavidromeAuth>(json, _jsonOptions);
        }
        catch (JsonException ex)
        {
            MoveCorruptAuthFileNoLock(path, ex);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load protected Navidrome auth section from {Path}", path);
            return null;
        }
    }

    private async Task SaveNavidromeNoLockAsync(NavidromeAuth? auth)
    {
        var path = GetPlatformFilePath(NavidromeFileName);
        if (auth is null)
        {
            TryDeletePlatformSectionNoLock(path);
            return;
        }

        await _navidromeCredentialStore.WriteTextAsync(path, JsonSerializer.Serialize(auth, _jsonOptions));
        HardenCredentialFilePermissions(path, "Navidrome");
    }

    /// <summary>
    /// YouTube Music holds an OAuth client secret and a refresh token, so it is stored through
    /// the protected credential file store rather than the plain section writer.
    /// </summary>
    private async Task<YTMusicAuth?> LoadYTMusicNoLockAsync()
    {
        var path = GetPlatformFilePath(YTMusicFileName);
        if (!File.Exists(path)) return null;

        try
        {
            var json = await _navidromeCredentialStore.ReadTextAndMigrateAsync(path);
            HardenCredentialFilePermissions(path, "YouTube Music");
            return string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize<YTMusicAuth>(json, _jsonOptions);
        }
        catch (JsonException ex)
        {
            MoveCorruptAuthFileNoLock(path, ex);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load protected YouTube Music auth section from {Path}", path);
            return null;
        }
    }

    private async Task SaveYTMusicNoLockAsync(YTMusicAuth? auth)
    {
        var path = GetPlatformFilePath(YTMusicFileName);
        if (auth is null)
        {
            TryDeletePlatformSectionNoLock(path);
            return;
        }

        await _navidromeCredentialStore.WriteTextAsync(path, JsonSerializer.Serialize(auth, _jsonOptions));
        HardenCredentialFilePermissions(path, "YouTube Music");
    }

    private void HardenQobuzCredentialFilePermissions(string path)
        => HardenCredentialFilePermissions(path, "Qobuz");

    private void HardenCredentialFilePermissions(string path, string platform)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path))
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to restrict {Platform} credential file permissions at {Path}", platform, path);
        }
    }

    private async Task<T?> LoadJsonFileNoLockAsync<T>(string path)
        where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                _logger.LogWarning("Platform auth section is empty at {Path}", path);
                return null;
            }

            return JsonSerializer.Deserialize<T>(json, _jsonOptions);
        }
        catch (JsonException ex)
        {
            MoveCorruptAuthFileNoLock(path, ex);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load platform auth section from {Path}", path);
            return null;
        }
    }

    private async Task SavePlatformSectionNoLockAsync<T>(string fileName, T? section)
        where T : class
    {
        var path = GetPlatformFilePath(fileName);
        if (section is null)
        {
            TryDeletePlatformSectionNoLock(path);
            return;
        }

        var json = JsonSerializer.Serialize(section, _jsonOptions);
        var tempPath = $"{path}.tmp";
        await File.WriteAllTextAsync(tempPath, json);
        File.Move(tempPath, path, overwrite: true);
    }

    private void TryDeletePlatformSectionNoLock(string path)
    {
        var fileName = Path.GetFileName(path);
        var copies = string.IsNullOrWhiteSpace(fileName)
            ? new[] { path }
            : AppDataPathResolver.GetLegacyAuthSectionCopies(_dataRoot, _contentRoot, fileName);

        foreach (var copy in copies.Prepend(path).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            TryDeleteAuthFileNoLock(copy);
        }
    }

    private void TryDeleteAuthFileNoLock(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to delete platform auth section at {Path}", path);
        }
    }

    private void MoveCorruptAuthFileNoLock(string path, JsonException ex)
    {
        var backupPath = $"{path}.bad-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
        try
        {
            File.Move(path, backupPath, overwrite: true);
            _logger.LogWarning(ex, "Platform auth section was invalid JSON. Moved to {BackupPath}", backupPath);
        }
        catch (Exception moveEx) when (moveEx is not OperationCanceledException)
        {
            _logger.LogWarning(moveEx, "Failed to move invalid platform auth section at {Path}", path);
        }
    }

    private async Task TryMigrateLegacyAuthStateNoLockAsync()
    {
        if (HasAnyPlatformFilesNoLock())
        {
            TryRetireLegacyAggregateStateNoLock();
            return;
        }

        foreach (var candidate in _legacyAggregateFileCandidates)
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            PlatformAuthState? legacyState;
            try
            {
                var json = await File.ReadAllTextAsync(candidate);
                if (string.IsNullOrWhiteSpace(json))
                {
                    continue;
                }

                legacyState = JsonSerializer.Deserialize<PlatformAuthState>(json, _jsonOptions);
                if (legacyState is null)
                {
                    continue;
                }
            }
            catch (JsonException ex)
            {
                MoveCorruptAuthFileNoLock(candidate, ex);
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed migrating legacy platform auth state from {LegacyPath}.", candidate);
                continue;
            }

            await SaveNoLockAsync(legacyState);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Migrated platform auth state from legacy aggregate {LegacyPath} into dedicated platform auth files under {CurrentPath}.",
                    candidate,
                    _authDirectory);
            }
            return;
        }
    }

    private string[] BuildLegacyAggregateCandidates()
    {
        var candidates = new[]
        {
            _legacyAggregateFilePath,
            Path.Join(_dataRoot, "deezspotag", AutotagDirectory, LegacyAggregateFileName),
            Path.Join(_contentRoot, "Data", "deezspotag", AutotagDirectory, LegacyAggregateFileName),
            Path.Join(_contentRoot, "Data", AutotagDirectory, LegacyAggregateFileName)
        };

        return candidates
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private bool HasAnyPlatformFilesNoLock()
    {
        return GetPlatformFileNames()
            .Select(GetPlatformFilePath)
            .Any(File.Exists);
    }

    private void TryRetireLegacyAggregateStateNoLock()
    {
        if (!HasAnyPlatformFilesNoLock())
        {
            return;
        }

        foreach (var candidate in _legacyAggregateFileCandidates)
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            try
            {
                var retiredPath = $"{candidate}.retired-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
                File.Move(candidate, retiredPath, overwrite: true);
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation(
                        "Retired legacy aggregate platform auth file at {LegacyPath}. Backup: {RetiredPath}",
                        candidate,
                        retiredPath);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed retiring legacy aggregate platform auth file at {LegacyPath}.", candidate);
            }
        }
    }

    private static string[] GetPlatformFileNames() => PlatformFileNames;

    private string GetPlatformFilePath(string fileName)
    {
        return Path.Join(_authDirectory, fileName);
    }

    private void LogAuthStatus(PlatformAuthState state)
    {
        var snapshot = BuildAuthStatusSnapshot(state);
        var signature = BuildAuthStatusSignature(snapshot);
        var logFields = BuildAuthStatusLogFields(snapshot);

        lock (_statusLock)
        {
            if (string.Equals(signature, _lastStatusSignature, StringComparison.Ordinal))
            {
                return;
            }

            _lastStatusSignature = signature;
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Auth status: SpotifyAccount={SpotifyAccount} SpotifyBlob={SpotifyBlob} Discogs={Discogs} LastFm={LastFm} BpmSupreme={BpmSupreme} Plex={Plex} Jellyfin={Jellyfin} Navidrome={Navidrome} AppleMusic={AppleMusic} AmazonMusic={AmazonMusic} Boomplay={Boomplay}",
                logFields.SpotifyAccount,
                logFields.SpotifyBlob,
                logFields.Discogs,
                logFields.LastFm,
                logFields.BpmSupreme,
                logFields.Plex,
                logFields.Jellyfin,
                logFields.Navidrome,
                logFields.AppleMusic,
                logFields.AmazonMusic,
                logFields.Boomplay);
        }
    }

    private static AuthStatusSnapshot BuildAuthStatusSnapshot(PlatformAuthState state)
    {
        var spotifyAccount = state.Spotify?.ActiveAccount;
        var spotifyWebPlayerBlob = state.Spotify?.Accounts
            .FirstOrDefault(a => a.Name.Equals(spotifyAccount ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            ?.WebPlayerBlobPath;

        return new AuthStatusSnapshot(
            IsSpotifyConfigured(state.Spotify),
            spotifyAccount,
            spotifyWebPlayerBlob,
            !string.IsNullOrWhiteSpace(state.Discogs?.Token),
            !string.IsNullOrWhiteSpace(state.LastFm?.ApiKey),
            IsBpmSupremeConfigured(state.BpmSupreme),
            IsPlexConfigured(state.Plex),
            IsJellyfinConfigured(state.Jellyfin),
            IsNavidromeConfigured(state.Navidrome),
            state.AppleMusic?.SessionReady == true,
            IsAmazonMusicConfigured(state.AmazonMusic),
            IsBoomplayConfigured(state.Boomplay));
    }

    private static string BuildAuthStatusSignature(AuthStatusSnapshot snapshot)
    {
        return
            $"SpotifyApi:{(snapshot.SpotifyConfigured ? "configured" : MissingStatus)}|" +
            $"SpotifyAccount:{(string.IsNullOrWhiteSpace(snapshot.SpotifyAccount) ? MissingStatus : snapshot.SpotifyAccount)}|" +
            $"SpotifyBlob:{(string.IsNullOrWhiteSpace(snapshot.SpotifyWebPlayerBlob) ? MissingStatus : PresentStatus)}|" +
            $"Discogs:{(snapshot.DiscogsConfigured ? PresentStatus : MissingStatus)}|" +
            $"LastFm:{(snapshot.LastFmConfigured ? PresentStatus : MissingStatus)}|" +
            $"BpmSupreme:{(snapshot.BpmSupremeConfigured ? PresentStatus : MissingStatus)}|" +
            $"Plex:{(snapshot.PlexConfigured ? PresentStatus : MissingStatus)}|" +
            $"Jellyfin:{(snapshot.JellyfinConfigured ? PresentStatus : MissingStatus)}|" +
            $"Navidrome:{(snapshot.NavidromeConfigured ? PresentStatus : MissingStatus)}|" +
            $"AppleMusic:{(snapshot.AppleConfigured ? "ready" : MissingStatus)}|" +
            $"AmazonMusic:{(snapshot.AmazonMusicConfigured ? PresentStatus : MissingStatus)}|" +
            $"Boomplay:{(snapshot.BoomplayConfigured ? PresentStatus : MissingStatus)}";
    }

    private static AuthStatusLogFields BuildAuthStatusLogFields(AuthStatusSnapshot snapshot)
    {
        return new AuthStatusLogFields(
            SpotifyAccount: ResolveStatus(snapshot.SpotifyAccount),
            SpotifyBlob: ResolveStatus(snapshot.SpotifyWebPlayerBlob),
            Discogs: ResolveStatus(snapshot.DiscogsConfigured),
            LastFm: ResolveStatus(snapshot.LastFmConfigured),
            BpmSupreme: ResolveStatus(snapshot.BpmSupremeConfigured),
            Plex: ResolveStatus(snapshot.PlexConfigured),
            Jellyfin: ResolveStatus(snapshot.JellyfinConfigured),
            Navidrome: ResolveStatus(snapshot.NavidromeConfigured),
            AppleMusic: snapshot.AppleConfigured ? "ready" : MissingStatus,
            AmazonMusic: ResolveStatus(snapshot.AmazonMusicConfigured),
            Boomplay: ResolveStatus(snapshot.BoomplayConfigured));
    }

    private static string ResolveStatus(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? MissingStatus : PresentStatus;
    }

    private static string ResolveStatus(bool configured)
    {
        return configured ? PresentStatus : MissingStatus;
    }

    private static bool IsSpotifyConfigured(SpotifyConfig? spotify)
    {
        return spotify != null
               && !string.IsNullOrWhiteSpace(spotify.ClientId)
               && !string.IsNullOrWhiteSpace(spotify.ClientSecret);
    }

    private static bool IsBpmSupremeConfigured(BpmSupremeAuth? bpmSupreme)
    {
        return bpmSupreme != null
               && !string.IsNullOrWhiteSpace(bpmSupreme.Email)
               && !string.IsNullOrWhiteSpace(bpmSupreme.Password);
    }

    private static bool IsPlexConfigured(PlexAuth? plex)
    {
        return plex != null
               && !string.IsNullOrWhiteSpace(plex.Token)
               && !string.IsNullOrWhiteSpace(plex.Url);
    }

    private static bool IsJellyfinConfigured(JellyfinAuth? jellyfin)
    {
        return jellyfin != null
               && !string.IsNullOrWhiteSpace(jellyfin.ApiKey)
               && !string.IsNullOrWhiteSpace(jellyfin.Url);
    }

    private static bool IsNavidromeConfigured(NavidromeAuth? navidrome)
    {
        return navidrome != null
               && !string.IsNullOrWhiteSpace(navidrome.Url)
               && !string.IsNullOrWhiteSpace(navidrome.Username)
               && !string.IsNullOrWhiteSpace(navidrome.Password);
    }

    private static bool IsBoomplayConfigured(BoomplayAuth? boomplay)
    {
        return boomplay != null
               && !string.IsNullOrWhiteSpace(boomplay.Cookie);
    }

    private static bool IsAmazonMusicConfigured(AmazonMusicAuth? amazonMusic)
    {
        return amazonMusic != null
               && (!string.IsNullOrWhiteSpace(amazonMusic.Host)
                   || !string.IsNullOrWhiteSpace(amazonMusic.Cookie));
    }

    private bool NormalizeSpotifyBlobPaths(PlatformAuthState state)
    {
        var accounts = state.Spotify?.Accounts;
        if (accounts is not { Count: > 0 })
        {
            return false;
        }

        var blobRoot = Path.Join(_dataRoot, "spotify", "blobs");
        var updated = false;
        foreach (var account in accounts)
        {
            updated |= TryNormalizeSpotifyAccountBlobPath(account, blobRoot);
            updated |= TryClassifySpotifyAccountBlobPaths(account);
        }

        return updated;
    }

    private bool TryNormalizeSpotifyAccountBlobPath(SpotifyAccount account, string blobRoot)
    {
        var currentPath = account.BlobPath;
        if (string.IsNullOrWhiteSpace(currentPath))
        {
            return false;
        }

        var fileName = Path.GetFileName(currentPath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var candidatePath = Path.Join(blobRoot, fileName);
        if (IsLegacyWebBlobPath(currentPath))
        {
            return TryMigrateLegacySpotifyBlobPath(account, currentPath, candidatePath, blobRoot);
        }

        if (File.Exists(currentPath) || !File.Exists(candidatePath))
        {
            return false;
        }

        account.BlobPath = candidatePath;
        return true;
    }

    private static bool TryClassifySpotifyAccountBlobPaths(SpotifyAccount account)
    {
        var updated = false;
        if (string.IsNullOrWhiteSpace(account.BlobPath))
        {
            return false;
        }

        if (LooksLikeWebPlayerBlobPath(account.BlobPath))
        {
            if (!string.Equals(account.WebPlayerBlobPath, account.BlobPath, StringComparison.Ordinal))
            {
                account.WebPlayerBlobPath = account.BlobPath;
                updated = true;
            }
        }
        else
        {
            if (!string.Equals(account.LibrespotBlobPath, account.BlobPath, StringComparison.Ordinal))
            {
                account.LibrespotBlobPath = account.BlobPath;
                updated = true;
            }
        }

        return updated;
    }

    private static bool LooksLikeWebPlayerBlobPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var fileName = Path.GetFileName(path);
        return fileName.EndsWith(".web.json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLegacyWebBlobPath(string path)
    {
        var normalizedPath = path.Replace('\\', '/');
        return normalizedPath.Contains(LegacyWebDataMarker, StringComparison.OrdinalIgnoreCase);
    }

    private bool TryMigrateLegacySpotifyBlobPath(
        SpotifyAccount account,
        string currentPath,
        string candidatePath,
        string blobRoot)
    {
        Directory.CreateDirectory(blobRoot);
        if (!File.Exists(candidatePath) && File.Exists(currentPath))
        {
            try
            {
                File.Copy(currentPath, candidatePath, overwrite: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to migrate Spotify blob from legacy path {Path}", currentPath);
            }
        }

        if (!File.Exists(candidatePath))
        {
            return false;
        }

        account.BlobPath = candidatePath;
        return true;
    }

}
