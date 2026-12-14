using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;

namespace DeezSpoTag.Web.Services;

public sealed class UserPreferencesStore
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly string _dbConnectionString;
    private readonly string _legacyFilePath;
    private readonly ILogger<UserPreferencesStore> _logger;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public UserPreferencesStore(IWebHostEnvironment env, ILogger<UserPreferencesStore> logger)
    {
        _logger = logger;
        var dataRoot = AppDataPaths.GetDataRoot(env);
        Directory.CreateDirectory(dataRoot);
        _legacyFilePath = Path.Join(dataRoot, "user-preferences.json");
        var dbPath = Path.Join(dataRoot, "user-preferences.db");
        var connectionBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _dbConnectionString = connectionBuilder.ToString();
    }

    public async Task<UserPreferencesDto> LoadAsync()
    {
        await _lock.WaitAsync();
        try
        {
            await using var connection = new SqliteConnection(_dbConnectionString);
            await connection.OpenAsync();
            await EnsureSchemaAsync(connection);
            await MigrateLegacyJsonIfNeededAsync(connection);

            var command = connection.CreateCommand();
            command.CommandText = "SELECT payload_json FROM user_preferences WHERE id = 1;";
            var result = await command.ExecuteScalarAsync();
            if (result is not string json || string.IsNullOrWhiteSpace(json))
            {
                return new UserPreferencesDto();
            }

            var preferences = JsonSerializer.Deserialize<UserPreferencesDto>(json, _jsonOptions)
                ?? new UserPreferencesDto();
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("metadataCacheRefreshIntervalDays", out _)
                && document.RootElement.TryGetProperty("metadataUpdaterIntervalDays", out var legacyInterval)
                && legacyInterval.TryGetInt32(out var intervalDays))
            {
                preferences.MetadataCacheRefreshIntervalDays = intervalDays;
                preferences.MetadataTargetUpdateIntervalDays = intervalDays;
            }
            return preferences;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load user preferences.");
            return new UserPreferencesDto();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SaveAsync(UserPreferencesDto prefs)
    {
        await _lock.WaitAsync();
        try
        {
            await using var connection = new SqliteConnection(_dbConnectionString);
            await connection.OpenAsync();
            await EnsureSchemaAsync(connection);

            var json = JsonSerializer.Serialize(prefs, _jsonOptions);
            var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO user_preferences(id, payload_json, updated_utc)
                VALUES (1, @payload, @updatedUtc)
                ON CONFLICT(id) DO UPDATE SET
                    payload_json = excluded.payload_json,
                    updated_utc = excluded.updated_utc;
                """;
            command.Parameters.AddWithValue("@payload", json);
            command.Parameters.AddWithValue("@updatedUtc", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();

            if (File.Exists(_legacyFilePath))
            {
                File.Delete(_legacyFilePath);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to save user preferences.");
        }
        finally
        {
            _lock.Release();
        }
    }

    private static async Task EnsureSchemaAsync(SqliteConnection connection)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS user_preferences (
                id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
                payload_json TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync();
    }

    private async Task MigrateLegacyJsonIfNeededAsync(SqliteConnection connection)
    {
        var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM user_preferences WHERE id = 1;";
        var existingCount = Convert.ToInt64(await check.ExecuteScalarAsync() ?? 0L);
        if (existingCount > 0 || !File.Exists(_legacyFilePath))
        {
            return;
        }

        try
        {
            var legacyJson = await File.ReadAllTextAsync(_legacyFilePath);
            var migrated = JsonSerializer.Deserialize<UserPreferencesDto>(legacyJson, _jsonOptions) ?? new UserPreferencesDto();
            var payloadJson = JsonSerializer.Serialize(migrated, _jsonOptions);

            var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO user_preferences(id, payload_json, updated_utc)
                VALUES (1, @payload, @updatedUtc);
                """;
            insert.Parameters.AddWithValue("@payload", payloadJson);
            insert.Parameters.AddWithValue("@updatedUtc", DateTimeOffset.UtcNow.ToString("O"));
            await insert.ExecuteNonQueryAsync();

            File.Delete(_legacyFilePath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to migrate legacy user preferences JSON.");
        }
    }
}

public sealed class UserPreferencesDto
{
    // UI / Layout
    public string Theme { get; set; } = "blue";

    /// <summary>
    /// Futuristic Dark Glassmorphism layer (edge-lit atmosphere plus
    /// translucent glass surfaces) over the retained colour theme. Enabled
    /// by default: stored payloads without the field deserialize as true,
    /// so existing users get it on the next publication unless they turn
    /// it off in the Themes panel. Applied pre-paint as the
    /// glass-futuristic class in _CommonHeadAssets.
    /// </summary>
    public bool FuturisticGlassEnabled { get; set; } = true;
    public bool SidebarCollapsed { get; set; } = false;
    public bool TabsPreferenceEnabled { get; set; } = true;
    public List<string> DisabledLoginPlatforms { get; set; } = new();
    public long? PwaPromptDismissedAt { get; set; }

    /// <summary>
    /// Set once the app has been observed running as an installed web app (an app
    /// display mode was matched, or the browser fired appinstalled). The install
    /// prompt stays hidden while this is set, and it is cleared again when the
    /// browser reports the app as installable again through beforeinstallprompt.
    /// </summary>
    public long? PwaInstalledAt { get; set; }

    // AutoTag
    public List<string> AutoTagSelectedPlatforms { get; set; } = new();
    public JsonElement? AutoTagPreferences { get; set; }
    public string? AutoTagActiveProfileId { get; set; }

    // Download
    public string? DownloadDestinationFolderId { get; set; }
    public string? DownloadDestinationStereoFolderId { get; set; }
    public string? DownloadDestinationAtmosFolderId { get; set; }
    public string AppleDownloadNotificationMode { get; set; } = "detailed";

    // Remembered tab state
    public Dictionary<string, string> TabSelections { get; set; } = new();

    // QuickTag
    public List<string> QuickTagColumns { get; set; } = new();
    public string? QuickTagColumnPreset { get; set; }
    public string? QuickTagTagSourceProvider { get; set; }
    public string? QuickTagSourceTemplate { get; set; }
    public int? QuickTagPanelLeftWidth { get; set; }
    public int? QuickTagPanelRightWidth { get; set; }

    // LRC Editor
    public bool LrcEditorMerge { get; set; } = false;

    // Library
    public string? LibraryAlbumDestinationFolderId { get; set; }
    public string? LibraryArtistAtmosSource { get; set; }
    public string? LibraryArtistVideoSource { get; set; }

    // Audio
    public int PreviewVolume { get; set; } = 100;

    // Activities / Artist Metadata Updater
    public List<string> MetadataUpdaterTargets { get; set; } = new() { "plex" };
    public string MetadataUpdaterSource { get; set; } = "auto";
    public string? MetadataUpdaterFolderId { get; set; }
    public int MetadataCacheRefreshIntervalDays { get; set; } = 30;
    public int MetadataTargetUpdateIntervalDays { get; set; } = 30;
    public bool MetadataUpdaterIncludeAvatar { get; set; } = true;
    public bool MetadataUpdaterIncludeBackground { get; set; } = true;
    public bool MetadataUpdaterIncludeBio { get; set; } = false;
    public bool MetadataUpdaterIncludePopularSongs { get; set; } = false;
    public bool MetadataUpdaterIncludeDiscography { get; set; } = false;
    public bool MetadataUpdaterMissingArtistArtworkOnly { get; set; } = false;
    public bool MetadataUpdaterOcrTextArtBlocking { get; set; } = true;
    public bool MetadataUpdaterSaveArtistFolderImage { get; set; } = false;

    /// <summary>
    /// Optional deep refresh cadence: when due, cache refresh runs with
    /// forceProviderRefresh so every artwork provider is re-queried regardless of the
    /// 7-day freshness skip. 0 disables deep refresh.
    /// </summary>
    public int MetadataDeepRefreshIntervalDays { get; set; } = 0;

    // Home / Search
    public JsonElement? SpotiflacRecentSearches { get; set; }

    // Settings / Media server library PIN
    public string? MediaServerLibraryPinHash { get; set; }
    public string? MediaServerLibraryPinSalt { get; set; }
}
