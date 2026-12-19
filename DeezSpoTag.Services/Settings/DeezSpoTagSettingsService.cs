
using DeezSpoTag.Core.Diagnostics;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Soulseek;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Security;
using DeezSpoTag.Services.Utils;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Security.Cryptography;

namespace DeezSpoTag.Services.Settings;

/// <summary>
/// DeezSpoTagSettingsService - Ported exactly from deezspotag settings.ts
/// </summary>
public class DeezSpoTagSettingsService : ISettingsService
{
    private const string DeezSpoTagFolderName = "deezspotag";
    private const string ConfigFileName = "config.json";
    private const string AutoTagFolderName = "autotag";
    private const string AppleMusicAuthFileName = "applemusic.json";
    private const string ProfilesFileName = "tagging-profiles.json";
    private const string LegacyProfilesFileName = "profiles.json";
    private const string ContainerDownloadsPath = "/downloads";
    private const string LegacyContainerDownloadsPath = "/data/downloads";
    private const string SyllableLyricsType = "syllable-lyrics";
    private const string TtmlLyricsType = "ttml-lyrics";
    private const string UnsyncedLyricsType = "unsynced-lyrics";
    private const string AppleLyricsProvider = "apple";
    private const string LRCLibLyricsProvider = "lrclib";
    private const int MaxWatchItemsPerRunLimit = 50;
    private const int MaxWatchReleasesPerArtistLimit = 100;
    private const int MaxWatchTracksPerPlaylistCheckLimit = 500;
    private const string WatchAlbumGroup = "album";
    private const string WatchSingleGroup = "single";
    private const string WatchCompilationGroup = "compilation";
    private const string WatchAppearsOnGroup = "appears_on";
    private static readonly IReadOnlyList<string> CanonicalLyricsProviders =
        DeezSpoTag.Services.Download.Utils.LyricsProviderRegistry.DefaultOrder;
    private static readonly string[] CanonicalLyricsTypes = { "lyrics", SyllableLyricsType, TtmlLyricsType, UnsyncedLyricsType };
    private static readonly string[] CanonicalLyricsFormats = { "lrc", "ttml" };
    private static readonly JsonSerializerOptions SettingsDeserializeOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly JsonSerializerOptions SettingsSerializeOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ILogger<DeezSpoTagSettingsService> _logger;
    private readonly string _settingsFilePath;
    private readonly string _configFolder;
    private readonly object _settingsSync = new();
    private readonly object _defaultProfileSync = new();
    private string? _cachedDefaultProfilePath;
    private DateTime _cachedDefaultProfileWriteUtc;
    private TaggingProfile? _cachedDefaultProfile;
    private DateTime? _lastLoggedWriteUtc;
    private string? _lastFixSignature;
    private string? _cachedSettingsJson;
    private DateTime _cachedSettingsWriteUtc;
    private long _cachedSettingsLength = -1;
    private readonly HashSet<string> _loggedFixFields = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Supplies the genre-normalization preferences that Genre Intelligence owns.
    /// Optional, so a caller without a library database can still load settings.
    /// </summary>
    private readonly GenreNormalizationProvider? _genreNormalizationProvider;

    /// <summary>
    /// Protects the Apple Music token file shared with <c>PlatformAuthService</c>.
    /// Optional so tests and callers without Data Protection keep working.
    /// </summary>
    private readonly ProtectedCredentialFileStore? _appleMusicCredentialStore;

    private const string AppleMusicProtectionPurpose = "DeezSpoTag.PlatformAuth.AppleMusic";

    public DeezSpoTagSettingsService(
        ILogger<DeezSpoTagSettingsService> logger,
        GenreNormalizationProvider? genreNormalizationProvider = null,
        IDataProtectionProvider? dataProtectionProvider = null)
    {
        _logger = logger;
        _genreNormalizationProvider = genreNormalizationProvider;
        _appleMusicCredentialStore = dataProtectionProvider is null
            ? null
            : new ProtectedCredentialFileStore(dataProtectionProvider, AppleMusicProtectionPurpose);
        var configRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(configRoot))
        {
            configRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        }
        if (string.IsNullOrWhiteSpace(configRoot))
        {
            configRoot = AppDataPathResolver.ResolveDataRootOrDefault(AppDataPathResolver.GetDefaultWorkersDataDir());
        }
        var configFolder = ResolveConfigFolder(configRoot);
        if (File.Exists(configFolder))
        {
            throw new InvalidOperationException($"Settings directory path '{configFolder}' is a file.");
        }

        _configFolder = configFolder;
        _settingsFilePath = Path.Join(_configFolder, ConfigFileName);

        if (!Directory.Exists(_configFolder))
        {
            Directory.CreateDirectory(_configFolder);
        }

        var dataRoot = Directory.GetParent(_configFolder)?.FullName ?? _configFolder;
        ConsolidateDuplicateConfigFiles(dataRoot, _settingsFilePath);
    }

    private static string ResolveConfigFolder(string configRoot)
    {
        var normalized = (configRoot ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return Path.Join(AppDataPathResolver.ResolveDataRootOrDefault(AppDataPathResolver.GetDefaultWorkersDataDir()), DeezSpoTagFolderName);
        }

        normalized = Path.GetFullPath(normalized);
        while (true)
        {
            var currentLeaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(normalized));
            var parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(normalized))?.FullName;
            if (!currentLeaf.Equals(DeezSpoTagFolderName, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(parent))
            {
                break;
            }

            var parentLeaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(parent));
            if (!parentLeaf.Equals(DeezSpoTagFolderName, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            normalized = parent;
        }

        var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(normalized));
        if (leaf.Equals(DeezSpoTagFolderName, StringComparison.OrdinalIgnoreCase))
        {
            return normalized;
        }

        return Path.Join(normalized, DeezSpoTagFolderName);
    }

    private void ConsolidateDuplicateConfigFiles(string dataRoot, string canonicalSettingsPath)
    {
        try
        {
            var canonicalPath = Path.GetFullPath(canonicalSettingsPath);
            var canonicalFolder = Path.GetDirectoryName(canonicalPath) ?? _configFolder;
            Directory.CreateDirectory(canonicalFolder);

            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Path.GetFullPath(Path.Join(dataRoot, ConfigFileName)),
                Path.GetFullPath(Path.Join(dataRoot, DeezSpoTagFolderName, ConfigFileName)),
                Path.GetFullPath(Path.Join(dataRoot, DeezSpoTagFolderName, DeezSpoTagFolderName, ConfigFileName)),
                Path.GetFullPath(Path.Join(canonicalFolder, DeezSpoTagFolderName, ConfigFileName)),
                Path.GetFullPath(Path.Join(canonicalFolder, DeezSpoTagFolderName, DeezSpoTagFolderName, ConfigFileName))
            };

            candidates.Remove(canonicalPath);

            var existingCandidates = candidates
                .Where(File.Exists)
                .OrderByDescending(path => File.GetLastWriteTimeUtc(path))
                .ToList();

            if (!File.Exists(canonicalPath) && existingCandidates.Count > 0)
            {
                var source = existingCandidates[0];
                if (!LooksLikeDeezSpoTagSettingsFile(source))
                {
                    _logger.LogWarning(
                        "Left unrecognized config file untouched at {SourcePath}; it does not look like a DeezSpoTag settings file",
                        source);
                    return;
                }

                File.Copy(source, canonicalPath, overwrite: false);
                _logger.LogWarning(
                    "Recovered settings from duplicate config path {SourcePath} -> {CanonicalPath}",
                    source,
                    canonicalPath);
            }

            foreach (var duplicatePath in existingCandidates)
            {
                if (string.Equals(duplicatePath, canonicalPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // A shared data root can contain another application's
                // config.json. Never delete a file that is not ours.
                if (!LooksLikeDeezSpoTagSettingsFile(duplicatePath))
                {
                    _logger.LogWarning(
                        "Left unrecognized config file untouched: {DuplicatePath}", duplicatePath);
                    continue;
                }

                var backupPath = duplicatePath + ".duplicate-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + ".bak";
                File.Move(duplicatePath, backupPath, overwrite: false);
                _logger.LogWarning(
                    "Moved duplicate config path {DuplicatePath} to {BackupPath}", duplicatePath, backupPath);
                DeleteEmptyDuplicateParents(duplicatePath, canonicalFolder, dataRoot);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to consolidate duplicate config files under {DataRoot}", dataRoot);
        }
    }

    private static void DeleteEmptyDuplicateParents(string duplicatePath, string canonicalFolder, string dataRoot)
    {
        var current = Path.GetDirectoryName(duplicatePath);
        var canonicalNormalized = Path.GetFullPath(canonicalFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootNormalized = Path.GetFullPath(dataRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        while (!string.IsNullOrWhiteSpace(current))
        {
            var fullCurrent = Path.GetFullPath(current).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(fullCurrent, canonicalNormalized, StringComparison.OrdinalIgnoreCase)
                || !fullCurrent.StartsWith(rootNormalized, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            var leaf = Path.GetFileName(fullCurrent);
            if (!string.Equals(leaf, DeezSpoTagFolderName, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (!Directory.Exists(fullCurrent) || Directory.EnumerateFileSystemEntries(fullCurrent).Any())
            {
                break;
            }

            Directory.Delete(fullCurrent);
            current = Path.GetDirectoryName(fullCurrent);
        }
    }

    // Files that identify a config.json as ours before any destructive
    // duplicate handling. A shared data root may hold another app's file.
    private static readonly string[] SettingsFileMarkers =
    {
        "downloadLocation", "multiQuality", "soulseek", "tracknameTemplate",
        "apiToken", "authorizationToken", "spotifyResolveConcurrency"
    };

    private static bool LooksLikeDeezSpoTagSettingsFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root)
            {
                return false;
            }

            return SettingsFileMarkers.Count(marker => root.ContainsKey(marker)) >= 2;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private void HardenSettingsFilePermissions(string path)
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
            _logger.LogWarning(ex, "Failed to restrict settings file permissions at {Path}", path);
        }
    }

    /// <summary>
    /// Load settings exactly like deezspotag loadSettings function
    /// </summary>
    public DeezSpoTagSettings LoadSettings()
    {
        lock (_settingsSync)
        {
            return LoadSettingsLocked();
        }
    }

    /// <summary>
    /// Runs a read-modify-write against the settings file while holding the
    /// same lock as every other load/save, so two concurrent requests cannot
    /// lose each other's updates. The updater must be synchronous: the lock
    /// cannot be held across an await. Returning false skips the save.
    /// </summary>
    public bool Update(Func<DeezSpoTagSettings, bool> updater)
    {
        ArgumentNullException.ThrowIfNull(updater);
        lock (_settingsSync)
        {
            var settings = LoadSettingsLocked();
            if (!updater(settings))
            {
                return false;
            }

            SaveSettingsLocked(settings);
            return true;
        }
    }

    /// <summary>
    /// Reads real legacy input without creating or repairing config.json. Startup
    /// may already have created a default file; that is not evidence that the
    /// user chose those defaults over preferences from a later-restored volume.
    /// </summary>
    public DeezSpoTagSettings? ReadLegacyGenreNormalizationForMigration()
    {
        lock (_settingsSync)
        {
            if (!File.Exists(_settingsFilePath)) return null;
            try
            {
                var settings = JsonSerializer.Deserialize<DeezSpoTagSettings>(
                    ReadSettingsJsonCached(), SettingsDeserializeOptions);
                if (settings is null) return null;
                var legacy = settings.LegacyGenreNormalization;
                var defaults = new LegacyGenreNormalizationSettings();
                var defaultAliases = GenreTagAliasNormalizer.BuildAliasMap(defaults.GenreTagAliasRules);
                var aliases = GenreTagAliasNormalizer.BuildAliasMap(legacy.GenreTagAliasRules);
                var defaultBlocks = defaults.GenreTagBlockList.Select(GenreTagAliasNormalizer.ToLookupKey).ToHashSet();
                var blocks = legacy.GenreTagBlockList?.Select(GenreTagAliasNormalizer.ToLookupKey).ToHashSet();
                return legacy.NormalizeGenreTags
                    || blocks is not null && !blocks.SetEquals(defaultBlocks)
                    || aliases.Any(pair => !defaultAliases.TryGetValue(pair.Key, out var value)
                        || !string.Equals(value, pair.Value, StringComparison.Ordinal))
                    ? settings : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.LogWarning(ex, "Could not read legacy genre preferences for migration; the existing genre configuration was not changed.");
                return null;
            }
        }
    }

    private DeezSpoTagSettings LoadSettingsLocked()
    {
        var logLoad = ShouldLogSettingsLoad();
        if (logLoad && _logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Loading settings from: {FilePath}", _settingsFilePath);
        }

        EnsureConfigDirectoryExists();

        if (!System.IO.File.Exists(_settingsFilePath))
        {
            var defaults = CreateDefaultSettings(logLoad);
            ApplyGenreNormalizationTo(defaults);
            return defaults;
        }

        var settings = ReadSettingsFromFile();
        var platformAuthMigrated = ApplyAppleMusicPlatformAuthOverlay(settings);
        PersistFixedSettings(settings);
        ApplyDefaultProfileOverlay(settings);
        if (platformAuthMigrated)
        {
            SaveSettingsLocked(settings);
        }

        // Genre normalization is Genre Intelligence's now. The values on this
        // object are read once, for the migration, and are then supplied from the
        // Genre Intelligence store on every load.
        ApplyGenreNormalizationTo(settings);

        if (logLoad)
        {
            _logger.LogInformation("Settings loaded successfully");
        }

        return settings;
    }

    /// <summary>
    /// Attaches the genre-normalization preferences to the settings being returned.
    ///
    /// The preferences are Genre Intelligence's, already loaded into the provider's
    /// cache during startup. This only copies them onto the object the tag-writing
    /// paths read, because those paths are synchronous and cannot reach the store.
    ///
    /// Where there is no provider — a standalone worker or host without the library
    /// database — the values still in the configuration file are used, so those hosts
    /// retain their legacy configuration path. The API and diagnostic CLI register the
    /// provider and therefore use the effective store-backed vocabulary instead.
    /// </summary>
    private void ApplyGenreNormalizationTo(DeezSpoTagSettings settings)
    {
        var snapshot = _genreNormalizationProvider?.Current;
        settings.GenreNormalization = snapshot is null
            ? BuildUnmigratedCarrier(settings)
            : new GenreNormalizationOptions
            {
                Enabled = snapshot.Enabled,
                AliasMap = snapshot.AliasMap,
                AtomicKeys = snapshot.AtomicKeys,
                BlockList = snapshot.BlockList,
                SpellingConventions = snapshot.SpellingConventions
            };
    }

    /// <summary>
    /// Builds the carrier from the configuration file, for hosts that do not
    /// register the Genre Intelligence store.
    ///
    /// This is a compatibility path, not ownership: nothing writes these values
    /// back, and once every host registers the store this disappears.
    /// </summary>
    private static GenreNormalizationOptions BuildUnmigratedCarrier(DeezSpoTagSettings settings)
        => new()
        {
            Enabled = settings.LegacyGenreNormalization.NormalizeGenreTags,
            AliasMap = settings.LegacyGenreNormalization.NormalizeGenreTags
                ? GenreTagAliasNormalizer.BuildAliasMap(settings.LegacyGenreNormalization.GenreTagAliasRules ?? [])
                : new Dictionary<string, string>(StringComparer.Ordinal),
            AtomicKeys = GenreNormalizationSnapshot.Default.AtomicKeys,
            BlockList = new PersonalGenreSettings(
                GenreTagBlockList: settings.LegacyGenreNormalization.GenreTagBlockList).EffectiveBlockList
        };

    private void EnsureConfigDirectoryExists()
    {
        if (!Directory.Exists(_configFolder))
        {
            Directory.CreateDirectory(_configFolder);
        }
    }

    private DeezSpoTagSettings CreateDefaultSettings(bool logLoad)
    {
        if (logLoad)
        {
            _logger.LogInformation("Settings file not found, creating with defaults");
        }

        var defaultSettings = GetStaticDefaultSettings();
        CheckAndFixSettings(defaultSettings, out _);
        SaveSettingsLocked(defaultSettings);
        ApplyDefaultProfileOverlay(defaultSettings);
        return defaultSettings;
    }

    private DeezSpoTagSettings ReadSettingsFromFile()
    {
        try
        {
            var json = ReadSettingsJsonCached();
            var settings = JsonSerializer.Deserialize<DeezSpoTagSettings>(json, SettingsDeserializeOptions)
                ?? GetStaticDefaultSettings();
            return settings;
        }
        catch (JsonException ex)
        {
            // Only invalid JSON is a safe reason to reset. A transient I/O or
            // access failure must surface instead of destroying the settings,
            // and the unreadable file is preserved for recovery.
            _logger.LogError(ex, "Error parsing settings file, preserving it and resetting to defaults");
            InvalidateSettingsJsonCache();
            BackupUnreadableSettingsFile();
            var defaultSettings = GetStaticDefaultSettings();
            SaveSettingsLocked(defaultSettings);
            return defaultSettings;
        }
    }

    private void BackupUnreadableSettingsFile()
    {
        try
        {
            if (!File.Exists(_settingsFilePath))
            {
                return;
            }

            var backupPath = _settingsFilePath + ".bad-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            File.Move(_settingsFilePath, backupPath, overwrite: false);
            _logger.LogWarning("Preserved unreadable settings file at {BackupPath}", backupPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not preserve unreadable settings file at {FilePath}", _settingsFilePath);
        }
    }

    private string ReadSettingsJsonCached()
    {
        var info = new FileInfo(_settingsFilePath);
        var writeUtc = info.LastWriteTimeUtc;
        var length = info.Length;
        if (_cachedSettingsJson != null
            && _cachedSettingsLength == length
            && _cachedSettingsWriteUtc == writeUtc)
        {
            return _cachedSettingsJson;
        }

        var json = File.ReadAllText(_settingsFilePath);
        _cachedSettingsJson = json;
        _cachedSettingsWriteUtc = writeUtc;
        _cachedSettingsLength = length;
        return json;
    }

    private void InvalidateSettingsJsonCache()
    {
        _cachedSettingsJson = null;
        _cachedSettingsLength = -1;
        _cachedSettingsWriteUtc = default;
    }

    private bool ApplyAppleMusicPlatformAuthOverlay(DeezSpoTagSettings settings)
    {
        settings.AppleMusic ??= new AppleMusicSettings();
        var configMediaUserToken = (settings.AppleMusic.MediaUserToken ?? string.Empty).Trim();
        var configAuthorizationToken = (settings.AppleMusic.AuthorizationToken ?? string.Empty).Trim();

        var authPath = ResolveAppleMusicAuthPath();
        // Same gate as PlatformAuthService: both components own this file.
        var gate = CredentialFileLock.For(authPath);
        gate.Wait();
        try
        {
            var authSnapshot = LoadAppleMusicAuthSnapshot(authPath);

            var authMediaUserToken = (authSnapshot.MediaUserToken ?? string.Empty).Trim();
            var authAuthorizationToken = (authSnapshot.AuthorizationToken ?? string.Empty).Trim();

            var migratedFromConfig = false;
            if ((!string.IsNullOrWhiteSpace(configMediaUserToken) || !string.IsNullOrWhiteSpace(configAuthorizationToken)) &&
                string.IsNullOrWhiteSpace(authMediaUserToken) &&
                string.IsNullOrWhiteSpace(authAuthorizationToken))
            {
                UpsertAppleMusicAuthTokens(authPath, configMediaUserToken, configAuthorizationToken);
                authMediaUserToken = configMediaUserToken;
                authAuthorizationToken = configAuthorizationToken;
                migratedFromConfig = true;
            }

            var effectiveMediaUserToken = FirstNonEmpty(authMediaUserToken, configMediaUserToken);
            var effectiveAuthorizationToken = FirstNonEmpty(authAuthorizationToken, configAuthorizationToken);
            settings.AppleMusic.MediaUserToken = effectiveMediaUserToken;
            settings.AppleMusic.AuthorizationToken = effectiveAuthorizationToken;

            // Keep config.json clean after migration to dedicated auth storage.
            if (migratedFromConfig)
            {
                settings.AppleMusic.MediaUserToken = string.Empty;
                settings.AppleMusic.AuthorizationToken = string.Empty;
                return true;
            }

            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    private string ResolveAppleMusicAuthPath()
    {
        var dataRoot = Directory.GetParent(_configFolder)?.FullName ?? _configFolder;
        return Path.Join(dataRoot, AutoTagFolderName, AppleMusicAuthFileName);
    }

    private AppleMusicAuthSnapshot LoadAppleMusicAuthSnapshot(string authPath)
    {
        try
        {
            if (!File.Exists(authPath))
            {
                return AppleMusicAuthSnapshot.Empty;
            }

            var json = _appleMusicCredentialStore is null
                ? File.ReadAllText(authPath)
                : _appleMusicCredentialStore.ReadText(authPath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return AppleMusicAuthSnapshot.Empty;
            }

            return JsonSerializer.Deserialize<AppleMusicAuthSnapshot>(json, SettingsDeserializeOptions)
                   ?? AppleMusicAuthSnapshot.Empty;
        }
        catch (Exception ex) when (ex is CryptographicException || DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return AppleMusicAuthSnapshot.Empty;
        }
    }

    private void UpsertAppleMusicAuthTokens(
        string authPath,
        string mediaUserToken,
        string authorizationToken)
    {
        var parent = Path.GetDirectoryName(authPath);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var raw = File.Exists(authPath) ? File.ReadAllText(authPath) : null;
        if (raw is not null
            && ProtectedCredentialFileStore.IsProtectedText(raw)
            && _appleMusicCredentialStore is null)
        {
            // The file is protected and this instance has no protector. Do not
            // overwrite it with a plaintext merge; PlatformAuthService owns it.
            return;
        }

        var plaintext = _appleMusicCredentialStore?.ReadText(authPath) ?? raw;
        JsonObject authObject = new();
        if (!string.IsNullOrWhiteSpace(plaintext))
        {
            try
            {
                authObject = JsonNode.Parse(plaintext) as JsonObject ?? new JsonObject();
            }
            catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                authObject = new JsonObject();
            }
        }

        authObject["mediaUserToken"] = mediaUserToken;
        authObject["authorizationToken"] = authorizationToken;

        var json = authObject.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        if (_appleMusicCredentialStore is not null)
        {
            _appleMusicCredentialStore.WriteText(authPath, json);
        }
        else
        {
            var tmp = authPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, authPath, overwrite: true);
        }

        HardenSettingsFilePermissions(authPath);
    }

    private static string FirstNonEmpty(string primary, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(primary))
        {
            return primary;
        }

        return fallback;
    }

    private sealed record AppleMusicAuthSnapshot(
        string? MediaUserToken = null,
        string? AuthorizationToken = null)
    {
        public static AppleMusicAuthSnapshot Empty { get; } = new();
    }

    private void ApplyDefaultProfileOverlay(DeezSpoTagSettings settings)
    {
        var profile = LoadDefaultTaggingProfile();
        if (profile == null)
        {
            return;
        }

        TaggingProfileSettingsOverlay.ApplyProfileToSettings(settings, profile);
    }

    private TaggingProfile? LoadDefaultTaggingProfile()
    {
        lock (_defaultProfileSync)
        {
            var profilePath = ResolveProfilePath();
            if (string.IsNullOrWhiteSpace(profilePath) || !File.Exists(profilePath))
            {
                _cachedDefaultProfilePath = profilePath;
                _cachedDefaultProfileWriteUtc = default;
                _cachedDefaultProfile = null;
                return null;
            }

            var writeUtc = File.GetLastWriteTimeUtc(profilePath);
            if (string.Equals(_cachedDefaultProfilePath, profilePath, StringComparison.OrdinalIgnoreCase)
                && _cachedDefaultProfileWriteUtc == writeUtc)
            {
                return _cachedDefaultProfile;
            }

            _cachedDefaultProfilePath = profilePath;
            _cachedDefaultProfileWriteUtc = writeUtc;
            _cachedDefaultProfile = ReadDefaultProfile(profilePath);
            return _cachedDefaultProfile;
        }
    }

    private string? ResolveProfilePath()
    {
        var dataRoot = Directory.GetParent(_configFolder)?.FullName ?? _configFolder;
        var primary = Path.Join(dataRoot, AutoTagFolderName, ProfilesFileName);
        if (File.Exists(primary))
        {
            return primary;
        }

        var legacy = Path.Join(dataRoot, AutoTagFolderName, LegacyProfilesFileName);
        if (File.Exists(legacy))
        {
            return legacy;
        }

        return primary;
    }

    private TaggingProfile? ReadDefaultProfile(string profilePath)
    {
        try
        {
            var json = File.ReadAllText(profilePath);
            var profiles = JsonSerializer.Deserialize<List<TaggingProfile>>(json, SettingsDeserializeOptions);
            if (profiles == null || profiles.Count == 0)
            {
                return null;
            }

            return profiles.FirstOrDefault(profile => profile?.IsDefault == true)
                ?? profiles.FirstOrDefault();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed reading tagging profiles from {ProfilePath}", profilePath);
            return null;
        }
    }

    private void PersistFixedSettings(DeezSpoTagSettings settings)
    {
        var changes = CheckAndFixSettings(settings, out var fixedFields);
        if (changes <= 0)
        {
            return;
        }

        var signature = string.Join("|", fixedFields.OrderBy(field => field, StringComparer.OrdinalIgnoreCase));
        if (string.Equals(_lastFixSignature, signature, StringComparison.Ordinal))
        {
            return;
        }

        LogFixedSettings(changes, fixedFields);
        SaveSettingsLocked(settings);
        _lastFixSignature = signature;
    }

    private void LogFixedSettings(int changes, List<string> fixedFields)
    {
        var newFields = fixedFields.Where(field => !_loggedFixFields.Contains(field)).ToList();
        if (newFields.Count > 0)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Fixed {Changes} settings: {Fields}",
                    changes,
                    string.Join(", ", newFields));            }
            foreach (var field in newFields)
            {
                _loggedFixFields.Add(field);
            }

            return;
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Fixed {Changes} settings", changes);        }
    }

    /// <summary>
    /// Save settings exactly like deezspotag saveSettings function
    /// </summary>
    public void SaveSettings(DeezSpoTagSettings settings)
    {
        settings.DailyRecommendations ??= new();
        if (!settings.DailyRecommendations.TryValidate(out var dailyError))
            throw new ArgumentException(dailyError, nameof(settings));
        settings.WeeklyRecommendations ??= new();
        if (!settings.WeeklyRecommendations.TryValidate(out var weeklyError))
            throw new ArgumentException(weeklyError, nameof(settings));
        lock (_settingsSync)
        {
            ApplyDefaultProfileOverlay(settings);
            CheckAndFixSettings(settings, out _);
            SaveSettingsLocked(settings);
        }
    }

    private void SaveSettingsLocked(DeezSpoTagSettings settings)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Saving settings to: {FilePath}", _settingsFilePath);        }

        if (!Directory.Exists(_configFolder))
        {
            Directory.CreateDirectory(_configFolder);
        }

        var json = JsonSerializer.Serialize(settings, SettingsSerializeOptions);
        var tmpPath = _settingsFilePath + ".tmp";
        try
        {
            File.WriteAllText(tmpPath, json);
            // config.json carries the master API token and the Apple bearer
            // token; the rename inherits the tmp file's mode, so harden the tmp
            // file before it becomes the canonical settings file.
            HardenSettingsFilePermissions(tmpPath);
            File.Move(tmpPath, _settingsFilePath, overwrite: true);
            HardenSettingsFilePermissions(_settingsFilePath);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                File.Delete(tmpPath);
            }
        }
        var savedInfo = new FileInfo(_settingsFilePath);
        _cachedSettingsJson = json;
        _cachedSettingsWriteUtc = savedInfo.LastWriteTimeUtc;
        _cachedSettingsLength = savedInfo.Length;
        _lastLoggedWriteUtc = savedInfo.LastWriteTimeUtc;

        _logger.LogInformation("Settings saved successfully");
    }

    private bool ShouldLogSettingsLoad()
    {
        if (!File.Exists(_settingsFilePath))
        {
            if (_lastLoggedWriteUtc != null)
            {
                return false;
            }
            return true;
        }

        var writeUtc = File.GetLastWriteTimeUtc(_settingsFilePath);
        if (_lastLoggedWriteUtc == writeUtc)
        {
            return false;
        }

        _lastLoggedWriteUtc = writeUtc;
        return true;
    }

    /// <summary>
    /// Check and fix settings exactly like deezspotag check function
    /// </summary>
    private static int CheckAndFixSettings(DeezSpoTagSettings settings, out List<string> fixedFields)
    {
        var defaultSettings = GetStaticDefaultSettings();
        fixedFields = new List<string>();
        var fixes = new SettingsFixTracker(fixedFields);

        EnsureDownloadLocation(settings, defaultSettings, fixes);
        NormalizeReviewFolderPath(settings, fixes);
        EnsureTemplates(settings, defaultSettings, fixes);
        EnsureTagsAndMetadata(settings, defaultSettings, fixes);
        EnsureNestedSettings(settings, fixes);
        NormalizeDailyRecommendationSettings(settings, fixes);
        NormalizeSpotifySettings(settings, defaultSettings, fixes);
        NormalizeDownloadExecutionSettings(settings, defaultSettings, fixes);
        NormalizeDownloadEngineOrderSettings(settings, fixes);
        NormalizeWatchSettings(settings, defaultSettings, fixes);
        NormalizeRegionalAndLyricsSettings(settings, defaultSettings, fixes);
        EnsureApiToken(settings, fixes);
        // Genre normalization is no longer normalized here. Those values belong to
        // Genre Intelligence, and rewriting the deprecated properties on every save
        // would resurrect them as an authoritative source.
        NormalizeShazamSettings(settings, defaultSettings, fixes);
        NormalizeSoulseekSettings(settings, defaultSettings, fixes);

        return fixes.Changes;
    }

    private static void EnsureDownloadLocation(
        DeezSpoTagSettings settings,
        DeezSpoTagSettings defaultSettings,
        SettingsFixTracker fixes)
    {
        if (string.IsNullOrEmpty(settings.DownloadLocation))
        {
            settings.DownloadLocation = defaultSettings.DownloadLocation;
            fixes.Mark(nameof(settings.DownloadLocation));
            return;
        }

        var normalizedDownloadLocation = NormalizeDownloadLocation(settings.DownloadLocation, defaultSettings.DownloadLocation);
        if (!string.Equals(normalizedDownloadLocation, settings.DownloadLocation, StringComparison.Ordinal))
        {
            settings.DownloadLocation = normalizedDownloadLocation;
            fixes.Mark(nameof(settings.DownloadLocation));
        }
    }

    private static void NormalizeReviewFolderPath(
        DeezSpoTagSettings settings,
        SettingsFixTracker fixes)
    {
        var normalized = settings.ReviewFolderPath?.Trim() ?? string.Empty;
        if (string.Equals(normalized, settings.ReviewFolderPath, StringComparison.Ordinal))
        {
            return;
        }

        settings.ReviewFolderPath = normalized;
        fixes.Mark(nameof(settings.ReviewFolderPath));
    }

    private static void EnsureTemplates(
        DeezSpoTagSettings settings,
        DeezSpoTagSettings defaultSettings,
        SettingsFixTracker fixes)
    {
        var templates = new[]
        {
            nameof(settings.TracknameTemplate),
            nameof(settings.AlbumTracknameTemplate),
            nameof(settings.PlaylistTracknameTemplate),
            nameof(settings.PlaylistNameTemplate),
            nameof(settings.ArtistNameTemplate),
            nameof(settings.AlbumNameTemplate),
            nameof(settings.PlaylistFilenameTemplate),
            nameof(settings.CoverImageTemplate),
            nameof(settings.ArtistImageTemplate)
        };

        foreach (var templateName in templates)
        {
            var property = typeof(DeezSpoTagSettings).GetProperty(templateName);
            if (property == null)
            {
                continue;
            }

            var currentValue = property.GetValue(settings) as string;
            if (!string.IsNullOrEmpty(currentValue))
            {
                continue;
            }

            var defaultValue = property.GetValue(defaultSettings) as string;
            property.SetValue(settings, defaultValue);
            fixes.Mark(templateName);
        }
    }

    private static void EnsureTagsAndMetadata(
        DeezSpoTagSettings settings,
        DeezSpoTagSettings defaultSettings,
        SettingsFixTracker fixes)
    {
        if (settings.Tags == null)
        {
            settings.Tags = new TagSettings();
            fixes.Mark(nameof(settings.Tags));
        }

        ApplyFixIf(
            string.IsNullOrWhiteSpace(settings.Service),
            () => settings.Service = defaultSettings.Service,
            fixes,
            nameof(settings.Service));
    }

    private static void EnsureNestedSettings(DeezSpoTagSettings settings, SettingsFixTracker fixes)
    {
        ApplyFixIf(
            settings.AppleMusic == null,
            () => settings.AppleMusic = new DeezSpoTag.Core.Models.Settings.AppleMusicSettings(),
            fixes,
            nameof(settings.AppleMusic));

        ApplyFixIf(
            settings.Video == null,
            () => settings.Video = new DeezSpoTag.Core.Models.Settings.VideoSettings(),
            fixes,
            nameof(settings.Video));

        ApplyFixIf(
            settings.Podcast == null,
            () => settings.Podcast = new DeezSpoTag.Core.Models.Settings.PodcastSettings(),
            fixes,
            nameof(settings.Podcast));

        ApplyFixIf(
            settings.MultiQuality == null,
            () => settings.MultiQuality = new DeezSpoTag.Core.Models.Settings.MultiQualityDownloadSettings(),
            fixes,
            nameof(settings.MultiQuality));

        ApplyFixIf(
            settings.DownloadEngineOrder == null,
            () => settings.DownloadEngineOrder = DownloadEngineOrderSettings.CreateDefault(),
            fixes,
            nameof(settings.DownloadEngineOrder));
    }

    private static void NormalizeSpotifySettings(
        DeezSpoTagSettings settings,
        DeezSpoTagSettings defaultSettings,
        SettingsFixTracker fixes)
    {
        ApplyFixIf(
            settings.LibrespotConcurrency <= 0,
            () => settings.LibrespotConcurrency = defaultSettings.LibrespotConcurrency,
            fixes,
            nameof(settings.LibrespotConcurrency));

        ApplyFixIf(
            settings.SpotifyResolveConcurrency <= 0,
            () => settings.SpotifyResolveConcurrency = defaultSettings.SpotifyResolveConcurrency,
            fixes,
            nameof(settings.SpotifyResolveConcurrency));

        ApplyFixIf(
            settings.SpotifyMatchConcurrency <= 0,
            () => settings.SpotifyMatchConcurrency = defaultSettings.SpotifyMatchConcurrency,
            fixes,
            nameof(settings.SpotifyMatchConcurrency));

        ApplyFixIf(
            settings.SpotifyIsrcHydrationConcurrency <= 0,
            () => settings.SpotifyIsrcHydrationConcurrency = defaultSettings.SpotifyIsrcHydrationConcurrency,
            fixes,
            nameof(settings.SpotifyIsrcHydrationConcurrency));

        if (settings.SpotifyArtistMetadataFetchBatchSize < 1)
        {
            settings.SpotifyArtistMetadataFetchBatchSize = defaultSettings.SpotifyArtistMetadataFetchBatchSize;
            fixes.Mark(nameof(settings.SpotifyArtistMetadataFetchBatchSize));
        }
        else if (settings.SpotifyArtistMetadataFetchBatchSize > 500)
        {
            settings.SpotifyArtistMetadataFetchBatchSize = 500;
            fixes.Mark(nameof(settings.SpotifyArtistMetadataFetchBatchSize));
        }

        if (string.Equals(settings.SpotifyPlaylistTrackSource, "spotiflac", StringComparison.OrdinalIgnoreCase))
        {
            settings.SpotifyPlaylistTrackSource = "pathfinder";
            fixes.Mark(nameof(settings.SpotifyPlaylistTrackSource));
            return;
        }

        if (!string.Equals(settings.SpotifyPlaylistTrackSource, "pathfinder", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(settings.SpotifyPlaylistTrackSource, "librespot", StringComparison.OrdinalIgnoreCase))
        {
            settings.SpotifyPlaylistTrackSource = defaultSettings.SpotifyPlaylistTrackSource;
            fixes.Mark(nameof(settings.SpotifyPlaylistTrackSource));
        }
    }

    private static void NormalizeDownloadExecutionSettings(
        DeezSpoTagSettings settings,
        DeezSpoTagSettings defaultSettings,
        SettingsFixTracker fixes)
    {
        ApplyFixIf(
            settings.MaxConcurrentDownloads <= 0,
            () => settings.MaxConcurrentDownloads = defaultSettings.MaxConcurrentDownloads,
            fixes,
            nameof(settings.MaxConcurrentDownloads));

        ApplyFixIf(
            settings.RealTimeMultiplier < 1 || settings.RealTimeMultiplier > 10,
            () => settings.RealTimeMultiplier = defaultSettings.RealTimeMultiplier,
            fixes,
            nameof(settings.RealTimeMultiplier));

        ApplyFixIf(
            string.IsNullOrWhiteSpace(settings.Bitrate),
            () => settings.Bitrate = defaultSettings.Bitrate,
            fixes,
            nameof(settings.Bitrate));

        ApplyFixIf(
            settings.MaxRetries < 0,
            () => settings.MaxRetries = defaultSettings.MaxRetries,
            fixes,
            nameof(settings.MaxRetries));

        ApplyFixIf(
            settings.RetryDelaySeconds < 1,
            () => settings.RetryDelaySeconds = defaultSettings.RetryDelaySeconds,
            fixes,
            nameof(settings.RetryDelaySeconds));

        ApplyFixIf(
            settings.RetryDelayIncrease < 0,
            () => settings.RetryDelayIncrease = defaultSettings.RetryDelayIncrease,
            fixes,
            nameof(settings.RetryDelayIncrease));

        ApplyFixIf(
            settings.AutoTagHistoryRetentionDays < 1 || settings.AutoTagHistoryRetentionDays > 365,
            () => settings.AutoTagHistoryRetentionDays = defaultSettings.AutoTagHistoryRetentionDays,
            fixes,
            nameof(settings.AutoTagHistoryRetentionDays));
    }

    /// <summary>
    ///     Normalizes the Soulseek download behaviour settings.
    /// </summary>
    /// <remarks>
    ///     The rules are deliberately conservative: an out-of-range numeric value falls back to the
    ///     documented default rather than being clamped, so a hand-edited <c>config.json</c> cannot quietly
    ///     produce a search timeout of zero or a peer cooldown of a million minutes.
    /// </remarks>
    private static void NormalizeSoulseekSettings(
        DeezSpoTagSettings settings,
        DeezSpoTagSettings defaultSettings,
        SettingsFixTracker fixes)
    {
        ApplyFixIf(
            settings.Soulseek == null,
            () => settings.Soulseek = defaultSettings.Soulseek,
            fixes,
            nameof(settings.Soulseek));

        // Re-read after the fix so the compiler can see the section is non-null from here on.
        var soulseek = settings.Soulseek ?? new SoulseekDownloadSettings();
        var defaults = defaultSettings.Soulseek ?? new SoulseekDownloadSettings();

        ApplySoulseekListFix(
            soulseek.BlockedUsers,
            NormalizeSoulseekFreeText,
            $"{nameof(settings.Soulseek)}.{nameof(SoulseekDownloadSettings.BlockedUsers)}",
            fixes);

        ApplySoulseekListFix(
            soulseek.BlockedFilenamePatterns,
            NormalizeSoulseekFreeText,
            $"{nameof(settings.Soulseek)}.{nameof(SoulseekDownloadSettings.BlockedFilenamePatterns)}",
            fixes);

        ApplyFixIf(
            soulseek.SearchTimeoutSeconds is < 5 or > 600,
            () => soulseek.SearchTimeoutSeconds = defaults.SearchTimeoutSeconds,
            fixes,
            $"{nameof(settings.Soulseek)}.{nameof(SoulseekDownloadSettings.SearchTimeoutSeconds)}");

        ApplyFixIf(
            soulseek.MaximumPeerQueueLength is < 0 or > 100_000,
            () => soulseek.MaximumPeerQueueLength = defaults.MaximumPeerQueueLength,
            fixes,
            $"{nameof(settings.Soulseek)}.{nameof(SoulseekDownloadSettings.MaximumPeerQueueLength)}");

        ApplyFixIf(
            soulseek.PeerCooldownMinutes is < 0 or > 20_160,
            () => soulseek.PeerCooldownMinutes = defaults.PeerCooldownMinutes,
            fixes,
            $"{nameof(settings.Soulseek)}.{nameof(SoulseekDownloadSettings.PeerCooldownMinutes)}");

        ApplyFixIf(
            soulseek.SearchRetentionMinutes is < 1 or > 1_440,
            () => soulseek.SearchRetentionMinutes = defaults.SearchRetentionMinutes,
            fixes,
            $"{nameof(settings.Soulseek)}.{nameof(SoulseekDownloadSettings.SearchRetentionMinutes)}");

        ApplyFixIf(
            soulseek.MinimumPeerUploadSpeedBytesPerSecond < 0,
            () => soulseek.MinimumPeerUploadSpeedBytesPerSecond = defaults.MinimumPeerUploadSpeedBytesPerSecond,
            fixes,
            $"{nameof(settings.Soulseek)}.{nameof(SoulseekDownloadSettings.MinimumPeerUploadSpeedBytesPerSecond)}");
    }

    /// <summary>
    ///     Canonicalizes a list of settings entries, dropping blanks, duplicates and anything the
    ///     normalizer rejects.
    /// </summary>
    /// <param name="normalizer">
    ///     Returns the canonical form of an entry, or <see langword="null"/> to drop it. A plain trim-and-keep
    ///     normalizer is supplied for the free-form lists (blocked users and filename patterns).
    /// </param>
    private static void ApplySoulseekListFix(
        List<string>? values,
        Func<string, string?> normalizer,
        string fieldName,
        SettingsFixTracker fixes)
    {
        if (values == null)
        {
            fixes.Mark(fieldName);
            return;
        }

        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changed = false;

        foreach (var value in values)
        {
            var canonical = string.IsNullOrWhiteSpace(value) ? null : normalizer(value);
            if (canonical is null || !seen.Add(canonical))
            {
                changed = true;
                continue;
            }

            if (!string.Equals(canonical, value, StringComparison.Ordinal))
            {
                changed = true;
            }

            normalized.Add(canonical);
        }

        if (!changed)
        {
            return;
        }

        values.Clear();
        values.AddRange(normalized);
        fixes.Mark(fieldName);
    }

    private static string? NormalizeSoulseekFreeText(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static void NormalizeDownloadEngineOrderSettings(
        DeezSpoTagSettings settings,
        SettingsFixTracker fixes)
    {        if (settings.DownloadEngineOrder?.Enabled == true
            && string.Equals(settings.Service, DownloadSourceCatalog.Auto, StringComparison.OrdinalIgnoreCase))
        {
            settings.Service = DownloadSourceCatalog.Custom;
            fixes.Mark(nameof(settings.Service));
        }

        var normalized = DownloadSourceOrder.NormalizeDownloadEngineOrderSettings(settings.DownloadEngineOrder);
        if (!AreDownloadEngineOrderSettingsEqual(settings.DownloadEngineOrder, normalized))
        {
            settings.DownloadEngineOrder = normalized;
            fixes.Mark(nameof(settings.DownloadEngineOrder));
        }
    }

    private static bool AreDownloadEngineOrderSettingsEqual(
        DownloadEngineOrderSettings? left,
        DownloadEngineOrderSettings? right)
    {
        if (left == null || right == null)
        {
            return left == right;
        }

        if (left.Enabled != right.Enabled || left.Engines.Count != right.Engines.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Engines.Count; i++)
        {
            var leftEngine = left.Engines[i];
            var rightEngine = right.Engines[i];
            if (!string.Equals(leftEngine.Engine, rightEngine.Engine, StringComparison.OrdinalIgnoreCase)
                || leftEngine.Enabled != rightEngine.Enabled
                || leftEngine.Qualities.Count != rightEngine.Qualities.Count)
            {
                return false;
            }

            for (var q = 0; q < leftEngine.Qualities.Count; q++)
            {
                var leftQuality = leftEngine.Qualities[q];
                var rightQuality = rightEngine.Qualities[q];
                if (!string.Equals(leftQuality.Quality, rightQuality.Quality, StringComparison.OrdinalIgnoreCase)
                    || leftQuality.Enabled != rightQuality.Enabled)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static void NormalizeWatchSettings(
        DeezSpoTagSettings settings,
        DeezSpoTagSettings defaultSettings,
        SettingsFixTracker fixes)
    {
        ApplyFixIf(
            settings.WatchPollIntervalSeconds < DeezSpoTagSettings.MinimumWatchPollIntervalSeconds,
            () => settings.WatchPollIntervalSeconds = defaultSettings.WatchPollIntervalSeconds,
            fixes,
            nameof(settings.WatchPollIntervalSeconds));

        ApplyFixIf(
            settings.WatchMaxItemsPerRun < 1 || settings.WatchMaxItemsPerRun > MaxWatchItemsPerRunLimit,
            () => settings.WatchMaxItemsPerRun = defaultSettings.WatchMaxItemsPerRun,
            fixes,
            nameof(settings.WatchMaxItemsPerRun));

        ApplyFixIf(
            settings.WatchMaxReleasesPerArtist < 1 || settings.WatchMaxReleasesPerArtist > MaxWatchReleasesPerArtistLimit,
            () => settings.WatchMaxReleasesPerArtist = defaultSettings.WatchMaxReleasesPerArtist,
            fixes,
            nameof(settings.WatchMaxReleasesPerArtist));

        ApplyFixIf(
            settings.WatchMaxTracksPerPlaylistCheck < 1 || settings.WatchMaxTracksPerPlaylistCheck > MaxWatchTracksPerPlaylistCheckLimit,
            () => settings.WatchMaxTracksPerPlaylistCheck = defaultSettings.WatchMaxTracksPerPlaylistCheck,
            fixes,
            nameof(settings.WatchMaxTracksPerPlaylistCheck));

        ApplyFixIf(
            settings.WatchDelayBetweenPlaylistsSeconds < 1,
            () => settings.WatchDelayBetweenPlaylistsSeconds = defaultSettings.WatchDelayBetweenPlaylistsSeconds,
            fixes,
            nameof(settings.WatchDelayBetweenPlaylistsSeconds));

        ApplyFixIf(
            settings.WatchDelayBetweenArtistsSeconds < 1,
            () => settings.WatchDelayBetweenArtistsSeconds = defaultSettings.WatchDelayBetweenArtistsSeconds,
            fixes,
            nameof(settings.WatchDelayBetweenArtistsSeconds));

        ApplyFixIf(
            settings.WatchedArtistAlbumGroup == null || settings.WatchedArtistAlbumGroup.Count == 0,
            () => settings.WatchedArtistAlbumGroup = new List<string>(defaultSettings.WatchedArtistAlbumGroup),
            fixes,
            nameof(settings.WatchedArtistAlbumGroup));

        settings.WatchedArtistAlbumGroup ??= new List<string>(defaultSettings.WatchedArtistAlbumGroup);
        var normalizedGroups = NormalizeWatchedArtistAlbumGroups(settings.WatchedArtistAlbumGroup);
        ApplyFixIf(
            !settings.WatchedArtistAlbumGroup.SequenceEqual(normalizedGroups, StringComparer.Ordinal),
            () => settings.WatchedArtistAlbumGroup = normalizedGroups,
            fixes,
            nameof(settings.WatchedArtistAlbumGroup));
    }

    private static List<string> NormalizeWatchedArtistAlbumGroups(IEnumerable<string>? configuredGroups)
    {
        var groups = new SortedSet<string>(StringComparer.Ordinal);
        if (configuredGroups != null)
        {
            foreach (var normalized in configuredGroups
                .Select(NormalizeWatchedArtistAlbumGroup)
                .Where(normalized => !string.IsNullOrWhiteSpace(normalized)))
            {
                groups.Add(normalized!);
            }
        }

        if (groups.Count == 0)
        {
            groups.Add(WatchAlbumGroup);
            groups.Add(WatchSingleGroup);
        }

        return groups.ToList();
    }

    private static string? NormalizeWatchedArtistAlbumGroup(string? value)
    {
        var normalized = string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : value.Trim().ToLowerInvariant();

        return normalized switch
        {
            WatchAlbumGroup => WatchAlbumGroup,
            WatchSingleGroup => WatchSingleGroup,
            WatchCompilationGroup => WatchCompilationGroup,
            "compile" => WatchCompilationGroup,
            "compilations" => WatchCompilationGroup,
            WatchAppearsOnGroup => WatchAppearsOnGroup,
            "appears-on" => WatchAppearsOnGroup,
            "appears on" => WatchAppearsOnGroup,
            "appearson" => WatchAppearsOnGroup,
            _ => null
        };
    }

    private static void NormalizeRegionalAndLyricsSettings(
        DeezSpoTagSettings settings,
        DeezSpoTagSettings defaultSettings,
        SettingsFixTracker fixes)
    {
        if (settings.LyricsProviderRegistryVersion < 1)
        {
            var existing = (settings.LyricsFallbackOrder ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            foreach (var provider in new[]
                     {
                         DeezSpoTag.Services.Download.Utils.LyricsProviderRegistry.YouLyPlus,
                         DeezSpoTag.Services.Download.Utils.LyricsProviderRegistry.BetterLyrics
                     }.Where(provider => !existing.Contains(provider, StringComparer.OrdinalIgnoreCase)))
            {
                existing.Add(provider);
            }
            settings.LyricsFallbackOrder = string.Join(",", existing);
            settings.LyricsProviderRegistryVersion = 1;
            fixes.Mark(nameof(settings.LyricsProviderRegistryVersion));
            fixes.Mark(nameof(settings.LyricsFallbackOrder));
        }

        ApplyFixIf(
            string.IsNullOrWhiteSpace(settings.DeezerLanguage),
            () => settings.DeezerLanguage = defaultSettings.DeezerLanguage,
            fixes,
            nameof(settings.DeezerLanguage));

        ApplyFixIf(
            string.IsNullOrWhiteSpace(settings.DeezerCountry),
            () => settings.DeezerCountry = defaultSettings.DeezerCountry,
            fixes,
            nameof(settings.DeezerCountry));

        NormalizeLyricsSetting(
            settings.LrcType,
            NormalizeLyricsTypeSelection,
            normalized => settings.LrcType = normalized,
            fixes,
            nameof(settings.LrcType));

        NormalizeLyricsSetting(
            settings.LyricsTypeOrder,
            DeezSpoTag.Services.Download.Shared.LyricsSettingsPolicy.NormalizeLyricsTypeOrder,
            normalized => settings.LyricsTypeOrder = normalized,
            fixes,
            nameof(settings.LyricsTypeOrder));

        if (settings.LyricsFormatSchemaVersion < 1)
        {
            var preferred = LyricsFormatSelectionImpliesEnhanced(settings.LrcFormat);
            if (settings.PreferEnhancedLrc != preferred)
            {
                settings.PreferEnhancedLrc = preferred;
                fixes.Mark(nameof(settings.PreferEnhancedLrc));
            }
            settings.LyricsFormatSchemaVersion = 1;
            fixes.Mark(nameof(settings.LyricsFormatSchemaVersion));
        }

        if (settings.LyricsFormatSchemaVersion < 2)
        {
            settings.SynthesizeTtmlFromLrc = true;
            settings.LyricsFormatSchemaVersion = 2;
            fixes.Mark(nameof(settings.SynthesizeTtmlFromLrc));
            fixes.Mark(nameof(settings.LyricsFormatSchemaVersion));
        }

        NormalizeLyricsSetting(
            settings.LrcFormat,
            NormalizeLyricsFormatSelection,
            normalized => settings.LrcFormat = normalized,
            fixes,
            nameof(settings.LrcFormat));

        NormalizeLyricsSetting(
            settings.LyricsFallbackOrder,
            NormalizeLyricsFallbackOrder,
            normalized => settings.LyricsFallbackOrder = normalized,
            fixes,
            nameof(settings.LyricsFallbackOrder));
    }

    private static void NormalizeDailyRecommendationSettings(DeezSpoTagSettings settings, SettingsFixTracker fixes)
    {
        if (settings.DailyRecommendations is not null) return;
        settings.DailyRecommendations = new DailyRecommendationSettings();
        fixes.Mark(nameof(settings.DailyRecommendations));
    }

    private static void EnsureApiToken(DeezSpoTagSettings settings, SettingsFixTracker fixes)
    {
        ApplyFixIf(
            string.IsNullOrWhiteSpace(settings.ApiToken),
            () => settings.ApiToken = GenerateApiToken(),
            fixes,
            nameof(settings.ApiToken));
    }


    private const int MinShazamCaptureDurationSeconds = 12;
    private const int MaxShazamCaptureDurationSeconds = 20;

    private static void NormalizeShazamSettings(
        DeezSpoTagSettings settings,
        DeezSpoTagSettings defaultSettings,
        SettingsFixTracker fixes)
    {
        // The recognizer needs a 12s window to fingerprint reliably (see
        // ShazamRecognitionApiController.SignatureWindowSeconds), so a capture shorter than
        // that cannot match. The old floor was 3.
        if (settings.ShazamCaptureSettingsVersion < 1)
        {
            if (settings.ShazamCaptureDurationSeconds < MinShazamCaptureDurationSeconds)
            {
                settings.ShazamCaptureDurationSeconds = defaultSettings.ShazamCaptureDurationSeconds;
                fixes.Mark(nameof(settings.ShazamCaptureDurationSeconds));
            }

            settings.ShazamCaptureSettingsVersion = 1;
            fixes.Mark(nameof(settings.ShazamCaptureSettingsVersion));
        }

        ApplyFixIf(
            settings.ShazamCaptureDurationSeconds < MinShazamCaptureDurationSeconds
            || settings.ShazamCaptureDurationSeconds > MaxShazamCaptureDurationSeconds,
            () => settings.ShazamCaptureDurationSeconds = defaultSettings.ShazamCaptureDurationSeconds,
            fixes,
            nameof(settings.ShazamCaptureDurationSeconds));
    }

    private static void NormalizeLyricsSetting(
        string? currentValue,
        Func<string?, string> normalize,
        Action<string> apply,
        SettingsFixTracker fixes,
        string fieldName)
    {
        var normalized = normalize(currentValue);
        if (!string.Equals(currentValue, normalized, StringComparison.Ordinal))
        {
            apply(normalized);
            fixes.Mark(fieldName);
        }
    }


    private static void ApplyFixIf(bool condition, Action applyFix, SettingsFixTracker fixes, string fieldName)
    {
        if (!condition)
        {
            return;
        }

        applyFix();
        fixes.Mark(fieldName);
    }

    private sealed class SettingsFixTracker
    {
        private readonly List<string> _fixedFields;

        public SettingsFixTracker(List<string> fixedFields)
        {
            _fixedFields = fixedFields;
        }

        public int Changes { get; private set; }

        public void Mark(string fieldName)
        {
            Changes++;
            _fixedFields.Add(fieldName);
        }
    }



    private static string NormalizeDownloadLocation(string downloadLocation, string defaultDownloadLocation)
    {
        if (string.IsNullOrWhiteSpace(downloadLocation))
        {
            return defaultDownloadLocation;
        }

        var normalized = RewriteLegacyHomeUserPath(downloadLocation.Trim());
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return defaultDownloadLocation;
        }

        if (IsLegacyContainerDownloadLocation(normalized))
        {
            normalized = IsRunningInContainer()
                ? ContainerDownloadsPath
                : defaultDownloadLocation;
        }

        if (IsRunningInContainer())
        {
            return NormalizeContainerDownloadLocation(normalized);
        }

        if (DownloadPathResolver.IsSmbPath(normalized))
        {
            return normalized;
        }

        try
        {
            var ioPath = DownloadPathResolver.ResolveIoPath(normalized);
            if (string.IsNullOrWhiteSpace(ioPath))
            {
                return normalized;
            }

            Directory.CreateDirectory(ioPath);
            return normalized;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return normalized;
        }
    }

    private static string NormalizeContainerDownloadLocation(string requestedPath)
    {
        var normalizedPath = string.IsNullOrWhiteSpace(requestedPath)
            ? ContainerDownloadsPath
            : requestedPath.Trim();

        // One-way migration for legacy container path accidentally coupled to app data.
        if (IsLegacyContainerDownloadLocation(normalizedPath))
        {
            normalizedPath = ContainerDownloadsPath;
        }

        var fullPath = NormalizeContainerPath(normalizedPath);
        if (IsPathUnderRoot(fullPath, "/data"))
        {
            // Auto-migrate host/debug/appdata paths to the canonical in-container download root.
            fullPath = ContainerDownloadsPath;
        }

        return ResolveContainerDownloadLocation(fullPath);
    }

    private static string ResolveContainerDownloadLocation(string path)
    {
        var normalizedPath = NormalizeContainerPath(path);
        if (TryValidateContainerDownloadPath(normalizedPath, requireMountedVolume: true, out var validatedPath))
        {
            return validatedPath;
        }

        var fallbackPath = NormalizeContainerPath(ContainerDownloadsPath);
        if (TryValidateContainerDownloadPath(fallbackPath, requireMountedVolume: false, out validatedPath))
        {
            return validatedPath;
        }

        try
        {
            Directory.CreateDirectory(fallbackPath);
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            // Avoid crashing startup; caller will keep a deterministic in-container location.
        }

        return fallbackPath;
    }

    private static bool TryValidateContainerDownloadPath(string path, bool requireMountedVolume, out string validatedPath)
    {
        validatedPath = NormalizeContainerPath(path);
        if (requireMountedVolume && !IsPathBackedByMountedVolume(validatedPath))
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(validatedPath);
            return IsDirectoryWritable(validatedPath);
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return false;
        }
    }

    private static bool IsRunningInContainer()
    {
        var env = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER");
        if (string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return File.Exists("/.dockerenv");
    }

    private static bool IsDirectoryWritable(string path)
    {
        try
        {
            var probePath = Path.Join(path, $".write-test-{Guid.NewGuid():N}");
            using var probeStream = File.Create(probePath);

            File.Delete(probePath);
            return true;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            // Writable checks are best-effort; callers interpret false as "path cannot be used".
            return false;
        }
    }

    private static string NormalizeContainerPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return ContainerDownloadsPath;
        }

        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return path.Trim();
        }
    }

    private static bool IsLegacyContainerDownloadLocation(string path)
    {
        var normalized = path
            .Trim()
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        return string.Equals(normalized, LegacyContainerDownloadsPath, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPathBackedByMountedVolume(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            return true;
        }

        var fullPath = NormalizeContainerPath(path);
        var hasNonRootMount = false;
        foreach (var mountPoint in EnumerateLinuxMountPoints())
        {
            if (string.Equals(mountPoint, "/", StringComparison.Ordinal))
            {
                continue;
            }

            hasNonRootMount = true;
            if (IsPathUnderRoot(fullPath, mountPoint))
            {
                return true;
            }
        }

        // If we cannot discover mount points, defer to writable check.
        return !hasNonRootMount;
    }

    private static IEnumerable<string> EnumerateLinuxMountPoints()
    {
        const string mountInfoPath = "/proc/self/mountinfo";
        if (!File.Exists(mountInfoPath))
        {
            yield break;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(mountInfoPath))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var separatorIndex = line.IndexOf(" - ", StringComparison.Ordinal);
            var head = separatorIndex >= 0 ? line[..separatorIndex] : line;
            var parts = head.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5)
            {
                continue;
            }

            var mountPoint = UnescapeMountInfoPath(parts[4]);
            if (string.IsNullOrWhiteSpace(mountPoint))
            {
                continue;
            }

            string normalized;
            try
            {
                normalized = Path.GetFullPath(mountPoint);
            }
            catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                normalized = mountPoint;
            }

            if (seen.Add(normalized))
            {
                yield return normalized;
            }
        }
    }

    private static bool IsPathUnderRoot(string path, string root)
    {
        var normalizedPath = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(normalizedPath) || string.IsNullOrWhiteSpace(normalizedRoot))
        {
            return false;
        }

        if (string.Equals(normalizedPath, normalizedRoot, StringComparison.Ordinal))
        {
            return true;
        }

        var rootedPrefix = normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(rootedPrefix, StringComparison.Ordinal);
    }

    private static string UnescapeMountInfoPath(string value)
    {
        if (string.IsNullOrEmpty(value) || value.IndexOf('\\') < 0)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        var index = 0;
        while (index < value.Length)
        {
            if (TryDecodeMountInfoEscape(value, index, out var decodedChar))
            {
                builder.Append(decodedChar);
                index += 4;
                continue;
            }

            builder.Append(value[index]);
            index++;
        }

        return builder.ToString();
    }

    private static bool TryDecodeMountInfoEscape(string value, int index, out char decodedChar)
    {
        decodedChar = default;
        if (value[index] != '\\'
            || index + 3 >= value.Length
            || !IsOctalDigit(value[index + 1])
            || !IsOctalDigit(value[index + 2])
            || !IsOctalDigit(value[index + 3]))
        {
            return false;
        }

        var octal = value.Substring(index + 1, 3);
        decodedChar = (char)Convert.ToInt32(octal, 8);
        return true;
    }

    private static bool IsOctalDigit(char value)
    {
        return value is >= '0' and <= '7';
    }

    private static string RewriteLegacyHomeUserPath(string path)
    {
        const string legacyPrefix = "/home/user";
        if (!path.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)?.Trim();
        if (string.IsNullOrWhiteSpace(userProfile)
            || string.Equals(userProfile, legacyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        var suffix = path.Length > legacyPrefix.Length
            ? path[legacyPrefix.Length..].TrimStart('/', '\\')
            : string.Empty;
        if (string.IsNullOrWhiteSpace(suffix))
        {
            return userProfile;
        }

        return Path.Join(userProfile, suffix.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar));
    }

    public DeezSpoTagSettings ResetToDefaults()
    {
        var defaultSettings = GetStaticDefaultSettings();
        CheckAndFixSettings(defaultSettings, out _);
        SaveSettings(defaultSettings);
        return defaultSettings;
    }

    /// <summary>
    /// Get default settings exactly like deezspotag DEFAULT_SETTINGS
    /// </summary>
    public static DeezSpoTagSettings GetStaticDefaultSettings()
    {
        return new DeezSpoTagSettings();
    }

    public static string GenerateApiToken()
    {
        var bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    public T? GetSetting<T>(string settingName)
    {
        var settings = LoadSettings();
        var property = typeof(DeezSpoTagSettings).GetProperty(settingName);
        if (property != null)
        {
            var value = property.GetValue(settings);
            if (value is T typedValue)
            {
                return typedValue;
            }
        }
        return default!;
    }

    public static object GetTemplateVariables()
    {
        return new
        {
            track = new[]
            {
                "%title%", "%artist%", "%artists%", "%allartists%", "%mainartists%", "%featartists%",
                "%album%", "%albumartist%", "%tracknumber%", "%tracktotal%", "%discnumber%", "%disctotal%",
                "%genre%", "%year%", "%date%", "%bpm%", "%label%", "%isrc%", "%upc%", "%explicit%",
                "%track_id%", "%album_id%", "%artist_id%", "%playlist_id%", "%position%"
            },
            album = new[]
            {
                "%album_id%", "%genre%", "%album%", "%artist%", "%artist_id%", "%root_artist%",
                "%root_artist_id%", "%tracktotal%", "%disctotal%", "%type%", "%upc%", "%explicit%",
                "%label%", "%year%", "%date%", "%bitrate%"
            },
            playlist = new[]
            {
                "%playlist%", "%playlist_id%", "%owner%", "%owner_id%", "%year%", "%date%", "%explicit%"
            }
        };
    }

    public static bool IsValidTemplate(string template)
    {
        return !string.IsNullOrWhiteSpace(template);
    }

    private static string NormalizeLyricsFallbackOrder(string? fallbackOrder)
    {
        var parsed = (fallbackOrder ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(DeezSpoTag.Services.Download.Utils.LyricsProviderRegistry.NormalizeOrEmpty)
            .Where(static provider => provider.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (parsed.Count == 0)
        {
            parsed.AddRange(CanonicalLyricsProviders);
        }

        return string.Join(",", parsed);
    }

    private static string NormalizeLyricsTypeSelection(string? value)
    {
        var parsed = (value ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeLyricsTypeToken)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (parsed.Count == 0)
        {
            parsed.AddRange(CanonicalLyricsTypes);
        }

        return string.Join(",", parsed);
    }

    private static string NormalizeLyricsTypeToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return string.Empty;
        }

        return token.Trim().ToLowerInvariant() switch
        {
            var known when CanonicalLyricsTypes.Contains(known, StringComparer.OrdinalIgnoreCase) => known,
            "synced-lyrics" => "lyrics",
            "time-synced-lyrics" => SyllableLyricsType,
            "timesynced-lyrics" => SyllableLyricsType,
            "time_synced_lyrics" => SyllableLyricsType,
            "syllablelyrics" => SyllableLyricsType,
            "ttml" => TtmlLyricsType,
            "ttmllyrics" => TtmlLyricsType,
            "ttml_lyrics" => TtmlLyricsType,
            "unsunsynced-lyrics" => UnsyncedLyricsType,
            "unsyncedlyrics" => UnsyncedLyricsType,
            "unsynced" => UnsyncedLyricsType,
            "unsynchronized-lyrics" => UnsyncedLyricsType,
            "unsynchronised-lyrics" => UnsyncedLyricsType,
            _ => string.Empty
        };
    }

    private static string NormalizeLyricsFormatSelection(string? value)
    {
        var parsed = new List<string>();
        foreach (var token in (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            parsed.AddRange(NormalizeLyricsFormatToken(token));
        }

        parsed = parsed
            .Where(static format => !string.IsNullOrWhiteSpace(format))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (parsed.Count == 0)
        {
            parsed.Add("lrc");
            parsed.Add("ttml");
        }

        return string.Join(",", parsed);
    }

    private static bool LyricsFormatSelectionImpliesEnhanced(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        foreach (var token in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (token.Trim().ToLowerInvariant())
            {
                case "elrc":
                case "enhanced-lrc":
                case "enhanced-synchronized-lyrics":
                case "enhanced-synchronised-lyrics":
                case "both":
                case "richlyrics":
                case "rich-lyrics":
                case "lyrics":
                case "all":
                    return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<string> NormalizeLyricsFormatToken(string? token)
    {
        var normalized = token?.Trim().ToLowerInvariant();
        return normalized switch
        {
            var known when !string.IsNullOrWhiteSpace(known) && CanonicalLyricsFormats.Contains(known, StringComparer.OrdinalIgnoreCase) => [known],
            "standard-lrc" => ["lrc"],
            "synced" => ["lrc"],
            "synced-lyrics" => ["lrc"],
            "elrc" => ["lrc"],
            "enhanced-lrc" => ["lrc"],
            "enhanced-synchronized-lyrics" => ["lrc"],
            "enhanced-synchronised-lyrics" => ["lrc"],
            "both" => ["lrc", "ttml"],
            "richlyrics" => ["lrc", "ttml"],
            "rich-lyrics" => ["lrc", "ttml"],
            "lyrics" => ["lrc", "ttml"],
            "lrc+ttml" => ["lrc", "ttml"],
            "ttml+lrc" => ["lrc", "ttml"],
            "all" => ["lrc", "ttml"],
            _ => []
        };
    }

}
