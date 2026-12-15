using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Library;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class LibraryDbWatchlistMigrationTest : IAsyncLifetime
{
    private string _tempRoot = string.Empty;
    private string _dbPath = string.Empty;
    private IConfiguration _configuration = default!;

    public Task InitializeAsync()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "deezspotag-watch-migration-tests-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempRoot);
        _dbPath = Path.Join(_tempRoot, "library.db");
        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={_dbPath}"
            })
            .Build();
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_tempRoot) && Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup.
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task EnsureSchema_PreparationUpgradePreservesLegacyRequestsAndIsIdempotent()
    {
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE watchlist_reconciliation_request (
                  kind TEXT NOT NULL, source TEXT NOT NULL DEFAULT '', identifier TEXT NOT NULL DEFAULT '',
                  status TEXT NOT NULL DEFAULT 'pending', attempt_count INTEGER NOT NULL DEFAULT 0,
                  next_attempt_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, lease_owner TEXT,
                  lease_until_utc TEXT, last_error TEXT, created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                  updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, PRIMARY KEY(kind,source,identifier));
                INSERT INTO watchlist_reconciliation_request(kind,source,identifier) VALUES('playlist','spotify','legacy');
                """;
            await command.ExecuteNonQueryAsync();
        }
        var schema = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await schema.EnsureSchemaAsync();
        await schema.EnsureSchemaAsync();
        var repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);
        var request = Assert.Single(await repository.GetWatchlistReconciliationRequestsAsync());
        Assert.Equal("legacy", request.Identifier);
        Assert.Equal("fetch", request.Stage);
        Assert.Null(request.PreparedSnapshotJson);
        var claimed = Assert.Single(await repository.ClaimDueWatchlistReconciliationRequestsAsync(1, TimeSpan.FromMinutes(1), "migrated-worker"));
        Assert.Equal(1, await repository.CompleteClaimedWatchlistReconciliationRequestsAsync([claimed], "migrated-worker"));
    }

    [Fact]
    public async Task EnsureSchema_NormalizesLegacyWatchlistKeys_And_EnsuresIndexes()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
INSERT INTO playlist_watchlist (source, source_id, name) VALUES (' SPOTIFY ', ' pl-123 ', 'One');
INSERT INTO playlist_watchlist (source, source_id, name) VALUES ('spotify', 'pl-123', 'Two');
INSERT INTO playlist_watch_preferences (source, source_id) VALUES (' SPOTIFY ', ' pl-123 ');
INSERT INTO playlist_watch_preferences (source, source_id) VALUES ('spotify', 'pl-123');
INSERT INTO playlist_watch_track (source, source_id, track_source_id, status) VALUES (' SPOTIFY ', ' pl-123 ', ' tr-1 ', 'queued');
INSERT INTO playlist_watch_track (source, source_id, track_source_id, status) VALUES ('spotify', 'pl-123', 'tr-1', 'completed');
INSERT INTO watchlist_history (source, watch_type, source_id, name, collection_type, track_count, status)
VALUES (' SPOTIFY ', 'playlist', ' pl-123 ', 'Legacy', 'playlist', 1, 'queued');
INSERT INTO artist_watchlist (artist_id, artist_name, spotify_id, deezer_id)
VALUES (1, 'Artist One', ' sp-1 ', ' dz-1 ');
";
            await command.ExecuteNonQueryAsync();
        }

        // Re-run schema to execute migrations against legacy rows.
        await dbService.EnsureSchemaAsync();

        var repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);
        Assert.True(await repository.IsPlaylistWatchlistedAsync("spotify", "pl-123"));

        var watchlist = await repository.GetPlaylistWatchlistAsync();
        var matching = watchlist.Where(item => item.Source == "spotify" && item.SourceId == "pl-123").ToList();
        Assert.Single(matching);

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();

            Assert.True(await IndexExistsAsync(connection, "idx_artist_watchlist_spotify_id"));
            Assert.True(await IndexExistsAsync(connection, "idx_artist_watchlist_deezer_id"));
            Assert.True(await IndexExistsAsync(connection, "idx_playlist_watchlist_created"));
            Assert.True(await IndexExistsAsync(connection, "idx_playlist_watch_preferences_updated"));
            Assert.True(await IndexExistsAsync(connection, "idx_playlist_watch_state_updated"));
            Assert.True(await IndexExistsAsync(connection, "idx_playlist_watch_track_source_status"));
            Assert.True(await IndexExistsAsync(connection, "idx_watchlist_history_source_created"));
            Assert.True(await IndexExistsAsync(connection, "idx_watchlist_sync_job_due"));
            Assert.True(await IndexExistsAsync(connection, "idx_watchlist_reconciliation_request_updated"));
            Assert.True(await TableExistsAsync(connection, "playlist_watch_artwork_state"));
            Assert.True(await TableExistsAsync(connection, "playlist_watch_artwork_target_state"));

            await using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT source, source_id FROM playlist_watch_preferences LIMIT 1;
SELECT source, source_id, track_source_id FROM playlist_watch_track WHERE source='spotify' AND source_id='pl-123' LIMIT 1;
SELECT source, source_id FROM watchlist_history ORDER BY id DESC LIMIT 1;
SELECT spotify_id, deezer_id FROM artist_watchlist WHERE artist_id=1;";
            await using var reader = await command.ExecuteReaderAsync();

            Assert.True(await reader.ReadAsync());
            Assert.Equal("spotify", reader.GetString(0));
            Assert.Equal("pl-123", reader.GetString(1));

            Assert.True(await reader.NextResultAsync());
            Assert.True(await reader.ReadAsync());
            Assert.Equal("spotify", reader.GetString(0));
            Assert.Equal("pl-123", reader.GetString(1));
            Assert.Equal("tr-1", reader.GetString(2));

            Assert.True(await reader.NextResultAsync());
            Assert.True(await reader.ReadAsync());
            Assert.Equal("spotify", reader.GetString(0));
            Assert.Equal("pl-123", reader.GetString(1));

            Assert.True(await reader.NextResultAsync());
            Assert.True(await reader.ReadAsync());
            Assert.Equal("sp-1", reader.GetString(0));
            Assert.Equal("dz-1", reader.GetString(1));
        }
    }

    [Fact]
    public async Task EnsureSchema_MergesDuplicateArtistWatchRowsIntoCurrentCanonicalArtist()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
DROP INDEX idx_artist_watchlist_spotify_id;
DROP INDEX idx_artist_watchlist_deezer_id;
INSERT INTO artist(id,name) VALUES (1211,'50 Cent');
INSERT INTO artist_source(artist_id,source,source_id) VALUES (1211,'spotify','3q7HBObVc0L8jNeTe5Gofh');
INSERT INTO artist_watchlist(artist_id,artist_name,spotify_id,destination_folder_id,preferred_engine)
VALUES (57,'50 Cent','3q7HBObVc0L8jNeTe5Gofh',7,'tidal'),
       (1211,'50 Cent','3q7HBObVc0L8jNeTe5Gofh',NULL,NULL);
INSERT INTO artist_watch_album(artist_id,source,album_source_id) VALUES (57,'spotify','album-1');
INSERT INTO artist_watch_state(artist_id,last_run_status) VALUES (57,'complete');";
            await command.ExecuteNonQueryAsync();
        }

        await dbService.EnsureSchemaAsync();

        await using var verify = new SqliteConnection($"Data Source={_dbPath}");
        await verify.OpenAsync();
        await using var commandVerify = verify.CreateCommand();
        commandVerify.CommandText = @"
SELECT COUNT(*), MIN(artist_id), MAX(destination_folder_id), MAX(preferred_engine)
FROM artist_watchlist WHERE spotify_id='3q7HBObVc0L8jNeTe5Gofh';
SELECT artist_id FROM artist_watch_album WHERE album_source_id='album-1';
SELECT artist_id FROM artist_watch_state WHERE last_run_status='complete';
SELECT COUNT(*) FROM pragma_index_list('artist_watchlist') WHERE name='idx_artist_watchlist_spotify_id' AND [unique]=1;";
        await using var reader = await commandVerify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal(1211, reader.GetInt64(1));
        Assert.Equal(7, reader.GetInt64(2));
        Assert.Equal("tidal", reader.GetString(3));
        Assert.True(await reader.NextResultAsync());
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1211, reader.GetInt64(0));
        Assert.True(await reader.NextResultAsync());
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1211, reader.GetInt64(0));
        Assert.True(await reader.NextResultAsync());
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt32(0));
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string tableName)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=@name LIMIT 1;";
        command.Parameters.AddWithValue("name", tableName);
        return await command.ExecuteScalarAsync() is not null;
    }

    [Fact]
    public async Task EnsureSchema_MigratesResolvedLegacyIdentityRowsAndDropsDuplicateLedger()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
CREATE TABLE watchlist_shared_identity (
    local_track_id INTEGER NOT NULL,
    target_service TEXT NOT NULL,
    target_item_id TEXT,
    status TEXT NOT NULL,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY(local_track_id,target_service)
);
INSERT INTO watchlist_shared_identity(local_track_id,target_service,target_item_id,status)
VALUES (701,'plex','plex-701','resolved'),(702,'plex',NULL,'pending_refresh');";
            await command.ExecuteNonQueryAsync();
        }

        await dbService.EnsureSchemaAsync();

        await using var verify = new SqliteConnection($"Data Source={_dbPath}");
        await verify.OpenAsync();
        Assert.False(await TableExistsAsync(verify, "watchlist_shared_identity"));
        await using var migrated = verify.CreateCommand();
        migrated.CommandText = @"
SELECT track_id,service,target_item_id
FROM media_server_track_metadata
WHERE track_id IN (701,702)
ORDER BY track_id;";
        await using var reader = await migrated.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(701, reader.GetInt64(0));
        Assert.Equal("plex", reader.GetString(1));
        Assert.Equal("plex-701", reader.GetString(2));
        Assert.False(await reader.ReadAsync());
    }

    [Fact]
    public async Task EnsureSchema_AddsAndBackfillsWatchTrackUpdatedAt_ForLegacyDatabase()
    {
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
CREATE TABLE playlist_watch_track (
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    track_source_id TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'queued',
    PRIMARY KEY (source, source_id, track_source_id)
);
INSERT INTO playlist_watch_track (source, source_id, track_source_id, status)
VALUES ('spotify', 'legacy-playlist', 'legacy-track', 'queued');";
            await command.ExecuteNonQueryAsync();
        }

        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        await using var verifyConnection = new SqliteConnection($"Data Source={_dbPath}");
        await verifyConnection.OpenAsync();
        await using var verifyCommand = verifyConnection.CreateCommand();
        verifyCommand.CommandText = @"
SELECT updated_at
FROM playlist_watch_track
WHERE source = 'spotify'
  AND source_id = 'legacy-playlist'
  AND track_source_id = 'legacy-track';";
        var updatedAt = await verifyCommand.ExecuteScalarAsync();

        Assert.False(string.IsNullOrWhiteSpace(Convert.ToString(updatedAt)));

        await using var migrationCommand = verifyConnection.CreateCommand();
        migrationCommand.CommandText = @"
SELECT
    EXISTS(SELECT 1 FROM pragma_table_info('playlist_watch_track') WHERE name='source_position'),
    EXISTS(SELECT 1 FROM pragma_table_info('playlist_watch_track') WHERE name='candidate_revision'),
    EXISTS(SELECT 1 FROM pragma_table_info('playlist_watch_track') WHERE name='mapping_status'),
    EXISTS(SELECT 1 FROM sqlite_master WHERE type='index' AND name='idx_playlist_watch_track_admission');";
        await using var migrationReader = await migrationCommand.ExecuteReaderAsync();
        Assert.True(await migrationReader.ReadAsync());
        Assert.Equal(1L, migrationReader.GetInt64(0));
        Assert.Equal(1L, migrationReader.GetInt64(1));
        Assert.Equal(1L, migrationReader.GetInt64(2));
        Assert.Equal(1L, migrationReader.GetInt64(3));
    }

    [Fact]
    public async Task EnsureSchema_MigratesLegacySingleTargetStateAndSyncJobsToPerTargetStorage()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
INSERT INTO playlist_watchlist (source, source_id, name)
VALUES ('spotify', 'legacy-targets', 'Legacy Targets');
INSERT INTO playlist_watch_preferences (source, source_id, service, sync_targets_json)
VALUES ('spotify', 'legacy-targets', 'plex', '[""plex"",""jellyfin""]');
INSERT INTO playlist_watch_track (source, source_id, track_source_id, status, local_track_id, identity_status)
VALUES ('spotify', 'legacy-targets', 'track-1', 'completed', 42, 'identity_verified');
ALTER TABLE playlist_watch_track ADD COLUMN target_service TEXT;
ALTER TABLE playlist_watch_track ADD COLUMN target_playlist_id TEXT;
ALTER TABLE playlist_watch_track ADD COLUMN target_item_id TEXT;
ALTER TABLE playlist_watch_track ADD COLUMN sync_status TEXT;
UPDATE playlist_watch_track
SET target_service='plex', target_playlist_id='plex-list', target_item_id='plex-track', sync_status='playlist_synced'
WHERE source='spotify' AND source_id='legacy-targets' AND track_source_id='track-1';
DROP INDEX IF EXISTS idx_watchlist_sync_job_due;
DROP TABLE watchlist_sync_job;
CREATE TABLE watchlist_sync_job (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    source TEXT NOT NULL,
    playlist_id TEXT NOT NULL,
    track_id TEXT NOT NULL,
    destination_folder_id BIGINT,
    final_file_paths_json TEXT,
    attempt_count INTEGER NOT NULL DEFAULT 0,
    next_attempt_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    last_error TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (source, playlist_id, track_id)
);
INSERT INTO watchlist_sync_job (source, playlist_id, track_id)
VALUES ('spotify', 'legacy-targets', 'track-1');";
            await command.ExecuteNonQueryAsync();
        }

        await dbService.EnsureSchemaAsync();

        await using var verifyConnection = new SqliteConnection($"Data Source={_dbPath}");
        await verifyConnection.OpenAsync();
        await using var verifyCommand = verifyConnection.CreateCommand();
        verifyCommand.CommandText = @"
SELECT COUNT(*) FROM pragma_table_info('playlist_watch_track')
WHERE name IN ('target_service', 'target_playlist_id', 'target_item_id', 'sync_status');
SELECT target_service, target_playlist_id, target_item_id, sync_status
FROM playlist_watch_target_membership
WHERE source='spotify' AND source_id='legacy-targets' AND track_source_id='track-1';
SELECT group_concat(target_service, ',')
FROM (SELECT target_service FROM watchlist_sync_job ORDER BY target_service);
SELECT COUNT(*) FROM pragma_table_info('watchlist_sync_job')
WHERE name IN ('queue_uuid', 'lease_owner', 'status', 'lease_until_utc');
SELECT COUNT(*) FROM sqlite_master
WHERE type='table' AND name='watchlist_reconciliation_request';";
        await using var reader = await verifyCommand.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0, reader.GetInt32(0));
        Assert.True(await reader.NextResultAsync());
        Assert.True(await reader.ReadAsync());
        Assert.Equal("plex", reader.GetString(0));
        Assert.Equal("plex-list", reader.GetString(1));
        Assert.Equal("plex-track", reader.GetString(2));
        Assert.Equal("playlist_synced", reader.GetString(3));
        Assert.True(await reader.NextResultAsync());
        Assert.True(await reader.ReadAsync());
        Assert.Equal("jellyfin,plex", reader.GetString(0));
        Assert.True(await reader.NextResultAsync());
        Assert.True(await reader.ReadAsync());
        Assert.Equal(4, reader.GetInt32(0));
        Assert.True(await reader.NextResultAsync());
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt32(0));
    }

    [Fact]
    public async Task EnsureSchema_UpgradesLegacyManualUnavailableRetrySchemaBeforeCreatingIndex()
    {
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
CREATE TABLE manual_unavailable_track (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    queue_uuid TEXT NOT NULL UNIQUE,
    title TEXT NOT NULL,
    artist TEXT NOT NULL,
    album TEXT,
    album_artist TEXT,
    isrc TEXT,
    engine TEXT,
    source_service TEXT,
    source_url TEXT,
    deezer_track_id TEXT,
    spotify_track_id TEXT,
    apple_track_id TEXT,
    qobuz_track_id TEXT,
    tidal_track_id TEXT,
    amazon_track_id TEXT,
    destination_folder_id INTEGER,
    expected_final_path TEXT,
    quality TEXT,
    content_type TEXT,
    reason TEXT,
    payload_json TEXT,
    first_unavailable_at_utc TEXT NOT NULL,
    added_at_utc TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL
);
INSERT INTO manual_unavailable_track (
    queue_uuid, title, artist, first_unavailable_at_utc, added_at_utc, updated_at_utc)
VALUES (
    'legacy-queue', 'Legacy Track', 'Legacy Artist',
    '2026-07-01T00:00:00+00:00', '2026-07-01T00:00:00+00:00', '2026-07-01T00:00:00+00:00');";
            await command.ExecuteNonQueryAsync();
        }

        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        await using var verifyConnection = new SqliteConnection($"Data Source={_dbPath}");
        await verifyConnection.OpenAsync();
        Assert.True(await IndexExistsAsync(verifyConnection, "idx_manual_unavailable_track_retry"));

        await using var verifyCommand = verifyConnection.CreateCommand();
        verifyCommand.CommandText = @"
SELECT next_retry_at_utc, title
FROM manual_unavailable_track
WHERE queue_uuid = 'legacy-queue';";
        await using var reader = await verifyCommand.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.False(await reader.IsDBNullAsync(0));
        Assert.Equal("Legacy Track", reader.GetString(1));
    }

    [Fact]
    public async Task EnsureSchema_UpgradesLegacyWatchlistHistoryBeforeCreatingItemKeyIndex()
    {
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
CREATE TABLE watchlist_history (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    source TEXT NOT NULL,
    watch_type TEXT NOT NULL,
    source_id TEXT NOT NULL,
    name TEXT NOT NULL,
    collection_type TEXT NOT NULL,
    track_count INTEGER NOT NULL,
    status TEXT NOT NULL,
    artist_name TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);
INSERT INTO watchlist_history (
    source, watch_type, source_id, name, collection_type, track_count, status)
VALUES (
    ' SPOTIFY ', 'playlist', ' legacy-playlist ', 'Legacy Playlist', 'playlist', 3, 'queued');";
            await command.ExecuteNonQueryAsync();
        }

        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        await using var verifyConnection = new SqliteConnection($"Data Source={_dbPath}");
        await verifyConnection.OpenAsync();
        Assert.True(await IndexExistsAsync(verifyConnection, "idx_watchlist_history_item_created"));

        await using var verifyCommand = verifyConnection.CreateCommand();
        verifyCommand.CommandText = @"
SELECT source, source_id, item_key
FROM watchlist_history
WHERE name = 'Legacy Playlist';";
        await using var reader = await verifyCommand.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("spotify", reader.GetString(0));
        Assert.Equal("legacy-playlist", reader.GetString(1));
        Assert.Equal("playlist:spotify:legacy-playlist", reader.GetString(2));
    }

    private static readonly string[] ManualUnavailableMetadataColumns =
    [
        "cover_url",
        "duration_ms",
        "track_number",
        "track_total",
        "disc_number",
        "disc_total",
        "release_date",
        "explicit"
    ];

    /// <summary>
    /// Behavioural counterpart to the library.sql source assertions: a database created from the
    /// running code, inspected through SQLite itself.
    /// </summary>
    [Fact]
    public async Task EnsureSchema_CreatesManualUnavailableMetadataColumnsOnAFreshDatabase()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        var columns = await ReadColumnNamesAsync(connection, "manual_unavailable_track");

        foreach (var column in ManualUnavailableMetadataColumns)
        {
            Assert.Contains(column, columns);
        }
    }

    [Fact]
    public async Task EnsureSchema_BackfillsManualUnavailableMetadataFromLegacyPayload()
    {
        await CreateLegacyManualUnavailableTableAsync(
            "legacy-queue",
            @"{""Cover"":""https://example.test/original-album.jpg"",""DurationSeconds"":205," +
            @"""TrackNumber"":4,""TrackTotal"":12,""DiscNumber"":2,""DiscTotal"":3," +
            @"""ReleaseDate"":""2025-07-18"",""Explicit"":true}");

        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT cover_url, duration_ms, track_number, track_total, disc_number, disc_total, release_date, explicit
FROM manual_unavailable_track
WHERE queue_uuid = 'legacy-queue';";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("https://example.test/original-album.jpg", reader.GetString(0));
        Assert.Equal(205000, reader.GetInt32(1));
        Assert.Equal(4, reader.GetInt32(2));
        Assert.Equal(12, reader.GetInt32(3));
        Assert.Equal(2, reader.GetInt32(4));
        Assert.Equal(3, reader.GetInt32(5));
        Assert.Equal("2025-07-18", reader.GetString(6));
        Assert.Equal(1, reader.GetInt32(7));
    }

    [Fact]
    public async Task EnsureSchema_BackfillsManualUnavailableMetadataFromCamelCasePayload()
    {
        await CreateLegacyManualUnavailableTableAsync(
            "camel-queue",
            @"{""coverUrl"":""https://example.test/camel.jpg"",""durationMs"":42000," +
            @"""spotifyTrackNumber"":7,""spotifyTotalTracks"":9,""spotifyDiscNumber"":1," +
            @"""release_date"":""2024-01-02"",""explicit_lyrics"":""true""}");

        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT cover_url, duration_ms, track_number, track_total, disc_number, release_date, explicit
FROM manual_unavailable_track
WHERE queue_uuid = 'camel-queue';";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("https://example.test/camel.jpg", reader.GetString(0));
        Assert.Equal(42000, reader.GetInt32(1));
        Assert.Equal(7, reader.GetInt32(2));
        Assert.Equal(9, reader.GetInt32(3));
        Assert.Equal(1, reader.GetInt32(4));
        Assert.Equal("2024-01-02", reader.GetString(5));
        Assert.Equal(1, reader.GetInt32(6));
    }

    [Fact]
    public async Task EnsureSchema_DoesNotOverwriteExistingManualUnavailableMetadata()
    {
        await CreateLegacyManualUnavailableTableAsync(
            "kept-queue",
            @"{""Cover"":""https://example.test/payload.jpg"",""DurationSeconds"":205," +
            @"""TrackNumber"":4,""ReleaseDate"":""2025-07-18"",""Explicit"":true}");

        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        // Re-point the normalised values at something the payload never mentions.
        await using (var seedConnection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await seedConnection.OpenAsync();
            await using var seed = seedConnection.CreateCommand();
            seed.CommandText = @"
UPDATE manual_unavailable_track
SET cover_url = 'https://example.test/kept.jpg',
    duration_ms = 111000,
    track_number = 2,
    release_date = '1999-12-31',
    explicit = 0
WHERE queue_uuid = 'kept-queue';";
            await seed.ExecuteNonQueryAsync();
        }

        // A second startup pass must leave every populated value alone.
        var rerun = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await rerun.EnsureSchemaAsync();

        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT cover_url, duration_ms, track_number, release_date, explicit
FROM manual_unavailable_track
WHERE queue_uuid = 'kept-queue';";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("https://example.test/kept.jpg", reader.GetString(0));
        Assert.Equal(111000, reader.GetInt32(1));
        Assert.Equal(2, reader.GetInt32(2));
        Assert.Equal("1999-12-31", reader.GetString(3));
        Assert.Equal(0, reader.GetInt32(4));
    }

    [Fact]
    public async Task EnsureSchema_LeavesMalformedManualUnavailablePayloadUntouched()
    {
        await CreateLegacyManualUnavailableTableAsync("broken-queue", "{ not json ");
        await CreateLegacyManualUnavailableTableAsync("empty-queue", "");
        // Valid JSON, but none of the metadata keys. Nothing may be invented from it.
        await CreateLegacyManualUnavailableTableAsync("bare-queue", @"{""title"":""Just A Title""}");

        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT queue_uuid, cover_url, duration_ms, track_number, track_total, disc_number, disc_total, release_date, explicit
FROM manual_unavailable_track
WHERE queue_uuid IN ('broken-queue', 'empty-queue', 'bare-queue')
ORDER BY queue_uuid;";
        await using var reader = await command.ExecuteReaderAsync();
        var seen = 0;
        while (await reader.ReadAsync())
        {
            seen++;
            for (var ordinal = 1; ordinal < 9; ordinal++)
            {
                Assert.True(
                    await reader.IsDBNullAsync(ordinal),
                    $"column {ordinal} must stay unknown for {reader.GetString(0)}");
            }
        }

        Assert.Equal(3, seen);
    }

    [Fact]
    public async Task ManualUnavailableRepository_RoundTripsNormalizedMetadata()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();
        var repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);

        var upserted = await repository.UpsertManualUnavailableTrackAsync(new ManualUnavailableTrackUpsertInput(
            QueueUuid: "round-trip-queue",
            Title: "Round Trip",
            Artist: "Round Artist",
            Album: "Round Album",
            AlbumArtist: "Round Album Artist",
            CoverUrl: "https://example.test/round-trip.jpg",
            DurationMs: 205000,
            TrackNumber: 4,
            TrackTotal: 12,
            DiscNumber: 2,
            DiscTotal: 3,
            ReleaseDate: "2025-07-18",
            Explicit: true,
            Isrc: "USSM12345678",
            Engine: "deezer",
            SourceService: "deezer",
            SourceUrl: "https://example.test/round-trip",
            DeezerId: "deezer-1",
            SpotifyId: "spotify-1",
            AppleId: null,
            QobuzId: null,
            TidalId: null,
            AmazonId: null,
            DestinationFolderId: 7,
            ExpectedFinalPath: "/music/Round Trip.flac",
            Quality: "FLAC",
            ContentType: "music",
            Reason: "unavailable",
            PayloadJson: @"{""Cover"":""https://example.test/round-trip.jpg""}"));

        Assert.NotNull(upserted);
        AssertManualUnavailableMetadata(upserted!, "https://example.test/round-trip.jpg");

        // Reading back through the query projections, not just the RETURNING clause.
        var all = await repository.GetManualUnavailableTracksAsync();
        var listed = Assert.Single(all, item => item.QueueUuid == "round-trip-queue");
        AssertManualUnavailableMetadata(listed, "https://example.test/round-trip.jpg");

        // The due-retries projection has to carry the same values as the plain listing.
        var due = await repository.GetDueManualUnavailableTracksAsync(DateTimeOffset.UtcNow.AddDays(30), 50);
        var dueTrack = Assert.Single(due, item => item.QueueUuid == "round-trip-queue");
        AssertManualUnavailableMetadata(dueTrack, "https://example.test/round-trip.jpg");
    }

    [Fact]
    public async Task ManualUnavailableRepository_UpsertRefreshesNormalizedMetadata()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();
        var repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);

        await repository.UpsertManualUnavailableTrackAsync(CreateUpsertInput(
            queueUuid: "refresh-queue",
            coverUrl: "https://example.test/stale.jpg",
            durationMs: 1000,
            trackNumber: 1,
            trackTotal: 2,
            discNumber: 1,
            discTotal: 1,
            releaseDate: "2000-01-01",
            @explicit: false));

        // A later failure of the same queue row must publish the metadata the newest payload carried,
        // not leave the first, poorer observation on screen.
        var refreshed = await repository.UpsertManualUnavailableTrackAsync(CreateUpsertInput(
            queueUuid: "refresh-queue",
            coverUrl: "https://example.test/fresh.jpg",
            durationMs: 205000,
            trackNumber: 4,
            trackTotal: 12,
            discNumber: 2,
            discTotal: 3,
            releaseDate: "2025-07-18",
            @explicit: true));

        Assert.NotNull(refreshed);
        Assert.Equal("https://example.test/fresh.jpg", refreshed!.CoverUrl);
        Assert.Equal(205000, refreshed.DurationMs);
        Assert.Equal(4, refreshed.TrackNumber);
        Assert.Equal(12, refreshed.TrackTotal);
        Assert.Equal(2, refreshed.DiscNumber);
        Assert.Equal(3, refreshed.DiscTotal);
        Assert.Equal("2025-07-18", refreshed.ReleaseDate);
        Assert.True(refreshed.Explicit);

        var reread = Assert.Single(
            await repository.GetManualUnavailableTracksAsync(),
            item => item.QueueUuid == "refresh-queue");
        Assert.Equal("https://example.test/fresh.jpg", reread.CoverUrl);
        Assert.Equal("2025-07-18", reread.ReleaseDate);
        Assert.True(reread.Explicit);
    }

    [Fact]
    public async Task ManualUnavailableRepository_PreservesUnknownExplicitAsNull()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();
        var repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);

        await repository.UpsertManualUnavailableTrackAsync(CreateUpsertInput(
            queueUuid: "unknown-explicit-queue",
            coverUrl: "https://example.test/clean.jpg",
            durationMs: 205000,
            trackNumber: 4,
            trackTotal: 12,
            discNumber: 2,
            discTotal: 3,
            releaseDate: "2025-07-18",
            @explicit: null));

        var stored = Assert.Single(
            await repository.GetManualUnavailableTracksAsync(),
            item => item.QueueUuid == "unknown-explicit-queue");

        // Not supplied upstream is not "false". Reading it back as false would file a clean track
        // under an explicit rating nobody reported.
        Assert.Null(stored.Explicit);
        Assert.Equal(205000, stored.DurationMs);
        Assert.Equal(4, stored.TrackNumber);
        Assert.Equal("2025-07-18", stored.ReleaseDate);
    }

    private static void AssertManualUnavailableMetadata(ManualUnavailableTrackDto track, string expectedCoverUrl)
    {
        Assert.Equal(expectedCoverUrl, track.CoverUrl);
        Assert.Equal(205000, track.DurationMs);
        Assert.Equal(4, track.TrackNumber);
        Assert.Equal(12, track.TrackTotal);
        Assert.Equal(2, track.DiscNumber);
        Assert.Equal(3, track.DiscTotal);
        Assert.Equal("2025-07-18", track.ReleaseDate);
        Assert.True(track.Explicit);

        // The columns sitting either side of the new block must not have shifted.
        Assert.Equal("Round Album", track.Album);
        Assert.Equal("Round Album Artist", track.AlbumArtist);
        Assert.Equal("USSM12345678", track.Isrc);
        Assert.Equal("deezer", track.Engine);
        Assert.Equal("deezer", track.SourceService);
        Assert.Equal("https://example.test/round-trip", track.SourceUrl);
        Assert.Equal("deezer-1", track.DeezerId);
        Assert.Equal("spotify-1", track.SpotifyId);
        Assert.Null(track.AppleId);
        Assert.Equal(7, track.DestinationFolderId);
        Assert.Equal("/music/Round Trip.flac", track.ExpectedFinalPath);
        Assert.Equal("FLAC", track.Quality);
        Assert.Equal("music", track.ContentType);
        Assert.Equal("unavailable", track.Reason);
        Assert.NotNull(track.PayloadJson);

        // The four trailing timestamps sit after payload_json and must still land in their own
        // columns; a single extra column anywhere would silently shift one of these.
        var now = DateTimeOffset.UtcNow;
        Assert.InRange(track.FirstUnavailableAtUtc, now.AddMinutes(-5), now.AddMinutes(5));
        Assert.InRange(track.AddedAtUtc, now.AddMinutes(-5), now.AddMinutes(5));
        Assert.InRange(track.UpdatedAtUtc, now.AddMinutes(-5), now.AddMinutes(5));
        Assert.InRange(track.NextRetryAtUtc, now.AddDays(7).AddMinutes(-5), now.AddDays(7).AddMinutes(5));
    }

    private static ManualUnavailableTrackUpsertInput CreateUpsertInput(
        string queueUuid,
        string? coverUrl,
        int? durationMs,
        int? trackNumber,
        int? trackTotal,
        int? discNumber,
        int? discTotal,
        string? releaseDate,
        bool? @explicit)
        => new(
            QueueUuid: queueUuid,
            Title: "Metadata Track",
            Artist: "Metadata Artist",
            Album: "Metadata Album",
            AlbumArtist: "Metadata Album Artist",
            CoverUrl: coverUrl,
            DurationMs: durationMs,
            TrackNumber: trackNumber,
            TrackTotal: trackTotal,
            DiscNumber: discNumber,
            DiscTotal: discTotal,
            ReleaseDate: releaseDate,
            Explicit: @explicit,
            Isrc: "USSM12345678",
            Engine: "deezer",
            SourceService: "deezer",
            SourceUrl: "https://example.test/metadata",
            DeezerId: "deezer-1",
            SpotifyId: "spotify-1",
            AppleId: null,
            QobuzId: null,
            TidalId: null,
            AmazonId: null,
            DestinationFolderId: 7,
            ExpectedFinalPath: "/music/Metadata Track.flac",
            Quality: "FLAC",
            ContentType: "music",
            Reason: "unavailable",
            PayloadJson: "{}");

    [Fact]
    public async Task EnsureSchema_DoesNotBackfillTheQueueArtworkPlaceholderAsTrackArtwork()
    {
        // QueuePayloadBuilder writes this path into a payload's "cover" whenever no artwork was found.
        // It is a presentation placeholder, so repairing a record with it would put the
        // "Unavailable Tracks" playlist image on an individual track row.
        await CreateLegacyManualUnavailableTableAsync(
            "placeholder-only-queue",
            @"{""Cover"":""/images/unavailable/unavailable.jpg"",""DurationSeconds"":205}");
        await CreateLegacyManualUnavailableTableAsync(
            "placeholder-then-real-queue",
            @"{""cover"":""/images/default-cover.png"",""albumCover"":""https://example.test/real.jpg""}");

        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT queue_uuid, cover_url
FROM manual_unavailable_track
WHERE queue_uuid IN ('placeholder-only-queue', 'placeholder-then-real-queue')
ORDER BY queue_uuid;";
        await using var reader = await command.ExecuteReaderAsync();
        var covers = new Dictionary<string, string?>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            covers.Add(
                reader.GetString(0),
                await reader.IsDBNullAsync(1) ? null : reader.GetString(1));
        }

        Assert.Equal(2, covers.Count);
        Assert.Null(covers["placeholder-only-queue"]);
        Assert.Equal("https://example.test/real.jpg", covers["placeholder-then-real-queue"]);
    }

    [Fact]
    public async Task EnsureSchema_PreservesStoredZeroAndNegativeMetadata()
    {
        // The model distinguishes "not supplied" (NULL) from a supplied value, so a committed 0 or
        // negative number is a fact and a repair must not revise it.
        await CreateLegacyManualUnavailableTableAsync(
            "zero-queue",
            @"{""Cover"":""https://example.test/payload.jpg"",""DurationSeconds"":205," +
            @"""TrackNumber"":4,""TrackTotal"":12,""DiscNumber"":2,""DiscTotal"":3," +
            @"""ReleaseDate"":""2025-07-18"",""Explicit"":true}");

        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        // Commit zeros and a negative alongside the still-absent fields.
        await using (var seedConnection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await seedConnection.OpenAsync();
            await using var seed = seedConnection.CreateCommand();
            seed.CommandText = @"
UPDATE manual_unavailable_track
SET track_number = 0,
    duration_ms = 0,
    disc_total = -1,
    explicit = 0,
    cover_url = ''
WHERE queue_uuid = 'zero-queue';";
            await seed.ExecuteNonQueryAsync();
        }

        var rerun = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await rerun.EnsureSchemaAsync();

        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT track_number, duration_ms, disc_total, explicit, cover_url
FROM manual_unavailable_track
WHERE queue_uuid = 'zero-queue';";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0, reader.GetInt32(0));
        Assert.Equal(0, reader.GetInt32(1));
        Assert.Equal(-1, reader.GetInt32(2));
        Assert.Equal(0, reader.GetInt32(3));

        // An empty-string cover is still "no cover stored", so it is the one column a repair may fill.
        Assert.Equal("https://example.test/payload.jpg", reader.GetString(4));
    }

    [Fact]
    public async Task EnsureSchema_BackfillsManualUnavailableMetadataTheSameWayTheLivePathReadsIt()
    {
        // Every case the live path resolves, driven through the legacy repair instead. The two used to
        // disagree: the repair ignored numbers written as strings, and rounded fractional ones.
        await CreateLegacyManualUnavailableTableAsync(
            "string-number-queue",
            @"{""TrackNumber"":""12"",""DurationSeconds"":""205"",""DiscTotal"":""9""}");
        await CreateLegacyManualUnavailableTableAsync(
            "fractional-queue",
            @"{""TrackNumber"":4.7,""DurationSeconds"":205.5,""DiscTotal"":2.5}");

        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();

        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT t.queue_uuid, t.track_number, t.duration_ms, t.disc_total
FROM manual_unavailable_track t
WHERE t.queue_uuid IN ('string-number-queue', 'fractional-queue')
ORDER BY t.queue_uuid;";
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new Dictionary<string, (int? TrackNumber, int? DurationMs, int? DiscTotal)>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            rows.Add(
                reader.GetString(0),
                (
                    await reader.IsDBNullAsync(1) ? null : reader.GetInt32(1),
                    await reader.IsDBNullAsync(2) ? null : reader.GetInt32(2),
                    await reader.IsDBNullAsync(3) ? null : reader.GetInt32(3)));
        }

        Assert.Equal(2, rows.Count);

        // A whole number written as a string is a real number and must not be dropped.
        Assert.Equal(12, rows["string-number-queue"].TrackNumber);
        Assert.Equal(205000, rows["string-number-queue"].DurationMs);
        Assert.Equal(9, rows["string-number-queue"].DiscTotal);

        // A fractional value states no whole number, so it must be left unknown rather than rounded.
        Assert.Null(rows["fractional-queue"].TrackNumber);
        Assert.Null(rows["fractional-queue"].DurationMs);
        Assert.Null(rows["fractional-queue"].DiscTotal);
    }

    private async Task CreateLegacyManualUnavailableTableAsync(string queueUuid, string payloadJson)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = @"
CREATE TABLE IF NOT EXISTS manual_unavailable_track (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    queue_uuid TEXT NOT NULL UNIQUE,
    title TEXT NOT NULL,
    artist TEXT NOT NULL,
    album TEXT,
    album_artist TEXT,
    isrc TEXT,
    engine TEXT,
    source_service TEXT,
    source_url TEXT,
    deezer_track_id TEXT,
    spotify_track_id TEXT,
    apple_track_id TEXT,
    qobuz_track_id TEXT,
    tidal_track_id TEXT,
    amazon_track_id TEXT,
    destination_folder_id INTEGER,
    expected_final_path TEXT,
    quality TEXT,
    content_type TEXT,
    reason TEXT,
    payload_json TEXT,
    first_unavailable_at_utc TEXT NOT NULL,
    added_at_utc TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL
);
INSERT INTO manual_unavailable_track (
    queue_uuid, title, artist, payload_json,
    first_unavailable_at_utc, added_at_utc, updated_at_utc)
VALUES (
    $queueUuid, 'Legacy Track', 'Legacy Artist', $payloadJson,
    '2026-07-01T00:00:00+00:00', '2026-07-01T00:00:00+00:00', '2026-07-01T00:00:00+00:00');";
        command.Parameters.AddWithValue("$queueUuid", queueUuid);
        command.Parameters.AddWithValue("$payloadJson", payloadJson);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<HashSet<string>> ReadColumnNamesAsync(SqliteConnection connection, string table)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await command.ExecuteReaderAsync();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(1));
        }

        return names;
    }

    [Fact]
    public async Task AddWatchlistHistoryAsync_ReturnsInsertedEntry_And_SinceQueryReturnsNewerRows()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();
        var repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);

        var first = await repository.AddWatchlistHistoryAsync(new WatchlistHistoryInsert(
            " spotify ",
            "playlist",
            " one ",
            "One",
            "playlist",
            2,
            "queued",
            ArtistName: null));
        var second = await repository.AddWatchlistHistoryAsync(new WatchlistHistoryInsert(
            "spotify",
            "playlist",
            "two",
            "Two",
            "playlist",
            3,
            "queued",
            ArtistName: null));

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal("spotify", first!.Source);
        Assert.Equal("one", first.SourceId);
        Assert.Equal(TimeSpan.Zero, first.CreatedAt.Offset);

        var newer = await repository.GetWatchlistHistorySinceAsync(first.Id, 50);

        var single = Assert.Single(newer);
        Assert.Equal(second!.Id, single.Id);
        Assert.Equal("two", single.SourceId);
    }

    [Fact]
    public async Task PlaylistWatchCheckRuns_PersistEventsCountsFiltersCurrentDeliveryAndPruneCoherently()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();
        await dbService.EnsureSchemaAsync();
        var repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            Assert.True(await TableExistsAsync(connection, "playlist_watch_check_run"));
            Assert.True(await TableExistsAsync(connection, "playlist_watch_check_track_event"));
            Assert.True(await IndexExistsAsync(connection, "idx_playlist_watch_check_run_playlist_started"));
            Assert.True(await IndexExistsAsync(connection, "idx_playlist_watch_check_track_event_run_category"));
            Assert.True(await IndexExistsAsync(connection, "idx_watchlist_history_run_id"));
            var historyColumns = await ReadColumnNamesAsync(connection, "watchlist_history");
            Assert.Contains("run_id", historyColumns);
            Assert.Contains("display_name", historyColumns);
        }

        await repository.AddPlaylistWatchlistAsync(
            "boomplay", "545", new PlaylistWatchlistMetadataInput("Top Favourites", null, null, 3));
        await repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "boomplay",
                SourceId: "545",
                DestinationFolderId: null,
                Service: null,
                SyncTargets: ["plex", "navidrome"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: true,
                ReuseSavedArtwork: false));

        var legacy = await repository.AddWatchlistHistoryAsync(new WatchlistHistoryInsert(
            "boomplay", "playlist", "545", "545", "playlist", 1,
            "duplicate_shared_track_linked", ArtistName: null));
        Assert.NotNull(legacy);
        var legacyRows = await repository.GetWatchlistHistoryAsync(
            10, 0, playlistName: "favourites");
        var legacyRow = Assert.Single(legacyRows);
        Assert.Equal("Top Favourites", legacyRow.Name);
        Assert.Equal("Top Favourites", legacyRow.DisplayName);
        Assert.Null(legacyRow.RunId);

        var run = await repository.CreatePlaylistWatchCheckRunAsync(new PlaylistWatchCheckRunInsert(
            "boomplay", "545", "545", "playlist", SnapshotId: "snap-1", CandidateRevision: "rev-1"));
        Assert.NotNull(run);
        Assert.Equal("Top Favourites", run!.PlaylistName);

        var inserted = await repository.AddPlaylistWatchCheckTrackEventsAsync(run.Id, [
            new PlaylistWatchCheckTrackEventInsert("track-1", "One", "Artist", "queued", "Queued", 1),
            new PlaylistWatchCheckTrackEventInsert("track-2", "Two", "Artist", "shared_queue_linked", "Existing queue row", 2),
            new PlaylistWatchCheckTrackEventInsert("track-3", "Three", "Artist", "unmapped", "No matching recording", 3)
        ]);
        var duplicateInserted = await repository.AddPlaylistWatchCheckTrackEventsAsync(run.Id, [
            new PlaylistWatchCheckTrackEventInsert("track-1", "One", "Artist", "queued", "Queued again", 1)
        ]);
        Assert.Equal(3, inserted);
        Assert.Equal(0, duplicateInserted);

        Assert.True(await repository.CompletePlaylistWatchCheckRunAsync(
            run.Id,
            new PlaylistWatchCheckRunCompletion(
                "incomplete", "2 tracks need attention", SourceTrackCount: 3, ObservedTrackCount: 3,
                AlreadyLocalCount: 0, SelectedForAdmissionCount: 2, BlockedCount: 0,
                UnavailableCount: 0, UnmappedCount: 1, FailedCount: 0, DeferredCount: 0,
                SnapshotId: "snap-1", CandidateRevision: "rev-1")));

        var completedRun = await repository.GetPlaylistWatchCheckRunAsync(run.Id);
        Assert.NotNull(completedRun);
        Assert.Equal("incomplete", completedRun!.Status);
        Assert.Equal(1, completedRun.QueuedCount);
        Assert.Equal(1, completedRun.SharedQueueLinkedCount);
        Assert.Equal(1, completedRun.UnmappedCount);
        Assert.Equal(run.Id, await repository.GetLatestPlaylistWatchCheckRunIdAsync("boomplay", "545", "rev-1"));

        var replacementInserted = await repository.AddPlaylistWatchCheckTrackEventsAsync(run.Id, [
            new PlaylistWatchCheckTrackEventInsert("track-3", "Three", "Artist", "shared_queue_linked", "Existing queue row", 3)
        ]);
        Assert.Equal(1, replacementInserted);
        var updatedRun = await repository.GetPlaylistWatchCheckRunAsync(run.Id);
        Assert.NotNull(updatedRun);
        Assert.Equal(0, updatedRun!.UnmappedCount);
        Assert.Equal(2, updatedRun.SharedQueueLinkedCount);

        var filteredRuns = await repository.GetPlaylistWatchCheckRunsAsync(
            10, 0, status: "incomplete", playlistName: "favourites");
        Assert.Single(filteredRuns);
        Assert.Equal(1, await repository.GetPlaylistWatchCheckRunCountAsync(status: "incomplete", playlistName: "favourites"));
        var queuedEvents = await repository.GetPlaylistWatchCheckTrackEventsAsync(run.Id, 10, 0, "queued");
        Assert.Single(queuedEvents);
        Assert.Equal("track-1", queuedEvents[0].TrackSourceId);

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
INSERT INTO playlist_watch_track (source, source_id, track_source_id, status, local_track_id, identity_status, title, artist)
VALUES ('boomplay', '545', 'local-1', 'completed', 42, 'identity_verified', 'Local', 'Artist'),
       ('boomplay', '545', 'queued-1', 'queued', NULL, NULL, 'Queued', 'Artist');
INSERT INTO playlist_watch_missing_track (source, source_id, track_source_id, status, title, artist, last_error)
VALUES ('boomplay', '545', 'track-3', 'unmapped', 'Three', 'Artist', 'No matching recording');
INSERT INTO playlist_watch_target_membership (source, source_id, track_source_id, target_service, target_playlist_id, target_item_id, local_track_id, sync_status)
VALUES ('boomplay', '545', 'local-1', 'plex', 'plex-list', 'plex-item', 42, 'playlist_synced'),
       ('boomplay', '545', 'local-1', 'navidrome', 'nav-list', 'nav-item', 42, 'waiting_for_target');";
            await command.ExecuteNonQueryAsync();
        }

        var delivery = await repository.GetPlaylistWatchCurrentDeliveryAsync("boomplay", "545");
        Assert.NotNull(delivery);
        Assert.Equal("Top Favourites", delivery!.PlaylistName);
        Assert.Equal(1, delivery.DownloadedOrLocalCount);
        Assert.Equal(1, delivery.QueuedCount);
        Assert.Equal(1, delivery.UnmappedCount);
        Assert.Equal(1, delivery.Targets.Single(target => target.TargetService == "plex").SyncedCount);
        Assert.Equal(1, delivery.Targets.Single(target => target.TargetService == "navidrome").PendingCount);

        Assert.True(await repository.PrunePlaylistWatchCheckRunsAsync(DateTimeOffset.UtcNow.AddDays(1), 50_000) >= 1);
        Assert.Null(await repository.GetPlaylistWatchCheckRunAsync(run.Id));
        Assert.Equal(0, await repository.GetPlaylistWatchCheckTrackEventCountAsync(run.Id));
        Assert.Equal(0, await repository.GetPlaylistWatchCheckRunCountAsync());
    }

    [Fact]
    public async Task EnsureSchema_RepairsSupersededPlaylistWatchCheckTrackEvents()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();
        var repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);
        var run = await repository.CreatePlaylistWatchCheckRunAsync(new PlaylistWatchCheckRunInsert(
            "spotify", "repair-list", "Repair List", "playlist"));
        Assert.NotNull(run);

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
INSERT INTO playlist_watch_check_track_event (run_id, source, source_id, track_source_id, title, artist, category, created_at_utc)
VALUES (@runId, 'spotify', 'repair-list', 'track-1', 'One', 'Artist', 'failed', '2026-12-11T00:00:00Z'),
       (@runId, 'spotify', 'repair-list', 'track-1', 'One', 'Artist', 'shared_queue_linked', '2026-12-11T00:01:00Z');
UPDATE playlist_watch_check_run SET failed_count = 1, shared_queue_linked_count = 1 WHERE id = @runId;";
            command.Parameters.AddWithValue("runId", run!.Id);
            await command.ExecuteNonQueryAsync();
        }

        await dbService.EnsureSchemaAsync();

        var repairedRun = await repository.GetPlaylistWatchCheckRunAsync(run.Id);
        Assert.NotNull(repairedRun);
        Assert.Equal(0, repairedRun!.FailedCount);
        Assert.Equal(1, repairedRun.SharedQueueLinkedCount);
        var events = await repository.GetPlaylistWatchCheckTrackEventsAsync(run.Id, 10, 0);
        var repairedEvent = Assert.Single(events);
        Assert.Equal("shared_queue_linked", repairedEvent.Category);

        // Idempotent: a second schema pass leaves the repaired rows untouched.
        await dbService.EnsureSchemaAsync();
        Assert.Equal(0, (await repository.GetPlaylistWatchCheckRunAsync(run.Id))!.FailedCount);
        Assert.Single(await repository.GetPlaylistWatchCheckTrackEventsAsync(run.Id, 10, 0));
    }

    [Fact]
    public async Task GetWatchlistHistorySince_FiltersLikePagedQueryAndBatchesOldestFirstWithoutSkipping()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();
        var repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);

        async Task<long> AddHistory(string source, string sourceId, string name, string status)
        {
            var entry = await repository.AddWatchlistHistoryAsync(new WatchlistHistoryInsert(
                source, "playlist", sourceId, name, "playlist", 1, status, ArtistName: null));
            Assert.NotNull(entry);
            return entry!.Id;
        }

        var a = await AddHistory("spotify", "list-a", "Alpha", "queued");
        _ = await AddHistory("deezer", "list-b", "Alpha", "queued");
        _ = await AddHistory("spotify", "list-c", "Alpha", "failed");
        var d = await AddHistory("spotify", "list-d", "Alpha", "queued");
        _ = await AddHistory("spotify", "list-e", "Beta", "queued");
        var f = await AddHistory("spotify", "list-f", "Alpha", "queued");

        // Filtered incremental query: only spotify/queued/Alpha rows after a, oldest first.
        var batch = await repository.GetWatchlistHistorySinceAsync(
            a, 10, CancellationToken.None, source: "spotify", status: "queued", playlistName: "alpha");
        Assert.Equal(new[] { d, f }, batch.Select(row => row.Id).ToArray());

        // One-row batches page forward without skipping or repeating rows.
        var first = await repository.GetWatchlistHistorySinceAsync(
            a, 1, CancellationToken.None, source: "spotify", status: "queued", playlistName: "alpha");
        Assert.Equal(new[] { d }, first.Select(row => row.Id).ToArray());
        var second = await repository.GetWatchlistHistorySinceAsync(
            d, 1, CancellationToken.None, source: "spotify", status: "queued", playlistName: "alpha");
        Assert.Equal(new[] { f }, second.Select(row => row.Id).ToArray());
        var exhausted = await repository.GetWatchlistHistorySinceAsync(
            f, 1, CancellationToken.None, source: "spotify", status: "queued", playlistName: "alpha");
        Assert.Empty(exhausted);
    }

    [Fact]
    public async Task GetWatchlistHistory_SearchMatchesStoredDisplayNameWhenSavedPlaylistIsGone()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();
        var repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);

        var inserted = await repository.AddWatchlistHistoryAsync(new WatchlistHistoryInsert(
            "spotify", "playlist", "gone-1", "Archived Mix", "playlist", 1, "queued", ArtistName: null));
        Assert.NotNull(inserted);

        // Simulate a legacy row whose stored name regressed to the bare ID while the
        // resolved display name survives and the saved playlist no longer exists.
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE watchlist_history SET name = 'gone-1' WHERE id = @id;";
            command.Parameters.AddWithValue("id", inserted!.Id);
            await command.ExecuteNonQueryAsync();
        }

        var rows = await repository.GetWatchlistHistoryAsync(10, 0, playlistName: "archived");
        var row = Assert.Single(rows);
        Assert.Equal("Archived Mix", row.DisplayName);
        Assert.Equal(1, await repository.GetWatchlistHistoryCountAsync(
            CancellationToken.None, playlistName: "archived"));
    }

    [Fact]
    public async Task PlaylistWatchCheckTrackEvents_SelectedForAdmissionIsSupersededByQueueOutcome()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();
        var repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);
        await repository.AddPlaylistWatchlistAsync(
            "spotify", "sel-list", new PlaylistWatchlistMetadataInput("Selected List", null, null, 2));
        var run = await repository.CreatePlaylistWatchCheckRunAsync(new PlaylistWatchCheckRunInsert(
            "spotify", "sel-list", "Selected List", "playlist", CandidateRevision: "rev-sel"));
        Assert.NotNull(run);

        // Mirror the engine: check-time selected events are recorded, then the run is
        // completed with the aggregate selected count.
        await repository.AddPlaylistWatchCheckTrackEventsAsync(run!.Id, [
            new PlaylistWatchCheckTrackEventInsert("track-1", "One", "Artist", "selected_for_admission", null, 1),
            new PlaylistWatchCheckTrackEventInsert("track-2", "Two", "Artist", "selected_for_admission", null, 2)
        ]);
        Assert.True(await repository.CompletePlaylistWatchCheckRunAsync(
            run.Id,
            new PlaylistWatchCheckRunCompletion(
                "incomplete", "2 selected", SourceTrackCount: 2, ObservedTrackCount: 2,
                AlreadyLocalCount: 0, SelectedForAdmissionCount: 2, BlockedCount: 0,
                UnavailableCount: 0, UnmappedCount: 0, FailedCount: 0, DeferredCount: 0,
                CandidateRevision: "rev-sel")));
        Assert.Equal(2, (await repository.GetPlaylistWatchCheckRunAsync(run.Id))!.SelectedForAdmissionCount);

        await repository.AddPlaylistWatchCheckTrackEventsAsync(run.Id, [
            new PlaylistWatchCheckTrackEventInsert("track-1", "One", "Artist", "queued", "Queued", 1)
        ]);
        var afterQueue = await repository.GetPlaylistWatchCheckRunAsync(run.Id);
        Assert.Equal(1, afterQueue!.SelectedForAdmissionCount);
        Assert.Equal(1, afterQueue.QueuedCount);

        await repository.AddPlaylistWatchCheckTrackEventsAsync(run.Id, [
            new PlaylistWatchCheckTrackEventInsert("track-2", "Two", "Artist", "shared_queue_linked", "Linked", 2),
            new PlaylistWatchCheckTrackEventInsert("track-1", "One", "Artist", "shared_queue_linked", "Linked", 1)
        ]);
        var afterShared = await repository.GetPlaylistWatchCheckRunAsync(run.Id);
        Assert.Equal(0, afterShared!.SelectedForAdmissionCount);
        Assert.Equal(0, afterShared.QueuedCount);
        Assert.Equal(2, afterShared.SharedQueueLinkedCount);
        Assert.Equal(2, await repository.GetPlaylistWatchCheckTrackEventCountAsync(run.Id));

        // Legacy aggregate-only runs have no selected event to supersede: a queue
        // outcome for a track still in the missing ledger moves it out of the
        // selected bucket, while a track with neither decrements nothing.
        var legacyRun = await repository.CreatePlaylistWatchCheckRunAsync(new PlaylistWatchCheckRunInsert(
            "spotify", "sel-list", "Selected List", "playlist", CandidateRevision: "rev-legacy"));
        Assert.NotNull(legacyRun);
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO playlist_watch_missing_track (source, source_id, track_source_id, status, title, artist, last_error)
                VALUES ('spotify', 'sel-list', 'track-9', 'missing', 'Nine', 'Artist', NULL);
                """;
            await command.ExecuteNonQueryAsync();
        }
        Assert.True(await repository.CompletePlaylistWatchCheckRunAsync(
            legacyRun!.Id,
            new PlaylistWatchCheckRunCompletion(
                "incomplete", "1 selected", SourceTrackCount: 1, ObservedTrackCount: 1,
                AlreadyLocalCount: 0, SelectedForAdmissionCount: 1, BlockedCount: 0,
                UnavailableCount: 0, UnmappedCount: 0, FailedCount: 0, DeferredCount: 0,
                CandidateRevision: "rev-legacy")));
        await repository.AddPlaylistWatchCheckTrackEventsAsync(legacyRun.Id, [
            new PlaylistWatchCheckTrackEventInsert("track-9", "Nine", "Artist", "queued", "Queued", 9)
        ]);
        var legacyAfter = await repository.GetPlaylistWatchCheckRunAsync(legacyRun.Id);
        Assert.Equal(0, legacyAfter!.SelectedForAdmissionCount);
        Assert.Equal(1, legacyAfter.QueuedCount);

        Assert.True(await repository.CompletePlaylistWatchCheckRunAsync(
            legacyRun.Id,
            new PlaylistWatchCheckRunCompletion(
                "incomplete", "1 selected", SourceTrackCount: 1, ObservedTrackCount: 1,
                AlreadyLocalCount: 0, SelectedForAdmissionCount: 1, BlockedCount: 0,
                UnavailableCount: 0, UnmappedCount: 0, FailedCount: 0, DeferredCount: 0,
                CandidateRevision: "rev-legacy")));
        await repository.AddPlaylistWatchCheckTrackEventsAsync(legacyRun.Id, [
            new PlaylistWatchCheckTrackEventInsert("track-10", "Ten", "Artist", "queued", "Queued", 10)
        ]);
        var legacyFinal = await repository.GetPlaylistWatchCheckRunAsync(legacyRun.Id);
        Assert.Equal(1, legacyFinal!.SelectedForAdmissionCount);
        Assert.Equal(2, legacyFinal.QueuedCount);
    }

    [Fact]
    public async Task GetPlaylistWatchCurrentDelivery_ReportsOnlyConfiguredTargetsUnlessNoneConfigured()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();
        var repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);
        await repository.AddPlaylistWatchlistAsync(
            "spotify", "cfg-list", new PlaylistWatchlistMetadataInput("Configured List", null, null, 1));
        await repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                Source: "spotify",
                SourceId: "cfg-list",
                DestinationFolderId: null,
                Service: null,
                SyncTargets: ["plex"],
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: "mirror",
                UpdateArtwork: true,
                ReuseSavedArtwork: false));
        await repository.AddPlaylistWatchlistAsync(
            "spotify", "legacy-list", new PlaylistWatchlistMetadataInput("Legacy List", null, null, 1));

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO playlist_watch_target_membership (source, source_id, track_source_id, target_service, target_playlist_id, target_item_id, local_track_id, sync_status)
                VALUES ('spotify', 'cfg-list', 'local-1', 'plex', 'plex-list', 'plex-item', 42, 'playlist_synced'),
                       ('spotify', 'cfg-list', 'local-1', 'jellyfin', 'jf-list', 'jf-item', 42, 'playlist_synced'),
                       ('spotify', 'legacy-list', 'local-2', 'navidrome', 'nav-list', 'nav-item', 43, 'waiting_for_target');
                """;
            await command.ExecuteNonQueryAsync();
        }

        var configured = await repository.GetPlaylistWatchCurrentDeliveryAsync("spotify", "cfg-list");
        Assert.NotNull(configured);
        var configuredTarget = Assert.Single(configured!.Targets);
        Assert.Equal("plex", configuredTarget.TargetService);
        Assert.Equal(1, configuredTarget.SyncedCount);

        var legacy = await repository.GetPlaylistWatchCurrentDeliveryAsync("spotify", "legacy-list");
        Assert.NotNull(legacy);
        var legacyTarget = Assert.Single(legacy!.Targets);
        Assert.Equal("navidrome", legacyTarget.TargetService);
        Assert.Equal(1, legacyTarget.PendingCount);
    }

    [Fact]
    public async Task GetLatestPlaylistWatchCheckRunId_IsScopedToCandidateRevision()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();
        var repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);
        var older = await repository.CreatePlaylistWatchCheckRunAsync(new PlaylistWatchCheckRunInsert(
            "spotify", "rev-list", "Revision List", "playlist", CandidateRevision: "rev-old"));
        var newer = await repository.CreatePlaylistWatchCheckRunAsync(new PlaylistWatchCheckRunInsert(
            "spotify", "rev-list", "Revision List", "playlist", CandidateRevision: "rev-new"));
        Assert.NotNull(older);
        Assert.NotNull(newer);

        Assert.Equal(older!.Id, await repository.GetLatestPlaylistWatchCheckRunIdAsync("spotify", "rev-list", "rev-old"));
        Assert.Equal(newer!.Id, await repository.GetLatestPlaylistWatchCheckRunIdAsync("spotify", "rev-list", "rev-new"));
        Assert.Null(await repository.GetLatestPlaylistWatchCheckRunIdAsync("spotify", "rev-list", "rev-absent"));
    }

    [Fact]
    public async Task GetWatchlistHistoryAsync_TreatsLegacyOffsetlessTimestampAsUtc()
    {
        var dbService = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await dbService.EnsureSchemaAsync();
        var repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
INSERT INTO watchlist_history (source, watch_type, source_id, name, collection_type, track_count, status, created_at)
VALUES ('spotify', 'playlist', 'legacy', 'Legacy', 'playlist', 1, 'queued', '2026-05-23 12:34:56');";
            await command.ExecuteNonQueryAsync();
        }

        var history = await repository.GetWatchlistHistoryAsync(10, 0);
        var entry = Assert.Single(history);
        Assert.Equal("legacy", entry.SourceId);
        Assert.Equal(TimeSpan.Zero, entry.CreatedAt.Offset);
        Assert.Equal(2026, entry.CreatedAt.Year);
        Assert.Equal(5, entry.CreatedAt.Month);
        Assert.Equal(23, entry.CreatedAt.Day);
        Assert.Equal(12, entry.CreatedAt.Hour);
        Assert.Equal(34, entry.CreatedAt.Minute);
        Assert.Equal(56, entry.CreatedAt.Second);
    }

    [Fact]
    public async Task EnsureSchema_CollapsesLegacyDuplicateMissingRowsIntoSharedRecords()
    {
        var schema = new LibraryDbService(_configuration, NullLogger<LibraryDbService>.Instance);
        await schema.EnsureSchemaAsync();
        var repository = new LibraryRepository(_configuration, NullLogger<LibraryRepository>.Instance);
        await repository.AddPlaylistWatchlistAsync(
            "spotify", "shared-pl-a", new PlaylistWatchlistMetadataInput("Shared A", null, null, 1));
        await repository.AddPlaylistWatchlistAsync(
            "deezer", "shared-pl-b", new PlaylistWatchlistMetadataInput("Shared B", null, null, 1));

        // Legacy per-playlist rows (no canonical key, no memberships) for the same
        // recording: A is missing, B is already queued with its queue uuid.
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE playlist_watchlist SET sync_priority = 1 WHERE source_id = 'shared-pl-a';
                UPDATE playlist_watchlist SET sync_priority = 5 WHERE source_id = 'shared-pl-b';
                INSERT INTO playlist_watch_missing_track
                    (source, source_id, track_source_id, title, artist, status, queue_uuid,
                     identity_resolution_json, identity_resolved_at_utc, canonical_key)
                VALUES
                    ('spotify', 'shared-pl-a', 'track-x', 'Song', 'Artist', 'missing', NULL,
                     '{"Isrc":"ISRC-SHARED-1","DeezerId":"111"}', '2026-12-14T10:00:00+00:00', NULL),
                    ('deezer', 'shared-pl-b', 'track-y', 'Song', 'Artist', 'queued', 'q-shared',
                     '{"Isrc":"ISRC-SHARED-1","DeezerId":"111"}', '2026-12-14T10:00:00+00:00', NULL),
                    ('ytmusic', 'shared-pl-c', 'track-x', 'Other', 'Someone', 'missing', NULL, NULL, NULL, NULL);
                """;
            await command.ExecuteNonQueryAsync();
        }

        await schema.EnsureSchemaAsync();
        await schema.EnsureSchemaAsync();

        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await connection.OpenAsync();
            async Task<long> ScalarLongAsync(string sql)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                return Convert.ToInt64(await command.ExecuteScalarAsync());
            }

            Assert.Equal(2, await ScalarLongAsync("SELECT COUNT(*) FROM playlist_watch_missing_track;"));
            Assert.Equal(3, await ScalarLongAsync("SELECT COUNT(*) FROM playlist_watch_missing_membership;"));
            Assert.Equal(1, await ScalarLongAsync(
                "SELECT COUNT(*) FROM playlist_watch_missing_track WHERE canonical_key = 'isrc:ISRCSHARED1' AND status = 'queued' AND queue_uuid = 'q-shared';"));
        }

        var deezerRows = await repository.GetPlaylistWatchMissingTracksAsync("deezer", "shared-pl-b");
        var shared = Assert.Single(deezerRows);
        Assert.Equal("track-y", shared.TrackSourceId);
        Assert.Equal("queued", shared.Status);
        Assert.Equal("q-shared", shared.QueueUuid);
        Assert.Equal(1, await repository.CountDuePlaylistWatchMissingTracksAsync());
    }

    private static async Task<bool> IndexExistsAsync(SqliteConnection connection, string name)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='index' AND name=$name;";
        command.Parameters.AddWithValue("$name", name);
        var result = await command.ExecuteScalarAsync();
        return result is not null && result != DBNull.Value;
    }
}
