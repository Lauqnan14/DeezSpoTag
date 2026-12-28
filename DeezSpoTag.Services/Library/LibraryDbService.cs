using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Collections.Generic;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Utils;
using System.Text.Json;

namespace DeezSpoTag.Services.Library;

public sealed class LibraryDbService
{
    private const string ArtistTable = "artist";
    private const string AlbumTable = "album";
    private const string TrackTable = "track";
    private const string TrackLocalTable = "track_local";
    private const string AudioFileTable = "audio_file";
    private const string DownloadTaskTable = "download_task";
    private const string FolderTable = "folder";
    private const string PlaylistWatchStateTable = "playlist_watch_state";
    private const string PlaylistWatchPreferencesTable = "playlist_watch_preferences";
    private const string PlaylistWatchTrackTable = "playlist_watch_track";
    private const string PlaylistWatchMissingTrackTable = "playlist_watch_missing_track";
    private const string PlaylistWatchMissingMembershipTable = "playlist_watch_missing_membership";
    private const string PlaylistWatchTargetMembershipTable = "playlist_watch_target_membership";
    private const string PlaylistWatchDownloadClaimTable = "playlist_watch_download_claim";
    private const string MediaServerTrackMetadataTable = "media_server_track_metadata";
    private const string MediaServerTrackVariantMetadataTable = "media_server_track_variant_metadata";
    private const string WatchlistSourceCircuitStateTable = "watchlist_source_circuit_state";
    private const string WatchlistReconciliationRequestTable = "watchlist_reconciliation_request";
    private const string WatchlistFinalizationOutboxTable = "watchlist_finalization_outbox";
    private const string MediaServerRefreshOutboxTable = "media_server_refresh_outbox";
    private const string PlaylistTrackCandidateCacheTable = "playlist_track_candidate_cache";
    private const string PlaylistWatchlistTable = "playlist_watchlist";
    private const string PlaylistWatchIgnoreTable = "playlist_watch_ignore";
    private const string RecommendationRejectionTable = "recommendation_rejection";
    private const string BoomplayDeezerTrackMappingTable = "boomplay_deezer_track_mapping";
    private const string BoomplaySlugMappingTable = "boomplay_slug_mapping";
    private const string WatchlistHistoryTable = "watchlist_history";
    private const string PlaylistWatchCheckRunTable = "playlist_watch_check_run";
    private const string PlaylistWatchCheckTrackEventTable = "playlist_watch_check_track_event";
    private const string ArtistWatchlistTable = "artist_watchlist";
    private const string TrackAnalysisTable = "track_analysis";
    private const string LibraryTable = "library";
    private const string DownloadBlocklistTable = "download_blocklist";
    private const string ManualUnavailableTrackTable = "manual_unavailable_track";
    private const string TrackShazamCacheTable = "track_shazam_cache";
    private const string LibrarySettingsTable = "library_settings";
    private const string PlayHistoryTable = "play_history";
    private const string BackgroundJobStateTable = "background_job_state";
    private const string PlaylistSyncLinkTable = "playlist_sync_link";
    private const string PlaylistSyncLinkMemberTable = "playlist_sync_link_member";
    private const string PlaylistSyncLinkMigrationId = "playlist-sync-link-v1";
    private const string PlaylistSyncTargetKindMigrationId = "playlist-sync-target-kind-v2";
    private const string PlayHistoryIdentityMigrationId = "play-history-event-identity-v1";
    private const string MelodayAutomaticScopeMigrationId = "meloday-automatic-library-scope-v1";
    private const string WatchlistReliabilityRepairMigrationId = "watchlist-reliability-repair-v1";
    private const string WatchlistPerTargetPlaylistSyncJobMigrationId = "watchlist-per-target-playlist-sync-job-v1";
    private const string WeeklyRecommendationFolderScopeMigrationId = "weekly-recommendation-folder-scope-v1";
    private const string WeeklyRecommendationFolderProvenanceMigrationId = "weekly-recommendation-folder-provenance-v2";
    private const string TextType = "TEXT";
    private const string IntegerType = "INTEGER";
    private const string BigIntType = "BIGINT";
    private const string LibraryIdColumn = "library_id";
    private const string RealType = "REAL";
    private const string SourceIdColumn = "source_id";
    private const string ExternalIdColumn = "external_id";
    private const string ArtistIdColumn = "artist_id";
    private const string AlbumIdColumn = "album_id";
    private const string DeezerIdColumn = "deezer_id";
    private const string CreatedAtColumn = "created_at";
    private const string UpdatedAtColumn = "updated_at";
    private const string DestinationFolderIdColumn = "destination_folder_id";
    private static readonly string[] DownloadSources = ["deezer", "spotify", "apple"];
    private static readonly Dictionary<string, (string Table, string Column, bool Unique)> KnownIndexDefinitions =
        new Dictionary<string, (string Table, string Column, bool Unique)>(StringComparer.Ordinal)
        {
            ["idx_audio_file_folder_relative"] = (AudioFileTable, "folder_id, relative_path", true),
            ["idx_download_task_isrc"] = (DownloadTaskTable, "isrc", false),
            ["idx_download_task_deezer_track"] = (DownloadTaskTable, "deezer_track_id", false),
            ["idx_download_task_deezer_album"] = (DownloadTaskTable, "deezer_album_id", false),
            ["idx_download_task_deezer_artist"] = (DownloadTaskTable, "deezer_artist_id", false),
            ["idx_download_task_spotify_track"] = (DownloadTaskTable, "spotify_track_id", false),
            ["idx_download_task_spotify_album"] = (DownloadTaskTable, "spotify_album_id", false),
            ["idx_download_task_spotify_artist"] = (DownloadTaskTable, "spotify_artist_id", false),
            ["idx_download_task_apple_track"] = (DownloadTaskTable, "apple_track_id", false),
            ["idx_download_task_apple_album"] = (DownloadTaskTable, "apple_album_id", false),
            ["idx_download_task_apple_artist"] = (DownloadTaskTable, "apple_artist_id", false),
            ["idx_download_task_destination_folder"] = (DownloadTaskTable, DestinationFolderIdColumn, false),
            ["idx_folder_library_id"] = (FolderTable, LibraryIdColumn, false),
            ["idx_artist_artwork_cache_artist_role"] = ("artist_artwork_cache", "artist_id, role", false),
            ["idx_artist_server_sync_state_artist"] = ("artist_server_sync_state", "artist_id", false),
            ["idx_download_blocklist_field"] = (DownloadBlocklistTable, "field, is_enabled", false),
            ["idx_download_blocklist_normalized"] = (DownloadBlocklistTable, "normalized_value, is_enabled", false),
            ["idx_manual_unavailable_track_added"] = (ManualUnavailableTrackTable, "added_at_utc DESC", false),
            ["idx_manual_unavailable_track_destination"] = (ManualUnavailableTrackTable, DestinationFolderIdColumn, false),
            ["idx_manual_unavailable_track_retry"] = (ManualUnavailableTrackTable, "next_retry_at_utc", false),
            ["idx_track_shazam_cache_status"] = (TrackShazamCacheTable, "status", false),
            ["idx_track_shazam_cache_scanned"] = (TrackShazamCacheTable, "scanned_at_utc", false),
            ["idx_track_sonic_embedding_library"] = ("track_sonic_embedding", "library_id, model_id, model_version, embedding_version", false),
            ["idx_track_sonic_embedding_analyzed"] = ("track_sonic_embedding", "analyzed_at_utc DESC", false),
            ["idx_meloday_generation_library"] = ("meloday_generation", "library_id, completed_at_utc DESC", false),
            ["idx_meloday_generation_occurrence"] = ("meloday_generation", "occurrence_key", false),
            ["idx_meloday_generation_item_track"] = ("meloday_generation_item", "track_id", false),
            ["idx_local_duplicate_resolution_event_duplicate"] = ("local_duplicate_resolution_event", "duplicate_track_id, created_at_utc DESC", false),
            ["idx_album_artist_id"] = (AlbumTable, ArtistIdColumn, false),
            ["idx_track_album_id"] = (TrackTable, AlbumIdColumn, false),
            ["idx_track_local_audio_file_id"] = (TrackLocalTable, "audio_file_id", false),
            ["idx_artist_name_nocase"] = (ArtistTable, "name COLLATE NOCASE", false)
            ,
            ["idx_play_history_library"] = (PlayHistoryTable, LibraryIdColumn, false)
            ,
            ["idx_play_history_folder"] = (PlayHistoryTable, "folder_id", false)
            ,
            ["idx_play_history_user_source_time"] = (PlayHistoryTable, "plex_user_id, source, played_at_utc DESC", false)
            ,
            ["idx_play_history_remote_library_time"] = (PlayHistoryTable, "plex_user_id, source, remote_library_id, played_at_utc DESC", false)
            ,
            ["idx_play_history_user_library_time"] = (PlayHistoryTable, "plex_user_id, library_id, played_at_utc DESC", false)
            ,
            ["idx_play_history_user_library_track_time"] = (PlayHistoryTable, "plex_user_id, library_id, track_id, played_at_utc DESC", false)
            ,
            ["idx_play_history_user_folder_time"] = (PlayHistoryTable, "plex_user_id, folder_id, played_at_utc DESC", false)
            ,
            ["idx_background_job_state_due"] = (BackgroundJobStateTable, "status, next_due_at_utc", false)
            ,
            ["idx_artist_watchlist_spotify_id"] = (ArtistWatchlistTable, "spotify_id", false)
            ,
            ["idx_artist_watchlist_deezer_id"] = (ArtistWatchlistTable, DeezerIdColumn, false)
            ,
            ["idx_playlist_watchlist_created"] = (PlaylistWatchlistTable, CreatedAtColumn, false)
            ,
            ["idx_playlist_watchlist_priority"] = (PlaylistWatchlistTable, "sync_priority, created_at", false)
            ,
            ["idx_playlist_watch_preferences_updated"] = (PlaylistWatchPreferencesTable, UpdatedAtColumn, false)
            ,
            ["idx_playlist_watch_state_updated"] = (PlaylistWatchStateTable, UpdatedAtColumn, false)
            ,
            ["idx_playlist_watch_track_source_status"] = (PlaylistWatchTrackTable, "source, source_id, status", false)
            ,
            ["idx_playlist_watch_track_unavailable_retry"] = (PlaylistWatchTrackTable, "source, source_id, status, unavailable_next_retry_utc", false)
            ,
            ["idx_playlist_watch_track_admission"] = (PlaylistWatchTrackTable, "status, source, source_id, source_position, unavailable_next_retry_utc", false)
            ,
            ["idx_playlist_watch_missing_track_playlist"] = (PlaylistWatchMissingTrackTable, "source, source_id, status, source_position", false)
            ,
            ["idx_playlist_watch_missing_track_due"] = (PlaylistWatchMissingTrackTable, "status, retry_after_utc, source, source_id, source_position", false)
            ,
            ["idx_playlist_watch_missing_track_queue"] = (PlaylistWatchMissingTrackTable, "queue_uuid, status", false)
            ,
            ["idx_playlist_watch_missing_track_canonical"] = (PlaylistWatchMissingTrackTable, "canonical_key", false)
            ,
            ["ux_playlist_watch_missing_membership_member"] = (PlaylistWatchMissingMembershipTable, "source, source_id, track_source_id", true)
            ,
            ["idx_playlist_watch_missing_membership_missing"] = (PlaylistWatchMissingMembershipTable, "missing_id", false)
            ,
            ["idx_playlist_sync_link_source"] = (PlaylistSyncLinkTable, "source, source_id", false)
            ,
            ["idx_playlist_sync_link_member_target"] = (PlaylistSyncLinkMemberTable, "target_id, target_playlist_id", false)
            ,
            ["idx_playlist_watch_target_membership_target"] = (PlaylistWatchTargetMembershipTable, "target_service, target_playlist_id", false)
            ,
            ["idx_playlist_watch_target_membership_track"] = (PlaylistWatchTargetMembershipTable, "source, source_id, track_source_id", false)
            ,
            ["idx_media_server_track_metadata_service_item"] = (MediaServerTrackMetadataTable, "service, target_item_id", false)
            ,
            ["idx_media_server_track_variant_metadata_service_item"] = (MediaServerTrackVariantMetadataTable, "service, audio_variant, target_item_id", false)
            ,
            ["idx_playlist_watch_download_claim_queue"] = (PlaylistWatchDownloadClaimTable, "queue_uuid, status", false)
            ,
            ["idx_playlist_watch_download_claim_status_updated"] = (PlaylistWatchDownloadClaimTable, "status, updated_at", false)
            ,
            ["idx_watchlist_sync_job_due"] = ("watchlist_sync_job", "status, next_attempt_utc, lease_until_utc, id", false)
            ,
            ["idx_watchlist_finalization_outbox_due"] = (WatchlistFinalizationOutboxTable, "status, next_attempt_utc, lease_until_utc, id", false)
            ,
            ["idx_media_server_refresh_outbox_due"] = (MediaServerRefreshOutboxTable, "status, next_attempt_utc, lease_until_utc, id", false)
            ,
            ["idx_watchlist_reconciliation_request_stage_due"] = (WatchlistReconciliationRequestTable, "stage, status, next_attempt_utc", false),
            ["idx_watchlist_reconciliation_request_updated"] = (WatchlistReconciliationRequestTable, "updated_at, kind, source, identifier", false)
            ,
            ["idx_watchlist_source_circuit_open"] = (WatchlistSourceCircuitStateTable, "watch_type, is_open, open_until_utc", false)
            ,
            ["idx_boomplay_deezer_track_mapping_deezer"] = (BoomplayDeezerTrackMappingTable, "deezer_track_id", false)
            ,
            ["idx_boomplay_slug_mapping_numeric"] = (BoomplaySlugMappingTable, "numeric_id", false)
            ,
            ["idx_boomplay_deezer_track_mapping_retry"] = (BoomplayDeezerTrackMappingTable, "status, next_retry_utc", false)
            ,
            ["idx_recommendation_rejection_library"] = (RecommendationRejectionTable, "library_id, folder_id, station_id", false)
            ,
            ["idx_recommendation_rejection_rejected"] = (RecommendationRejectionTable, "rejected_at_utc", false)
            ,
            ["idx_watchlist_history_source_created"] = (WatchlistHistoryTable, "source, created_at", false)
            ,
            ["idx_watchlist_history_item_created"] = (WatchlistHistoryTable, "item_key, created_at", false)
            ,
            ["idx_watchlist_history_run_id"] = (WatchlistHistoryTable, "run_id", false)
            ,
            ["idx_playlist_watch_check_run_playlist_started"] = (PlaylistWatchCheckRunTable, "source, source_id, started_at_utc DESC, id DESC", false)
            ,
            ["idx_playlist_watch_check_run_started"] = (PlaylistWatchCheckRunTable, "started_at_utc DESC, id DESC", false)
            ,
            ["idx_playlist_watch_check_track_event_run_category"] = (PlaylistWatchCheckTrackEventTable, "run_id, category, id", false)
        };
    private readonly IConfiguration _configuration;
    private readonly ILogger<LibraryDbService> _logger;

    public LibraryDbService(IConfiguration configuration, ILogger<LibraryDbService> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        var rawConnection = Environment.GetEnvironmentVariable("LIBRARY_DB")
            ?? _configuration.GetConnectionString("Library");
        var connectionString = SqliteConnectionStringResolver.Resolve(rawConnection, "deezspotag.db");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            _logger.LogWarning("Library DB connection string not configured; skipping schema setup.");
            return;
        }

        var baseDir = AppContext.BaseDirectory;
        var schemaPath = Path.Join(baseDir, "Schema", "library.sql");
        if (!File.Exists(schemaPath))
        {
            schemaPath = Path.Join(AppContext.BaseDirectory, "..", "..", "..", "..", "DeezSpoTag.Services", "Library", "Schema", "library.sql");
            schemaPath = Path.GetFullPath(schemaPath);
        }

        if (!File.Exists(schemaPath))
        {
            _logger.LogWarning("Library schema file not found; skipping schema setup.");
            return;
        }

        var schemaSql = await File.ReadAllTextAsync(schemaPath, cancellationToken);
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqliteCommand(schemaSql, connection);
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException ex)
        {
            // The schema script is one batch, so a single statement that cannot run against this
            // install's CURRENT shape aborts every statement after it. That happens legitimately
            // during an upgrade: a statement can reference a column a later migration is about to
            // rename (playlist_sync_link_member.target_id is the case in point), and the rename has
            // not run yet because migrations run after this script.
            //
            // Retrying statement by statement lets the rest of the schema apply now, and the
            // migrations below still run in this same call, so the column is renamed and the index
            // is created on the next startup. Retrying the whole script verbatim would loop, so the
            // statements are split once and each is attempted independently.
            _logger.LogWarning(
                ex,
                "Library schema script did not apply cleanly against the current schema; applying it statement by statement and letting migrations finish the upgrade.");
            await ApplySchemaStatementByStatementAsync(connection, schemaSql, cancellationToken);
        }

        await ApplyMigrationsAsync(connection, cancellationToken);
        _logger.LogInformation("Library DB schema ensured.");
    }

    /// <summary>
    /// Applies a schema script one statement at a time, so a statement that cannot run against
    /// this install's current shape costs only itself instead of every statement after it.
    /// <para>
    /// The script contains trigger bodies, so splitting has to respect BEGIN...END blocks. A
    /// trigger's inner statements must not be run on their own, and a semicolon inside one is not
    /// a statement boundary.
    /// </para>
    /// </summary>
    private async Task ApplySchemaStatementByStatementAsync(
        SqliteConnection connection,
        string schemaSql,
        CancellationToken cancellationToken)
    {
        foreach (var statement in SplitSqlStatements(schemaSql))
        {
            try
            {
                await using var command = new SqliteCommand(statement, connection);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (SqliteException ex)
            {
                // Non-fatal by design: this is the fallback path, and the migrations that follow
                // are the ones responsible for bringing an older install forward. A statement
                // still missing after those is a genuine schema problem, so it is logged rather
                // than swallowed, and it does not stop the remaining statements.
                _logger.LogWarning(ex, "Library schema statement could not be applied and was skipped.");
            }
        }
    }

    /// <summary>
    /// Splits a SQL script into executable statements, treating a trigger body as one statement.
    /// </summary>
    internal static IEnumerable<string> SplitSqlStatements(string sql)
    {
        var statements = new List<string>();
        var current = new System.Text.StringBuilder();
        var inTrigger = false;

        foreach (var rawLine in sql.Split('\n'))
        {
            var trimmed = rawLine.Trim();

            // Preserve newlines so views and triggers keep their original text.
            if (current.Length > 0)
            {
                current.Append('\n');
            }

            if (!inTrigger)
            {
                current.Append(rawLine);
                if (trimmed.StartsWith("CREATE TRIGGER", StringComparison.OrdinalIgnoreCase)
                    || trimmed.StartsWith("CREATE TEMP TRIGGER", StringComparison.OrdinalIgnoreCase)
                    || trimmed.StartsWith("CREATE TEMPORARY TRIGGER", StringComparison.OrdinalIgnoreCase))
                {
                    inTrigger = true;
                }
            }
            else
            {
                current.Append(rawLine);
            }

            if (!inTrigger && trimmed.EndsWith(';'))
            {
                var statement = current.ToString().Trim();
                if (statement.Length > 0)
                {
                    statements.Add(statement);
                }

                current.Clear();
            }
            else if (inTrigger && trimmed.EndsWith("END;", StringComparison.OrdinalIgnoreCase))
            {
                var statement = current.ToString().Trim();
                if (statement.Length > 0)
                {
                    statements.Add(statement);
                }

                current.Clear();
                inTrigger = false;
            }
        }

        var trailing = current.ToString().Trim();
        if (trailing.Length > 0)
        {
            statements.Add(trailing);
        }

        return statements;
    }


    private static async Task ApplyMigrationsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await MigrateTrackSourceMembershipAsync(connection, cancellationToken);
        await EnsureTableAsync(connection, "DROP VIEW IF EXISTS playlist_watch_track_presentation_status;", cancellationToken);
        await EnsureTableAsync(connection, "DROP VIEW IF EXISTS playlist_watch_track_sync_progress;", cancellationToken);
        await EnsureTableAsync(connection, "DROP VIEW IF EXISTS playlist_watch_configured_sync_targets;", cancellationToken);
        await EnsureColumnAsync(connection, PlayHistoryTable, "folder_id", BigIntType, cancellationToken);
        var playHistoryRebuilt = await MigratePlayHistoryIdentityAsync(connection, cancellationToken);
        await EnsureIndexAsync(connection, "idx_play_history_library", PlayHistoryTable, LibraryIdColumn, unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_play_history_folder", PlayHistoryTable, "folder_id", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_play_history_user_source_time", PlayHistoryTable, "plex_user_id, source, played_at_utc DESC", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_play_history_user_library_time", PlayHistoryTable, "plex_user_id, library_id, played_at_utc DESC", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_play_history_user_library_track_time", PlayHistoryTable, "plex_user_id, library_id, track_id, played_at_utc DESC", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_play_history_user_folder_time", PlayHistoryTable, "plex_user_id, folder_id, played_at_utc DESC", unique: false, cancellationToken);
        await DropIndexIfExistsAsync(connection, "idx_play_history_user", cancellationToken);
        await DropIndexIfExistsAsync(connection, "idx_play_history_played_at", cancellationToken);
        if (playHistoryRebuilt)
        {
            await VacuumAsync(connection, cancellationToken);
            await MarkMigrationCompletedAsync(connection, PlayHistoryIdentityMigrationId, cancellationToken);
            await CheckpointWalAsync(connection, cancellationToken);
        }
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS background_job_state (
    job_key TEXT NOT NULL PRIMARY KEY,
    status TEXT NOT NULL DEFAULT 'idle',
    last_started_at_utc TEXT,
    last_finished_at_utc TEXT,
    next_due_at_utc TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);", cancellationToken);
        await EnsureIndexAsync(connection, "idx_background_job_state_due", BackgroundJobStateTable, "status, next_due_at_utc", unique: false, cancellationToken);

        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS playlist_sync_link (
    link_id TEXT NOT NULL,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    direction TEXT NOT NULL DEFAULT 'oneway',
    enabled INTEGER NOT NULL DEFAULT 1,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (link_id)
);", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS playlist_sync_link_member (
    link_id TEXT NOT NULL REFERENCES playlist_sync_link(link_id) ON DELETE CASCADE,
    target_id TEXT NOT NULL,
    target_kind TEXT NOT NULL DEFAULT 'library',
    target_playlist_id TEXT,
    target_name TEXT,
    sync_mode TEXT NOT NULL DEFAULT 'mirror',
    role TEXT NOT NULL DEFAULT 'mirror',
    enabled INTEGER NOT NULL DEFAULT 1,
    position INTEGER NOT NULL DEFAULT 0,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (link_id, target_id)
);", cancellationToken);
        // The rename has to happen before the index below, which is declared on target_id: an
        // install still carrying the v1 target_service column would fail the index otherwise.
        await MigratePlaylistSyncTargetKindAsync(connection, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_sync_link_source", PlaylistSyncLinkTable, "source, source_id", unique: false, cancellationToken);
        // Each step below is individually non-fatal. This chain runs on every startup, so a
        // statement that fails must not stop the app from booting; a playlist-sync table is
        // not worth a server that will not start.
        try
        {
            await EnsureIndexAsync(connection, "idx_playlist_sync_link_member_target", PlaylistSyncLinkMemberTable, "target_id, target_playlist_id", unique: false, cancellationToken);
            try
        {
            await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS playlist_sync_snapshot (
    link_id TEXT NOT NULL,
    target_id TEXT NOT NULL,
    track_source_ids_json TEXT NOT NULL,
    recorded_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (link_id, target_id)
);", cancellationToken);
        }
        catch (SqliteException ex)
        {
            // Non-fatal: N-way reconcile degrades to "no baseline recorded" rather than blocking
            // startup. The first pass then establishes one and refuses destructive writes.
            System.Diagnostics.Debug.WriteLine("Playlist sync snapshot table could not be created. " + ex.Message);
        }

        await BackfillPlaylistSyncLinksAsync(connection, cancellationToken);
        }
        catch (SqliteException ex)
        {
            System.Diagnostics.Debug.WriteLine(
                "Playlist sync link schema step failed; playlist sync may need recreating. " + ex.Message);
        }

        await EnsureColumnAsync(connection, ArtistTable, DeezerIdColumn, TextType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistTable, "metadata_json", TextType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistTable, "preferred_background_path", TextType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistTable, "apple_biography", TextType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistTable, "apple_biography_checked_at", TextType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistTable, "lastfm_images_checked_at", TextType, cancellationToken);
        await EnsureIndexAsync(connection, "idx_artist_name_nocase", ArtistTable, "name COLLATE NOCASE", unique: false, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS artist_metadata_policy (
    artist_id BIGINT NOT NULL REFERENCES artist(id) ON DELETE CASCADE,
    sync_blocked INTEGER NOT NULL DEFAULT 0,
    ocr_text_art_blocking_enabled INTEGER NOT NULL DEFAULT 1,
    selected_targets_json TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (artist_id)
);", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS artist_artwork_cache (
    artist_id BIGINT NOT NULL REFERENCES artist(id) ON DELETE CASCADE,
    role TEXT NOT NULL,
    identity TEXT NOT NULL,
    source TEXT,
    original_url TEXT,
    local_path TEXT,
    content_hash TEXT,
    width INTEGER,
    height INTEGER,
    ocr_status TEXT,
    detected_text TEXT,
    text_art_blocked INTEGER NOT NULL DEFAULT 0,
    user_blocked INTEGER NOT NULL DEFAULT 0,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    last_seen_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (artist_id, role, identity)
);", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS artist_biography_cache (
    artist_id BIGINT NOT NULL REFERENCES artist(id) ON DELETE CASCADE,
    source TEXT NOT NULL,
    biography TEXT,
    language TEXT,
    selected INTEGER NOT NULL DEFAULT 0,
    fetched_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (artist_id, source)
);", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS artist_visual_usage (
    artist_id BIGINT NOT NULL REFERENCES artist(id) ON DELETE CASCADE,
    slot TEXT NOT NULL,
    content_hash TEXT NOT NULL,
    identity TEXT,
    used_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (artist_id, slot, content_hash)
);", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS artist_location_override (
    artist_id BIGINT NOT NULL,
    city TEXT,
    country TEXT,
    country_code TEXT,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (artist_id)
);", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS artist_biography_rotation (
    artist_id BIGINT NOT NULL REFERENCES artist(id) ON DELETE CASCADE,
    last_source TEXT NOT NULL,
    used_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (artist_id)
);", cancellationToken);
        await EnsureColumnAsync(connection, "artist_biography_rotation", "last_source_id", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnAsync(connection, "artist_biography_rotation", "profile_cursors_json", "TEXT NOT NULL DEFAULT '{}'", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS artist_server_sync_state (
    artist_id BIGINT NOT NULL REFERENCES artist(id) ON DELETE CASCADE,
    server TEXT NOT NULL,
    last_cache_refresh_utc TEXT,
    last_sync_utc TEXT,
    last_avatar_hash TEXT,
    last_background_hash TEXT,
    last_biography_hash TEXT,
    avatar_rotation_index INTEGER NOT NULL DEFAULT 0,
    background_rotation_index INTEGER NOT NULL DEFAULT 0,
    last_result TEXT,
    last_error TEXT,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (artist_id, server)
);", cancellationToken);
        await EnsureIndexAsync(connection, "idx_artist_artwork_cache_artist_role", "artist_artwork_cache", "artist_id, role", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_artist_server_sync_state_artist", "artist_server_sync_state", "artist_id", unique: false, cancellationToken);
        await MigrateCanonicalArtistIdentitiesAsync(connection, cancellationToken);

        await EnsureColumnAsync(connection, AlbumTable, DeezerIdColumn, TextType, cancellationToken);
        await EnsureColumnAsync(connection, AlbumTable, "metadata_json", TextType, cancellationToken);
        await EnsureColumnAsync(connection, AlbumTable, "has_animated_artwork", $"{IntegerType} DEFAULT 0", cancellationToken);
        await EnsureIndexAsync(connection, "idx_album_artist_id", AlbumTable, ArtistIdColumn, unique: false, cancellationToken);

        await EnsureColumnAsync(connection, TrackTable, DeezerIdColumn, TextType, cancellationToken);
        await EnsureColumnsAsync(
            connection,
            TrackTable,
            cancellationToken,
            ("lyrics_type", TextType),
            ("tag_title", TextType),
            ("tag_artist", TextType),
            ("tag_album", TextType),
            ("tag_album_artist", TextType),
            ("tag_version", TextType),
            ("tag_label", TextType),
            ("tag_catalog_number", TextType),
            ("tag_bpm", IntegerType),
            ("tag_key", TextType),
            ("tag_track_total", IntegerType),
            ("tag_duration_ms", IntegerType),
            ("tag_year", IntegerType),
            ("tag_track_no", IntegerType),
            ("tag_disc", IntegerType),
            ("tag_genre", TextType),
            ("tag_isrc", TextType),
            ("tag_release_date", TextType),
            ("tag_publish_date", TextType),
            ("tag_url", TextType),
            ("tag_release_id", TextType),
            ("tag_track_id", TextType),
            ("tag_meta_tagged_date", TextType),
            ("lyrics_unsynced", TextType),
            ("lyrics_synced", TextType),
            ("metadata_json", TextType));
        await EnsureIndexAsync(connection, "idx_track_album_id", TrackTable, AlbumIdColumn, unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_track_local_audio_file_id", TrackLocalTable, "audio_file_id", unique: false, cancellationToken);

        await EnsureColumnAsync(connection, AudioFileTable, "extension", TextType, cancellationToken);
        await EnsureColumnAsync(connection, AudioFileTable, "relative_path", TextType, cancellationToken);
        await EnsureColumnAsync(connection, AudioFileTable, "audio_variant", TextType, cancellationToken);
        await EnsureIndexAsync(connection, "idx_audio_file_folder_relative", AudioFileTable, "folder_id, relative_path", unique: true, cancellationToken);
        await BackfillAudioFileRelativePathsAsync(connection, cancellationToken);
        await BackfillAudioFileVariantsAsync(connection, cancellationToken);
        await BackfillAudioFileAtmosQualityRanksAsync(connection, cancellationToken);

        await EnsureColumnAsync(connection, DownloadTaskTable, "lyrics_status", TextType, cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "file_extension", TextType, cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "bitrate_kbps", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "content_type", TextType, cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "isrc", TextType, cancellationToken);

        foreach (var source in DownloadSources)
        {
            await EnsureColumnAsync(connection, DownloadTaskTable, $"{source}_track_id", TextType, cancellationToken);
            await EnsureColumnAsync(connection, DownloadTaskTable, $"{source}_album_id", TextType, cancellationToken);
            await EnsureColumnAsync(connection, DownloadTaskTable, $"{source}_artist_id", TextType, cancellationToken);
        }

        await EnsureColumnAsync(connection, DownloadTaskTable, DestinationFolderIdColumn, IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "move_status", TextType, cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "enrichment_status", TextType, cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "final_destinations_json", TextType, cancellationToken);
        await EnsureIndexAsync(connection, "idx_download_task_isrc", DownloadTaskTable, "isrc", unique: false, cancellationToken);

        foreach (var source in DownloadSources)
        {
            await EnsureIndexAsync(connection, $"idx_download_task_{source}_track", DownloadTaskTable, $"{source}_track_id", unique: false, cancellationToken);
            await EnsureIndexAsync(connection, $"idx_download_task_{source}_album", DownloadTaskTable, $"{source}_album_id", unique: false, cancellationToken);
            await EnsureIndexAsync(connection, $"idx_download_task_{source}_artist", DownloadTaskTable, $"{source}_artist_id", unique: false, cancellationToken);
        }

        await EnsureIndexAsync(connection, "idx_download_task_destination_folder", DownloadTaskTable, DestinationFolderIdColumn, unique: false, cancellationToken);

        await EnsureColumnAsync(connection, FolderTable, LibraryIdColumn, BigIntType, cancellationToken);
        await EnsureIndexAsync(connection, "idx_folder_library_id", FolderTable, LibraryIdColumn, unique: false, cancellationToken);
        await EnsureColumnAsync(connection, FolderTable, "auto_tag_profile_id", TextType, cancellationToken);
        await EnsureColumnAsync(connection, FolderTable, "auto_tag_enabled", $"{IntegerType} DEFAULT 1", cancellationToken);
        await EnsureColumnAsync(connection, FolderTable, "desired_quality", $"{IntegerType} DEFAULT 27", cancellationToken);
        await EnsureColumnAsync(connection, FolderTable, "desired_quality_value", TextType, cancellationToken);
        await EnsureColumnAsync(connection, FolderTable, "convert_enabled", $"{IntegerType} DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, FolderTable, "convert_format", TextType, cancellationToken);
        await EnsureColumnAsync(connection, FolderTable, "convert_bitrate", TextType, cancellationToken);

        // Soulseek sharing state lives on the folder row on purpose: the folder tab is the single source of
        // truth for whether a folder is shared, and the design forbids a second competing toggle elsewhere.
        // Default 0 because sharing must be an explicit opt-in per folder.
        // No index is added: the enabled-folder read goes through GetFoldersAsync and filters in memory, the
        // same way every other folder mutation re-reads, so there is no query to index for yet.
        await EnsureColumnAsync(connection, FolderTable, "soulseek_share_enabled", $"{IntegerType} DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, FolderTable, "soulseek_share_alias", TextType, cancellationToken);
        await EnsureColumnAsync(connection, FolderTable, "soulseek_share_include", TextType, cancellationToken);
        await EnsureColumnAsync(connection, FolderTable, "soulseek_share_exclude", TextType, cancellationToken);
        await EnsureColumnAsync(connection, FolderTable, "soulseek_share_scan_status", TextType, cancellationToken);
        await EnsureColumnAsync(connection, FolderTable, "soulseek_share_scan_at", TextType, cancellationToken);
        await BackfillFolderLibraryLinksAsync(connection, cancellationToken);
        await DropColumnIfExistsAsync(connection, FolderTable, "plex_section_id", cancellationToken);
        await DropColumnIfExistsAsync(connection, FolderTable, "jellyfin_library_id", cancellationToken);
        await DropColumnIfExistsAsync(connection, FolderTable, "navidrome_library_id", cancellationToken);
        await EnsureColumnAsync(connection, PlayHistoryTable, "remote_library_id", TextType, cancellationToken);
        await EnsureIndexAsync(
            connection,
            "idx_play_history_remote_library_time",
            PlayHistoryTable,
            "plex_user_id, source, remote_library_id, played_at_utc DESC",
            unique: false,
            cancellationToken);
        await BackfillPlayHistoryFolderLinksAsync(connection, cancellationToken);
        await MigrateMelodayAutomaticScopeAsync(connection, cancellationToken);

        await EnsureColumnAsync(connection, PlaylistWatchStateTable, "batch_next_offset", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchStateTable, "batch_processing_snapshot_id", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchStateTable, "last_run_status", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchStateTable, "last_run_message", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchStateTable, "next_attempt_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchStateTable, "consecutive_failures", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchStateTable, "current_phase", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchStateTable, "current_track_index", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchStateTable, "current_track_total", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchStateTable, "heartbeat_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchStateTable, "deadline_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchStateTable, "recovery_generation", $"{IntegerType} NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchStateTable, "ignored_blocked_track_count", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchStateTable, "rerouted_track_count", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchStateTable, "presentation_updated_at", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchlistTable, "description", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchlistTable, "sync_priority", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchlistTable, "owner_name", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchlistTable, "source_url", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchlistTable, "source_storefront", TextType, cancellationToken);
        await BackfillPlaylistWatchlistPrioritiesAsync(connection, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchPreferencesTable, "preferred_engine", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchPreferencesTable, "download_engine_order_json", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchPreferencesTable, "download_variant_mode", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchPreferencesTable, "sync_mode", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchPreferencesTable, "atmos_destination_folder_id", BigIntType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchPreferencesTable, "sync_targets_json", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchPreferencesTable, "update_artwork", $"{IntegerType} DEFAULT 1", cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchPreferencesTable, "reuse_saved_artwork", $"{IntegerType} DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchPreferencesTable, "plex_playlist_id", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchPreferencesTable, "jellyfin_playlist_id", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchPreferencesTable, "navidrome_playlist_id", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchPreferencesTable, "routing_rules_json", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchPreferencesTable, "ignore_rules_json", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "status", $"{TextType} DEFAULT 'queued'", cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, UpdatedAtColumn, TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "version", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await ExecuteIfTableExistsAsync(connection, PlaylistWatchTrackTable, @"
UPDATE playlist_watch_track
SET updated_at = strftime('%Y-%m-%d %H:%M:%f', 'now'), version = version + 1
WHERE updated_at IS NULL OR TRIM(updated_at) = '';", cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "unavailable_reason", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "unavailable_since_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "unavailable_last_checked_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "unavailable_next_retry_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "unavailable_settings_fingerprint", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "local_track_id", BigIntType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "identity_status", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "identity_reason", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "redirect_track_source_id", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "redirect_reason", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "verified_at_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "source_position", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "title", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "artist", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "album", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "duration_ms", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "cover_url", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "candidate_revision", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "last_snapshot_id", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, "mapping_status", TextType, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watch_track_admission", PlaylistWatchTrackTable, "status, source, source_id, source_position, unavailable_next_retry_utc", unique: false, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS playlist_watch_missing_track (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    track_source_id TEXT NOT NULL,
    isrc TEXT,
    source_position INTEGER,
    title TEXT,
    artist TEXT,
    album TEXT,
    duration_ms INTEGER,
    cover_url TEXT,
    deezer_id TEXT,
    mapping_status TEXT,
    status TEXT NOT NULL DEFAULT 'missing',
    snapshot_id TEXT,
    candidate_revision TEXT,
    provider_readiness_revision TEXT,
    queue_uuid TEXT,
    last_error TEXT,
    retry_after_utc TEXT,
    identity_resolution_json TEXT,
    identity_resolved_at_utc TEXT,
    release_identity TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE(source, source_id, track_source_id)
);", cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchMissingTrackTable, "identity_resolution_json", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchMissingTrackTable, "identity_resolved_at_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchMissingTrackTable, "release_identity", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchMissingTrackTable, "canonical_key", TextType, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS playlist_watch_missing_membership (
    missing_id INTEGER NOT NULL REFERENCES playlist_watch_missing_track(id) ON DELETE CASCADE,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    track_source_id TEXT NOT NULL,
    source_position INTEGER,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (missing_id, source, source_id, track_source_id)
);", cancellationToken);
        await EnsureIndexAsync(connection, "ux_playlist_watch_missing_membership_member", "playlist_watch_missing_membership", "source, source_id, track_source_id", unique: true, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watch_missing_membership_missing", "playlist_watch_missing_membership", "missing_id", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watch_missing_track_canonical", PlaylistWatchMissingTrackTable, "canonical_key", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watch_missing_track_playlist", PlaylistWatchMissingTrackTable, "source, source_id, status, source_position", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watch_missing_track_due", PlaylistWatchMissingTrackTable, "status, retry_after_utc, source, source_id, source_position", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watch_missing_track_queue", PlaylistWatchMissingTrackTable, "queue_uuid, status", unique: false, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS playlist_watch_target_membership (
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    track_source_id TEXT NOT NULL,
    target_service TEXT NOT NULL,
    target_playlist_id TEXT NOT NULL,
    target_item_id TEXT,
    local_track_id BIGINT,
    sync_status TEXT NOT NULL DEFAULT 'waiting_for_target',
    verified_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (source, source_id, track_source_id, target_service)
);", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS media_server_track_metadata (
    track_id BIGINT NOT NULL,
    service TEXT NOT NULL,
    target_item_id TEXT NOT NULL,
    file_path TEXT,
    updated_at_utc TEXT NOT NULL,
    PRIMARY KEY (track_id, service)
);", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS media_server_path_mapping (
    service TEXT NOT NULL,
    server_root TEXT NOT NULL,
    local_root TEXT NOT NULL,
    sample_count INTEGER NOT NULL DEFAULT 1,
    updated_at_utc TEXT NOT NULL,
    PRIMARY KEY (service, server_root)
);", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS media_server_track_variant_metadata (
    track_id BIGINT NOT NULL,
    service TEXT NOT NULL,
    audio_variant TEXT NOT NULL,
    target_item_id TEXT NOT NULL,
    file_path TEXT,
    updated_at_utc TEXT NOT NULL,
    PRIMARY KEY (track_id, service, audio_variant)
);", cancellationToken);
        await MigrateLegacyPlaylistWatchTargetMembershipAsync(connection, cancellationToken);
        await EnsureTableAsync(connection, @"
	CREATE TABLE IF NOT EXISTS playlist_watch_download_claim (
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    track_source_id TEXT NOT NULL,
    queue_uuid TEXT NOT NULL,
    destination_folder_id BIGINT,
    status TEXT NOT NULL DEFAULT 'pending',
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (source, source_id, track_source_id, queue_uuid)
);", cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watch_download_claim_status_updated", PlaylistWatchDownloadClaimTable, "status, updated_at", unique: false, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS watchlist_sync_job (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    source TEXT NOT NULL,
    playlist_id TEXT NOT NULL,
    track_id TEXT NOT NULL,
    target_service TEXT NOT NULL,
    queue_uuid TEXT,
    snapshot_id TEXT,
    destination_folder_id BIGINT,
    final_file_paths_json TEXT,
    attempt_count INTEGER NOT NULL DEFAULT 0,
    status TEXT NOT NULL DEFAULT 'pending',
    dirty INTEGER NOT NULL DEFAULT 0,
    lease_owner TEXT,
    lease_until_utc TEXT,
    next_attempt_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    last_error TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (source, playlist_id, track_id, target_service)
);", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS playlist_watch_artwork_state (
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    remote_identity TEXT,
    still_content_hash TEXT,
    still_local_path TEXT,
    animated_content_hash TEXT,
    animated_local_path TEXT,
    status TEXT NOT NULL DEFAULT 'unknown',
    last_error TEXT,
    last_checked_utc TEXT,
    revision TEXT,
    artwork_changed_utc TEXT,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (source, source_id)
);", cancellationToken);
        await EnsureColumnAsync(connection, "playlist_watch_artwork_state", "artwork_changed_utc", TextType, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS playlist_watch_artwork_target_state (
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    target_service TEXT NOT NULL,
    applied_revision TEXT,
    status TEXT NOT NULL DEFAULT 'pending',
    last_error TEXT,
    last_attempt_utc TEXT,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (source, source_id, target_service)
);", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS watchlist_finalization_outbox (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    queue_uuid TEXT NOT NULL UNIQUE,
    payload_json TEXT,
    final_file_paths_json TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'pending',
    attempt_count INTEGER NOT NULL DEFAULT 0,
    next_attempt_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    lease_owner TEXT,
    lease_until_utc TEXT,
    last_error TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    destination_folder_id BIGINT,
    plex_handoff_required INTEGER NOT NULL DEFAULT 0,
    plex_handoff_state TEXT NOT NULL DEFAULT 'none',
    plex_handoff_evidence_hash TEXT
);", cancellationToken);
        await EnsureColumnAsync(connection, WatchlistFinalizationOutboxTable, "destination_folder_id", BigIntType, cancellationToken);
        await EnsureColumnAsync(connection, WatchlistFinalizationOutboxTable, "plex_handoff_required", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, WatchlistFinalizationOutboxTable, "plex_handoff_state", "TEXT NOT NULL DEFAULT 'none'", cancellationToken);
        await EnsureColumnAsync(connection, WatchlistFinalizationOutboxTable, "plex_handoff_evidence_hash", TextType, cancellationToken);
        await EnsureIndexAsync(connection, "idx_watchlist_finalization_outbox_due", WatchlistFinalizationOutboxTable, "status, next_attempt_utc, lease_until_utc, id", unique: false, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS media_server_refresh_outbox (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    destination_folder_id INTEGER NOT NULL,
    target_service TEXT NOT NULL,
    changed_file_paths_json TEXT NOT NULL,
    requested_track_ids_json TEXT NOT NULL DEFAULT '[]',
    status TEXT NOT NULL DEFAULT 'pending',
    attempt_count INTEGER NOT NULL DEFAULT 0,
    next_attempt_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    lease_owner TEXT,
    lease_until_utc TEXT,
    last_error TEXT,
    deadline_utc TEXT,
    scan_submitted_utc TEXT,
    submitted_scan_scopes_json TEXT NOT NULL DEFAULT '[]',
    submitted_scope_paths_json TEXT NOT NULL DEFAULT '{}',
    origin TEXT NOT NULL DEFAULT 'download',
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (destination_folder_id, target_service)
);", cancellationToken);
        await EnsureColumnAsync(connection, MediaServerRefreshOutboxTable, "origin", "TEXT NOT NULL DEFAULT 'download'", cancellationToken);
        await EnsureColumnAsync(connection, MediaServerRefreshOutboxTable, "requested_track_ids_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await EnsureColumnAsync(connection, MediaServerRefreshOutboxTable, "deadline_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, MediaServerRefreshOutboxTable, "scan_submitted_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, MediaServerRefreshOutboxTable, "submitted_scan_scopes_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await EnsureColumnAsync(connection, MediaServerRefreshOutboxTable, "submitted_scope_paths_json", "TEXT NOT NULL DEFAULT '{}'", cancellationToken);
        await EnsureIndexAsync(connection, "idx_media_server_refresh_outbox_due", MediaServerRefreshOutboxTable, "status, next_attempt_utc, lease_until_utc, id", unique: false, cancellationToken);
        await MigrateWeeklyRecommendationFolderScopeAsync(connection, cancellationToken);
        await RepairWeeklyRecommendationFolderProvenanceAsync(connection, cancellationToken);
        await MigrateAndDropWatchlistSharedIdentityAsync(connection, cancellationToken);
        await MigratePlaylistWatchMissingTracksToSharedRecordsAsync(connection, cancellationToken);
        await MigrateWatchlistSyncJobsToTargetsAsync(connection, cancellationToken);
        await EnsureColumnAsync(connection, "watchlist_sync_job", "queue_uuid", TextType, cancellationToken);
        await EnsureColumnAsync(connection, "watchlist_sync_job", "lease_owner", TextType, cancellationToken);
        await EnsureColumnAsync(connection, "watchlist_sync_job", "snapshot_id", TextType, cancellationToken);
        await EnsureColumnAsync(connection, "watchlist_sync_job", "dirty", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await MigrateWatchlistSyncJobsToPerTargetPlaylistScopeAsync(connection, cancellationToken);
        await EnsureColumnAsync(connection, "watchlist_sync_job", "dirty", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, "watchlist_sync_job", "plex_identity_probe_next_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, "watchlist_sync_job", "plex_identity_probe_deadline_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, "watchlist_sync_job", "plex_identity_probe_state", TextType, cancellationToken);
        await DropIndexIfExistsAsync(connection, "idx_watchlist_sync_job_due", cancellationToken);
        await EnsureIndexAsync(connection, "idx_watchlist_sync_job_due", "watchlist_sync_job", "status, next_attempt_utc, lease_until_utc, id", unique: false, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS watchlist_reconciliation_request (
    kind TEXT NOT NULL,
    source TEXT NOT NULL DEFAULT '',
    identifier TEXT NOT NULL DEFAULT '',
    status TEXT NOT NULL DEFAULT 'pending',
    stage TEXT NOT NULL DEFAULT 'fetch',
    generation TEXT NOT NULL DEFAULT '',
    prepared_snapshot_json TEXT,
    attempt_count INTEGER NOT NULL DEFAULT 0,
    next_attempt_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    lease_owner TEXT,
    lease_until_utc TEXT,
    last_error TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (kind, source, identifier)
);", cancellationToken);
        await EnsureColumnAsync(connection, WatchlistReconciliationRequestTable, "stage", $"{TextType} NOT NULL DEFAULT 'fetch'", cancellationToken);
        await EnsureColumnAsync(connection, WatchlistReconciliationRequestTable, "generation", $"{TextType} NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnAsync(connection, WatchlistReconciliationRequestTable, "prepared_snapshot_json", TextType, cancellationToken);
        await EnsureIndexAsync(connection, "idx_watchlist_reconciliation_request_stage_due", WatchlistReconciliationRequestTable, "stage, status, next_attempt_utc", unique: false, cancellationToken);
        await EnsureColumnAsync(connection, WatchlistReconciliationRequestTable, "status", $"{TextType} NOT NULL DEFAULT 'pending'", cancellationToken);
        await EnsureColumnAsync(connection, WatchlistReconciliationRequestTable, "attempt_count", $"{IntegerType} NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, WatchlistReconciliationRequestTable, "next_attempt_utc", $"{TextType} NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnAsync(connection, WatchlistReconciliationRequestTable, "lease_owner", TextType, cancellationToken);
        await EnsureColumnAsync(connection, WatchlistReconciliationRequestTable, "lease_until_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, WatchlistReconciliationRequestTable, "last_error", TextType, cancellationToken);
        await EnsureIndexAsync(connection, "idx_watchlist_reconciliation_request_updated", WatchlistReconciliationRequestTable, "updated_at, kind, source, identifier", unique: false, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS watchlist_scheduler_state (
    watch_type TEXT NOT NULL PRIMARY KEY,
    active_source TEXT,
    active_source_id TEXT,
    active_started_utc TEXT,
    last_progress_utc TEXT,
    cycle_status TEXT NOT NULL DEFAULT 'idle',
    cycle_started_utc TEXT,
    cycle_completed_utc TEXT,
    next_cycle_utc TEXT,
    last_cycle_track_changes INTEGER NOT NULL DEFAULT 0,
    last_cycle_artwork_changes INTEGER NOT NULL DEFAULT 0,
    last_cycle_platforms_json TEXT,
    zero_queue_streak INTEGER NOT NULL DEFAULT 0,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);", cancellationToken);
        const string watchlistSchedulerStateTable = "watchlist_scheduler_state";
        await EnsureColumnAsync(connection, watchlistSchedulerStateTable, "cycle_status", $"{TextType} NOT NULL DEFAULT 'idle'", cancellationToken);
        await EnsureColumnAsync(connection, watchlistSchedulerStateTable, "cycle_started_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, watchlistSchedulerStateTable, "cycle_completed_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, watchlistSchedulerStateTable, "next_cycle_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, watchlistSchedulerStateTable, "last_cycle_track_changes", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, watchlistSchedulerStateTable, "last_cycle_artwork_changes", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, watchlistSchedulerStateTable, "last_cycle_platforms_json", TextType, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS watchlist_source_circuit_state (
    watch_type TEXT NOT NULL,
    source TEXT NOT NULL,
    is_open INTEGER NOT NULL DEFAULT 0,
    open_until_utc TEXT,
    reason TEXT,
    fingerprint TEXT,
    failure_count INTEGER NOT NULL DEFAULT 0,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (watch_type, source)
);", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS watchlist_target_circuit_state (
    target_service TEXT NOT NULL,
    is_open INTEGER NOT NULL DEFAULT 0,
    open_until_utc TEXT,
    reason TEXT,
    failure_count INTEGER NOT NULL DEFAULT 0,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (target_service)
);", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS watchlist_target_capability (
    target_service TEXT NOT NULL,
    capability TEXT NOT NULL,
    supported INTEGER NOT NULL,
    last_checked_utc TEXT NOT NULL,
    last_error TEXT,
    PRIMARY KEY (target_service, capability)
);", cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchlistTable, SourceIdColumn, TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchPreferencesTable, SourceIdColumn, TextType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistWatchlistTable, "destination_folder_id", BigIntType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistWatchlistTable, "destination_folder_override", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistWatchlistTable, "album_groups_json", TextType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistWatchlistTable, "top_songs_enabled", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistWatchlistTable, "latest_releases_only", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistWatchlistTable, "preferred_engine", TextType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistWatchlistTable, "download_engine_order_json", TextType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistWatchlistTable, "routing_rules_json", TextType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistWatchlistTable, "atmos_destination_folder_id", BigIntType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistWatchlistTable, "atmos_destination_folder_override", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistWatchlistTable, "download_variant_mode", TextType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistWatchlistTable, "top_songs_sync_mode", TextType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistWatchlistTable, "download_discography_enabled", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, ArtistWatchlistTable, "ignore_rules_json", TextType, cancellationToken);
        await EnsureColumnAsync(connection, "artist_watch_state", "apple_next_offset", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, "artist_watch_state", "tidal_next_offset", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, "artist_watch_state", "deezer_next_offset", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, "artist_watch_state", "last_run_status", TextType, cancellationToken);
        await EnsureColumnAsync(connection, "artist_watch_state", "last_run_message", TextType, cancellationToken);
        await EnsureColumnAsync(connection, "artist_watch_state", "next_attempt_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, "artist_watch_state", "consecutive_failures", IntegerType, cancellationToken);
        await EnsureColumnAsync(connection, "artist_watch_state", "current_phase", TextType, cancellationToken);
        await EnsureColumnAsync(connection, "artist_watch_state", "heartbeat_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, "artist_watch_state", "deadline_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchStateTable, SourceIdColumn, TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchTrackTable, SourceIdColumn, TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistWatchIgnoreTable, SourceIdColumn, TextType, cancellationToken);
        await EnsureColumnAsync(connection, WatchlistHistoryTable, SourceIdColumn, TextType, cancellationToken);
        await EnsureColumnAsync(connection, WatchlistHistoryTable, "item_key", TextType, cancellationToken);
        await EnsureColumnAsync(connection, WatchlistHistoryTable, "run_id", BigIntType, cancellationToken);
        await EnsureColumnAsync(connection, WatchlistHistoryTable, "display_name", TextType, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS playlist_watch_check_run (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    playlist_name TEXT NOT NULL,
    watch_type TEXT NOT NULL DEFAULT 'playlist',
    started_at_utc TEXT NOT NULL,
    completed_at_utc TEXT,
    status TEXT NOT NULL DEFAULT 'running',
    message TEXT,
    source_track_count INTEGER NOT NULL DEFAULT 0,
    observed_track_count INTEGER NOT NULL DEFAULT 0,
    already_local_count INTEGER NOT NULL DEFAULT 0,
    selected_for_admission_count INTEGER NOT NULL DEFAULT 0,
    queued_count INTEGER NOT NULL DEFAULT 0,
    shared_queue_linked_count INTEGER NOT NULL DEFAULT 0,
    blocked_count INTEGER NOT NULL DEFAULT 0,
    unavailable_count INTEGER NOT NULL DEFAULT 0,
    unmapped_count INTEGER NOT NULL DEFAULT 0,
    failed_count INTEGER NOT NULL DEFAULT 0,
    deferred_count INTEGER NOT NULL DEFAULT 0,
    snapshot_id TEXT,
    candidate_revision TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS playlist_watch_check_track_event (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    run_id BIGINT NOT NULL REFERENCES playlist_watch_check_run(id) ON DELETE CASCADE,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    track_source_id TEXT NOT NULL,
    title TEXT,
    artist TEXT,
    category TEXT NOT NULL,
    reason TEXT,
    source_position INTEGER,
    created_at_utc TEXT NOT NULL,
    UNIQUE(run_id, track_source_id, category)
);", cancellationToken);
        await EnsureIndexAsync(connection, "idx_watchlist_history_run_id", WatchlistHistoryTable, "run_id", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watch_check_run_playlist_started", PlaylistWatchCheckRunTable, "source, source_id, started_at_utc DESC, id DESC", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watch_check_run_started", PlaylistWatchCheckRunTable, "started_at_utc DESC, id DESC", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watch_check_track_event_run_category", PlaylistWatchCheckTrackEventTable, "run_id, category, id", unique: false, cancellationToken);
        await RepairPlaylistWatchCheckTrackEventOutcomesAsync(connection, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS playlist_track_candidate_cache (
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    snapshot_id TEXT,
    candidates_json TEXT NOT NULL,
    schema_version INTEGER NOT NULL DEFAULT 0,
    identity_revision TEXT,
    provider_readiness_revision TEXT,
    is_complete INTEGER NOT NULL DEFAULT 0,
    source_items_observed INTEGER,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (source, source_id)
);", cancellationToken);
        await EnsureColumnAsync(connection, PlaylistTrackCandidateCacheTable, "schema_version", $"{IntegerType} NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, PlaylistTrackCandidateCacheTable, "identity_revision", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistTrackCandidateCacheTable, "provider_readiness_revision", TextType, cancellationToken);
        await EnsureColumnAsync(connection, PlaylistTrackCandidateCacheTable, "is_complete", $"{IntegerType} NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, PlaylistTrackCandidateCacheTable, "source_items_observed", IntegerType, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS playlist_watch_target_sync_state (
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    target_service TEXT NOT NULL,
    applied_snapshot_id TEXT,
    status TEXT NOT NULL DEFAULT 'pending',
    last_error TEXT,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (source, source_id, target_service)
);", cancellationToken);
        const string playlistWatchTargetSyncStateTable = "playlist_watch_target_sync_state";
        await EnsureColumnAsync(connection, playlistWatchTargetSyncStateTable, "applied_kind", TextType, cancellationToken);
        await EnsureColumnAsync(connection, playlistWatchTargetSyncStateTable, "applied_membership_hash", TextType, cancellationToken);
        await EnsureColumnAsync(connection, playlistWatchTargetSyncStateTable, "applied_source_playlist_id", TextType, cancellationToken);
        await ApplyWatchlistReliabilityRepairAsync(connection, cancellationToken);
        await RepairPlaylistCandidateAndTargetSyncRuntimeAsync(connection, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS boomplay_deezer_track_mapping (
    boomplay_track_id TEXT NOT NULL PRIMARY KEY,
    deezer_track_id TEXT,
    isrc TEXT,
    title TEXT NOT NULL DEFAULT '',
    artist TEXT NOT NULL DEFAULT '',
    album TEXT NOT NULL DEFAULT '',
    cover_url TEXT,
    duration_ms INTEGER,
    source_fingerprint TEXT NOT NULL,
    matcher_version TEXT NOT NULL,
    status TEXT NOT NULL,
    last_error TEXT,
    next_retry_utc TEXT,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);", cancellationToken);
        await EnsureIndexAsync(connection, "idx_boomplay_deezer_track_mapping_deezer", BoomplayDeezerTrackMappingTable, "deezer_track_id", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_boomplay_deezer_track_mapping_retry", BoomplayDeezerTrackMappingTable, "status, next_retry_utc", unique: false, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS boomplay_slug_mapping (
    content_type TEXT NOT NULL,
    boomplay_slug TEXT NOT NULL,
    numeric_id TEXT NOT NULL,
    source_url TEXT,
    created_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (content_type, boomplay_slug)
);", cancellationToken);
        await EnsureIndexAsync(connection, "idx_boomplay_slug_mapping_numeric", BoomplaySlugMappingTable, "numeric_id", unique: false, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS recommendation_rejection (
    library_id BIGINT NOT NULL,
    folder_id BIGINT,
    station_id TEXT NOT NULL,
    track_source_id TEXT NOT NULL,
    isrc TEXT,
    title TEXT,
    artist TEXT,
    rejected_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (station_id, track_source_id)
);", cancellationToken);
        await EnsureIndexAsync(connection, "idx_recommendation_rejection_library", RecommendationRejectionTable, "library_id, folder_id, station_id", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_recommendation_rejection_rejected", RecommendationRejectionTable, "rejected_at_utc", unique: false, cancellationToken);
        await BackfillColumnFromLegacyAsync(connection, PlaylistWatchlistTable, SourceIdColumn, ExternalIdColumn, cancellationToken);
        await BackfillColumnFromLegacyAsync(connection, PlaylistWatchPreferencesTable, SourceIdColumn, ExternalIdColumn, cancellationToken);
        await BackfillColumnFromLegacyAsync(connection, PlaylistWatchStateTable, SourceIdColumn, ExternalIdColumn, cancellationToken);
        await BackfillColumnFromLegacyAsync(connection, PlaylistWatchTrackTable, SourceIdColumn, ExternalIdColumn, cancellationToken);
        await BackfillColumnFromLegacyAsync(connection, PlaylistWatchIgnoreTable, SourceIdColumn, ExternalIdColumn, cancellationToken);
        await BackfillColumnFromLegacyAsync(connection, WatchlistHistoryTable, SourceIdColumn, ExternalIdColumn, cancellationToken);
        await BackfillWatchlistHistoryItemKeysAsync(connection, cancellationToken);
        await NormalizeWatchlistKeysAsync(connection, cancellationToken);
        await EnsureTableAsync(connection, @"
UPDATE artist_watchlist SET destination_folder_override=1 WHERE destination_folder_override IS NULL AND destination_folder_id IS NOT NULL;
UPDATE artist_watchlist SET atmos_destination_folder_override=1 WHERE atmos_destination_folder_override IS NULL AND atmos_destination_folder_id IS NOT NULL;", cancellationToken);
        await RepairDuplicateArtistWatchRowsAsync(connection, cancellationToken);
        await DropIndexIfExistsAsync(connection, "idx_artist_watchlist_spotify_id", cancellationToken);
        await DropIndexIfExistsAsync(connection, "idx_artist_watchlist_deezer_id", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE UNIQUE INDEX IF NOT EXISTS idx_artist_watchlist_spotify_id
ON artist_watchlist(lower(trim(spotify_id))) WHERE spotify_id IS NOT NULL AND trim(spotify_id) <> '';
CREATE UNIQUE INDEX IF NOT EXISTS idx_artist_watchlist_deezer_id
ON artist_watchlist(lower(trim(deezer_id))) WHERE deezer_id IS NOT NULL AND trim(deezer_id) <> '';", cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watchlist_created", PlaylistWatchlistTable, CreatedAtColumn, unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watchlist_priority", PlaylistWatchlistTable, "sync_priority, created_at", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watch_preferences_updated", PlaylistWatchPreferencesTable, UpdatedAtColumn, unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watch_state_updated", PlaylistWatchStateTable, UpdatedAtColumn, unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watch_track_source_status", PlaylistWatchTrackTable, "source, source_id, status", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watch_track_unavailable_retry", PlaylistWatchTrackTable, "source, source_id, status, unavailable_next_retry_utc", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_playlist_watch_download_claim_queue", PlaylistWatchDownloadClaimTable, "queue_uuid, status", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_watchlist_source_circuit_open", WatchlistSourceCircuitStateTable, "watch_type, is_open, open_until_utc", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_watchlist_history_source_created", WatchlistHistoryTable, "source, created_at", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_watchlist_history_item_created", WatchlistHistoryTable, "item_key, created_at", unique: false, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS download_blocklist (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    field TEXT NOT NULL,
    value TEXT NOT NULL,
    normalized_value TEXT NOT NULL,
    is_enabled INTEGER NOT NULL DEFAULT 1,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (field, normalized_value)
);", cancellationToken);
        await EnsureIndexAsync(connection, "idx_download_blocklist_field", DownloadBlocklistTable, "field, is_enabled", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_download_blocklist_normalized", DownloadBlocklistTable, "normalized_value, is_enabled", unique: false, cancellationToken);

        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS manual_unavailable_track (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    queue_uuid TEXT NOT NULL UNIQUE,
    title TEXT NOT NULL,
    artist TEXT NOT NULL,
    album TEXT,
    album_artist TEXT,
    cover_url TEXT,
    duration_ms INTEGER,
    track_number INTEGER,
    track_total INTEGER,
    disc_number INTEGER,
    disc_total INTEGER,
    release_date TEXT,
    explicit INTEGER,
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
    next_retry_at_utc TEXT NOT NULL,
    settings_fingerprint TEXT,
    added_at_utc TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL
);", cancellationToken);
        await EnsureColumnAsync(connection, ManualUnavailableTrackTable, "next_retry_at_utc", TextType, cancellationToken);
        await EnsureColumnAsync(connection, ManualUnavailableTrackTable, "settings_fingerprint", TextType, cancellationToken);
        await BackfillManualUnavailableRetryDeadlinesAsync(connection, cancellationToken);
        await EnsureColumnsAsync(
            connection,
            ManualUnavailableTrackTable,
            cancellationToken,
            ("cover_url", TextType),
            ("duration_ms", IntegerType),
            ("track_number", IntegerType),
            ("track_total", IntegerType),
            ("disc_number", IntegerType),
            ("disc_total", IntegerType),
            ("release_date", TextType),
            ("explicit", IntegerType));
        await BackfillManualUnavailableMetadataAsync(connection, cancellationToken);
        await EnsureIndexAsync(connection, "idx_manual_unavailable_track_added", ManualUnavailableTrackTable, "added_at_utc DESC", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_manual_unavailable_track_destination", ManualUnavailableTrackTable, DestinationFolderIdColumn, unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_manual_unavailable_track_retry", ManualUnavailableTrackTable, "next_retry_at_utc", unique: false, cancellationToken);

        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS track_shazam_cache (
    track_id BIGINT PRIMARY KEY REFERENCES track(id) ON DELETE CASCADE,
    shazam_track_id TEXT,
    title TEXT,
    artist TEXT,
    isrc TEXT,
    status TEXT NOT NULL DEFAULT 'pending',
    related_tracks_json TEXT,
    scanned_at_utc TEXT,
    error TEXT,
    file_path TEXT,
    file_size INTEGER,
    file_modified_utc TEXT,
    spotify_id TEXT,
    apple_id TEXT,
    deezer_id TEXT,
    album TEXT,
    release_date TEXT,
    explicit INTEGER,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);", cancellationToken);
        await EnsureColumnsAsync(
            connection,
            TrackShazamCacheTable,
            cancellationToken,
            ("file_path", TextType),
            ("file_size", BigIntType),
            ("file_modified_utc", TextType),
            ("spotify_id", TextType),
            ("apple_id", TextType),
            ("deezer_id", TextType),
            ("album", TextType),
            ("release_date", TextType),
            ("explicit", IntegerType));
        await EnsureIndexAsync(connection, "idx_track_shazam_cache_status", TrackShazamCacheTable, "status", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_track_shazam_cache_scanned", TrackShazamCacheTable, "scanned_at_utc", unique: false, cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS local_duplicate_resolution_event (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    winner_track_id INTEGER NOT NULL,
    duplicate_track_id INTEGER NOT NULL,
    source_path TEXT NOT NULL,
    destination_path TEXT,
    status TEXT NOT NULL,
    error TEXT,
    created_at_utc TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL
);", cancellationToken);
        await EnsureIndexAsync(
            connection,
            "idx_local_duplicate_resolution_event_duplicate",
            "local_duplicate_resolution_event",
            "duplicate_track_id, created_at_utc DESC",
            unique: false,
            cancellationToken);
        await MigrateLibrarySettingsSchemaAsync(connection, cancellationToken);

        await MigrateSourceMappingTablesAsync(connection, cancellationToken);

        await EnsureColumnsAsync(
            connection,
            TrackAnalysisTable,
            cancellationToken,
            ("analysis_mode", TextType),
            ("analysis_version", TextType),
            ("mood_tags", TextType),
            ("mood_happy", RealType),
            ("mood_sad", RealType),
            ("mood_relaxed", RealType),
            ("mood_aggressive", RealType),
            ("mood_party", RealType),
            ("mood_acoustic", RealType),
            ("mood_electronic", RealType),
            ("valence", RealType),
            ("arousal", RealType),
            ("beats_count", IntegerType),
            ("key", TextType),
            ("key_scale", TextType),
            ("key_strength", RealType),
            ("loudness", RealType),
            ("dynamic_range", RealType),
            ("danceability", RealType),
            ("instrumentalness", RealType),
            ("acousticness", RealType),
            ("speechiness", RealType),
            ("danceability_ml", RealType),
            ("essentia_genres", TextType),
            ("lastfm_tags", TextType),
            // Vibe analysis - new Essentia model fields
            ("approachability", RealType),
            ("engagement", RealType),
            ("voice_instrumental", RealType),
            ("tonal_atonal", RealType),
            ("valence_ml", RealType),
            ("arousal_ml", RealType),
            ("dynamic_complexity", RealType),
            ("loudness_ml", RealType));

        // Sonic Analysis embeddings. Created here as well as in library.sql so an
        // existing installation gains the table on upgrade without needing the
        // schema file to be re-run.
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS track_sonic_embedding (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    library_id BIGINT REFERENCES library(id) ON DELETE SET NULL,
    model_id TEXT NOT NULL,
    model_version TEXT NOT NULL,
    embedding_version TEXT NOT NULL,
    dimensions INTEGER NOT NULL,
    pooling_method TEXT NOT NULL,
    normalization_method TEXT NOT NULL,
    distance_metric TEXT NOT NULL,
    vector_blob BLOB NOT NULL,
    source_file_size INTEGER,
    source_file_mtime_utc TEXT,
    analyzed_at_utc TEXT NOT NULL,
    PRIMARY KEY (track_id, model_id, model_version, embedding_version)
);", cancellationToken);
        await EnsureIndexAsync(
            connection,
            "idx_track_sonic_embedding_library",
            "track_sonic_embedding",
            "library_id, model_id, model_version, embedding_version",
            unique: false,
            cancellationToken);
        await EnsureIndexAsync(
            connection,
            "idx_track_sonic_embedding_analyzed",
            "track_sonic_embedding",
            "analyzed_at_utc DESC",
            unique: false,
            cancellationToken);

        // Meloday DJ provenance. Created here as well as in library.sql, for the same
        // upgrade reason as the table above.
        //
        // A DJ is a personality applied inside Meloday's existing generation, not a
        // thing with its own schedule. It therefore has no definition, schedule or
        // run-state table: it inherits Meloday's scheduler, Meloday's once-per-day guard
        // and Meloday's mix identity, and this table records only what those do not
        // already hold - who filled the playlist, on what evidence, and why each track
        // was chosen.
        //
        // Both configured_dj and resolved_dj are stored. Recording only the resolved one
        // would make a deliberate choice indistinguishable from a roll, which is the one
        // thing worth being able to check later.
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS meloday_generation (
    meloday_generation_id INTEGER PRIMARY KEY AUTOINCREMENT,
    mix_cache_id BIGINT REFERENCES mix_cache(id) ON DELETE CASCADE,
    mix_id TEXT NOT NULL,
    library_id BIGINT REFERENCES library(id) ON DELETE SET NULL,
    slot_id TEXT NOT NULL,
    weekday_id TEXT NOT NULL,
    mode TEXT NOT NULL,
    configured_dj TEXT NOT NULL,
    resolved_dj TEXT NOT NULL,
    was_random INTEGER NOT NULL DEFAULT 0,
    occurrence_key TEXT NOT NULL,
    -- 'daypart' or 'all-day-fallback'. Meloday silently falls back when a slot has no
    -- eligible history of its own, and a playlist built that way is not evidence of the
    -- time of day it is named for.
    context_source TEXT NOT NULL,
    sonic_model_version TEXT,
    sonic_coverage_percent REAL,
    seed_summary TEXT,
    track_count INTEGER NOT NULL DEFAULT 0,
    diagnostics_json TEXT,
    started_at_utc TEXT,
    completed_at_utc TEXT NOT NULL,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (mix_id, library_id)
);", cancellationToken);
        await EnsureIndexAsync(connection, "idx_meloday_generation_library", "meloday_generation", "library_id, completed_at_utc DESC", unique: false, cancellationToken);
        await EnsureIndexAsync(connection, "idx_meloday_generation_occurrence", "meloday_generation", "occurrence_key", unique: false, cancellationToken);

        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS meloday_generation_item (
    meloday_generation_id BIGINT NOT NULL REFERENCES meloday_generation(meloday_generation_id) ON DELETE CASCADE,
    position INTEGER NOT NULL,
    track_id BIGINT REFERENCES track(id) ON DELETE SET NULL,
    similarity REAL,
    reason TEXT,
    related_seed_id BIGINT,
    PRIMARY KEY (meloday_generation_id, position)
);", cancellationToken);
        await EnsureIndexAsync(connection, "idx_meloday_generation_item_track", "meloday_generation_item", "track_id", unique: false, cancellationToken);

        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS personal_genre_autotag (
    job_id TEXT NOT NULL,
    file_path TEXT NOT NULL,
    evidence_json TEXT NOT NULL,
    track_id BIGINT NULL,
    resolution_json TEXT NULL,
    write_status TEXT NOT NULL DEFAULT 'pending',
    resolved_at_utc TEXT NULL,
    PRIMARY KEY (job_id, file_path)
);
CREATE TABLE IF NOT EXISTS personal_genre_settings (
    id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
    enabled INTEGER NOT NULL DEFAULT 1,
    max_genres INTEGER NOT NULL DEFAULT 3,
    preserve_provider_fallback INTEGER NOT NULL DEFAULT 1,
    include_parent_genres INTEGER NOT NULL DEFAULT 0,
    normalize_genre_tags INTEGER NOT NULL DEFAULT 0,
    genre_tag_alias_rules_json TEXT NOT NULL DEFAULT '[]',
    -- Nullable on purpose: NULL means never configured, which is different from
    -- an empty list meaning the user wants nothing blocked.
    genre_tag_block_list_json TEXT NULL,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);
INSERT OR IGNORE INTO personal_genre_settings (id) VALUES (1);

-- Records the one-time move of genre normalization out of the general application
-- settings. Without it a later change made in Genre Intelligence would be reverted
-- on every startup by a fresh import of the old values.
CREATE TABLE IF NOT EXISTS personal_genre_migration (
    name TEXT NOT NULL PRIMARY KEY,
    applied_at_utc TEXT NOT NULL,
    detail TEXT
);

-- File-source architecture. The audio file is the only semantic input, so a
-- snapshot records observed values, the field each was read from, and the
-- workflow stage it was taken at. A stage is part of the primary key because
-- the pre- and post-AutoTag states of one file are different facts.
CREATE TABLE IF NOT EXISTS personal_genre_snapshot (
    job_id TEXT NOT NULL,
    file_path TEXT NOT NULL,
    stage TEXT NOT NULL,
    snapshot_json TEXT NOT NULL,
    track_id BIGINT NULL,
    read_at_utc TEXT NOT NULL,
    PRIMARY KEY (job_id, file_path, stage)
);

CREATE TABLE IF NOT EXISTS personal_genre_taxon (
    id TEXT NOT NULL PRIMARY KEY,
    name TEXT NOT NULL,
    kind TEXT NOT NULL,
    parent_ids_json TEXT NOT NULL DEFAULT '[]',
    context_only INTEGER NOT NULL DEFAULT 0,
    aliases_json TEXT NOT NULL DEFAULT '[]',
    created_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);
CREATE INDEX IF NOT EXISTS idx_personal_genre_taxon_kind_name
    ON personal_genre_taxon (kind, name COLLATE NOCASE);

CREATE TABLE IF NOT EXISTS personal_genre_mapping (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    match_value TEXT NOT NULL,
    target_taxon_id TEXT NOT NULL,
    source TEXT,
    priority INTEGER NOT NULL DEFAULT 100,
    enabled INTEGER NOT NULL DEFAULT 1,
    action TEXT NOT NULL DEFAULT 'map',
    created_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);
-- input_field scopes a mapping or rule to one file field. It replaces the
-- provider `source` column, which cannot apply once the file is the input.
-- The indexes over it are created after the column is added, because a table
-- created here from an older definition does not have it yet.

CREATE TABLE IF NOT EXISTS personal_genre_rule (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    match_value TEXT NOT NULL,
    target_taxon_id TEXT NOT NULL,
    source TEXT,
    priority INTEGER NOT NULL DEFAULT 1000,
    enabled INTEGER NOT NULL DEFAULT 1,
    created_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS personal_genre_lock (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    taxon_id TEXT NOT NULL,
    enabled INTEGER NOT NULL DEFAULT 1,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (track_id, taxon_id)
);

CREATE TABLE IF NOT EXISTS personal_genre_scope_lock (
    scope_type TEXT NOT NULL,
    scope_id BIGINT NOT NULL,
    taxon_id TEXT NOT NULL,
    enabled INTEGER NOT NULL DEFAULT 1,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (scope_type, scope_id, taxon_id)
);
CREATE INDEX IF NOT EXISTS idx_personal_genre_scope_lock_scope
    ON personal_genre_scope_lock (scope_type, scope_id, enabled);

CREATE TABLE IF NOT EXISTS personal_genre_track (
    track_id BIGINT NOT NULL PRIMARY KEY REFERENCES track(id) ON DELETE CASCADE,
    primary_genre TEXT,
    genres_json TEXT NOT NULL DEFAULT '[]',
    styles_json TEXT NOT NULL DEFAULT '[]',
    substyles_json TEXT NOT NULL DEFAULT '[]',
    contexts_json TEXT NOT NULL DEFAULT '[]',
    scenes_json TEXT NOT NULL DEFAULT '[]',
    languages_json TEXT NOT NULL DEFAULT '[]',
    preserved_json TEXT NOT NULL DEFAULT '[]',
    classifications_json TEXT NOT NULL DEFAULT '[]',
    decisions_json TEXT NOT NULL DEFAULT '[]',
    applied_rule_ids_json TEXT NOT NULL DEFAULT '[]',
    observations_json TEXT NOT NULL DEFAULT '[]',
    pre_autotag_json TEXT NULL,
    post_autotag_json TEXT NULL,
    resolver_version TEXT NOT NULL,
    resolved_at_utc TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_personal_genre_track_primary
    ON personal_genre_track (primary_genre);

CREATE TABLE IF NOT EXISTS personal_genre_resolution_history (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    primary_genre TEXT,
    genres_json TEXT NOT NULL DEFAULT '[]',
    styles_json TEXT NOT NULL DEFAULT '[]',
    substyles_json TEXT NOT NULL DEFAULT '[]',
    contexts_json TEXT NOT NULL DEFAULT '[]',
    scenes_json TEXT NOT NULL DEFAULT '[]',
    languages_json TEXT NOT NULL DEFAULT '[]',
    preserved_json TEXT NOT NULL DEFAULT '[]',
    classifications_json TEXT NOT NULL DEFAULT '[]',
    decisions_json TEXT NOT NULL DEFAULT '[]',
    applied_rule_ids_json TEXT NOT NULL DEFAULT '[]',
    resolver_version TEXT NOT NULL,
    resolved_at_utc TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_personal_genre_resolution_history_track
    ON personal_genre_resolution_history (track_id, id DESC);

-- One row per value read out of the file, in the order it appeared.
CREATE TABLE IF NOT EXISTS personal_genre_observation_history (
    resolution_id BIGINT NOT NULL REFERENCES personal_genre_resolution_history(id) ON DELETE CASCADE,
    sequence INTEGER NOT NULL,
    raw_value TEXT NOT NULL,
    input_field TEXT NOT NULL,
    origin TEXT NOT NULL DEFAULT 'post_platform',
    PRIMARY KEY (resolution_id, sequence)
);

-- origin_fields_json records which file fields a classification was seen in,
-- which is what makes a field correction auditable. confidence/sources_json/
-- evidence_state are provider-era columns: they are left in place so existing
-- history is not destroyed, and nothing writes them any more. An install that
-- still has them NOT NULL is relaxed below; this statement does not add them.
CREATE TABLE IF NOT EXISTS personal_genre_classification_history (
    resolution_id BIGINT NOT NULL REFERENCES personal_genre_resolution_history(id) ON DELETE CASCADE,
    taxon_id TEXT NOT NULL,
    name TEXT NOT NULL,
    kind TEXT NOT NULL,
    origin_fields_json TEXT NOT NULL DEFAULT '[]',
    user_locked INTEGER NOT NULL DEFAULT 0,
    status TEXT NOT NULL DEFAULT 'suggested',
    PRIMARY KEY (resolution_id, taxon_id)
);
", cancellationToken);
        await EnsureColumnAsync(
            connection,
            "personal_genre_mapping",
            "action",
            "TEXT NOT NULL DEFAULT 'map'",
            cancellationToken);
        await EnsureColumnAsync(
            connection,
            "personal_genre_track",
            "classifications_json",
            "TEXT NOT NULL DEFAULT '[]'",
            cancellationToken);
        await EnsureColumnAsync(
            connection,
            "personal_genre_track",
            "decisions_json",
            "TEXT NOT NULL DEFAULT '[]'",
            cancellationToken);
        await EnsureColumnAsync(
            connection,
            "personal_genre_track",
            "scenes_json",
            "TEXT NOT NULL DEFAULT '[]'",
            cancellationToken);
        await EnsureColumnAsync(
            connection,
            "personal_genre_track",
            "languages_json",
            "TEXT NOT NULL DEFAULT '[]'",
            cancellationToken);
        await EnsureColumnAsync(
            connection,
            "personal_genre_resolution_history",
            "scenes_json",
            "TEXT NOT NULL DEFAULT '[]'",
            cancellationToken);
        await EnsureColumnAsync(
            connection,
            "personal_genre_resolution_history",
            "languages_json",
            "TEXT NOT NULL DEFAULT '[]'",
            cancellationToken);

        // File-source schema. Add-only and idempotent, so an existing install
        // upgrades in place and keeps the resolution history it already has.
        await EnsureColumnAsync(connection, "personal_genre_mapping", "input_field", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "personal_genre_rule", "input_field", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "personal_genre_settings", "preserve_unmapped_tags", "INTEGER NOT NULL DEFAULT 1", cancellationToken);
        await EnsureColumnAsync(connection, "personal_genre_track", "preserved_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await EnsureColumnAsync(connection, "personal_genre_track", "observations_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await EnsureColumnAsync(connection, "personal_genre_track", "pre_autotag_json", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "personal_genre_track", "post_autotag_json", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "personal_genre_resolution_history", "preserved_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await EnsureColumnAsync(connection, "personal_genre_classification_history", "origin_fields_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        // confidence/sources_json/evidence_state are left in place, but a provider-era
        // NOT NULL flag rejects the insert that no longer writes them. Relax the flag.
        // Do not fill confidence with a placeholder.
        await SqliteSchemaUtils.RelaxObsoleteClassificationHistoryConstraintsAsync(connection, cancellationToken);
        await EnsureColumnAsync(connection, "personal_genre_observation_history", "origin", "TEXT NOT NULL DEFAULT 'post_platform'", cancellationToken);

        // Genre normalization moved here from the general application settings.
        await EnsureColumnAsync(connection, "personal_genre_settings", "normalize_genre_tags", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, "personal_genre_settings", "genre_tag_alias_rules_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        // Added with no default on purpose, so an existing row reads as NULL: the
        // "never configured" state the migration distinguishes from a list the user
        // deliberately emptied. Do not add a data-fixing UPDATE here — this runs on
        // every startup, and one would undo an emptied list on each restart.
        await EnsureColumnAsync(connection, "personal_genre_settings", "genre_tag_block_list_json", "TEXT", cancellationToken);

        // preserve_unmapped_tags arrives with DEFAULT 1, so an explicit "off" and
        // a never-set row are indistinguishable. Carry the legacy flag across only
        // while the new column still holds its default; afterwards the new column
        // is authoritative and must be free to be turned off.
        await EnsureTableAsync(connection, @"
UPDATE personal_genre_settings
SET preserve_unmapped_tags = preserve_provider_fallback
WHERE preserve_unmapped_tags = 1 AND preserve_provider_fallback = 0;",
            cancellationToken);

        // Created only now, because they reference input_field.
        await EnsureTableAsync(connection, @"
CREATE INDEX IF NOT EXISTS idx_personal_genre_mapping_match
    ON personal_genre_mapping (match_value, input_field, enabled, priority DESC);
CREATE INDEX IF NOT EXISTS idx_personal_genre_rule_match
    ON personal_genre_rule (match_value, input_field, enabled, priority DESC);",
            cancellationToken);

        // An in-flight run from the provider era keeps its evidence readable as a
        // legacy snapshot rather than losing a checkpoint a resume may still need.
        await EnsureTableAsync(connection, @"
INSERT OR IGNORE INTO personal_genre_snapshot (job_id, file_path, stage, snapshot_json, track_id, read_at_utc)
SELECT job_id, file_path, 'legacy', evidence_json, track_id, COALESCE(resolved_at_utc, CURRENT_TIMESTAMP)
FROM personal_genre_autotag
WHERE evidence_json IS NOT NULL AND evidence_json <> '[]';",
            cancellationToken);

        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS track_plex_metadata (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    plex_rating_key TEXT,
    user_rating INTEGER,
    genres_json TEXT,
    moods_json TEXT,
    updated_at_utc TEXT,
    PRIMARY KEY (track_id)
);", cancellationToken);

        await EnsureTrackValueTableAsync(connection, "track_genre", cancellationToken);
        await EnsureTrackValueTableAsync(connection, "track_style", cancellationToken);
        await EnsureTrackValueTableAsync(connection, "track_mood", cancellationToken);
        await EnsureTrackValueTableAsync(connection, "track_remixer", cancellationToken);

        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS track_other_tag (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    tag_key TEXT NOT NULL,
    tag_value TEXT NOT NULL,
    PRIMARY KEY (track_id, tag_key, tag_value)
);", cancellationToken);

        await EnsurePlaylistWatchTargetSyncViewsAsync(connection, cancellationToken);
    }

    private static async Task RepairDuplicateArtistWatchRowsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = @"
BEGIN IMMEDIATE;
DROP INDEX IF EXISTS idx_artist_watchlist_spotify_id;
DROP INDEX IF EXISTS idx_artist_watchlist_deezer_id;
DROP TABLE IF EXISTS temp.artist_watch_canonical_map;
CREATE TEMP TABLE artist_watch_canonical_map(old_id INTEGER PRIMARY KEY, canonical_id INTEGER NOT NULL);
INSERT INTO artist_watch_canonical_map(old_id, canonical_id)
SELECT w.artist_id,
       COALESCE(
         (SELECT w2.artist_id FROM artist_watchlist w2 JOIN artist a ON a.id=w2.artist_id
           WHERE (w.spotify_id IS NOT NULL AND trim(w.spotify_id)<>'' AND lower(trim(w2.spotify_id))=lower(trim(w.spotify_id)))
              OR (w.deezer_id IS NOT NULL AND trim(w.deezer_id)<>'' AND lower(trim(w2.deezer_id))=lower(trim(w.deezer_id)))
          ORDER BY EXISTS(SELECT 1 FROM artist_source mapped WHERE mapped.artist_id=w2.artist_id) DESC,
                   datetime(w2.created_at) ASC, w2.artist_id ASC LIMIT 1),
         (SELECT w2.artist_id FROM artist_watchlist w2
           WHERE (w.spotify_id IS NOT NULL AND trim(w.spotify_id)<>'' AND lower(trim(w2.spotify_id))=lower(trim(w.spotify_id)))
              OR (w.deezer_id IS NOT NULL AND trim(w.deezer_id)<>'' AND lower(trim(w2.deezer_id))=lower(trim(w.deezer_id)))
          ORDER BY datetime(w2.created_at) ASC, w2.artist_id ASC LIMIT 1)
       )
FROM artist_watchlist w
WHERE EXISTS (SELECT 1 FROM artist_watchlist other
 WHERE other.artist_id<>w.artist_id AND (
   (w.spotify_id IS NOT NULL AND trim(w.spotify_id)<>'' AND lower(trim(other.spotify_id))=lower(trim(w.spotify_id))) OR
   (w.deezer_id IS NOT NULL AND trim(w.deezer_id)<>'' AND lower(trim(other.deezer_id))=lower(trim(w.deezer_id)))));
DELETE FROM artist_watch_canonical_map WHERE old_id=canonical_id;

UPDATE artist_watchlist AS target SET
 destination_folder_id=COALESCE(target.destination_folder_id,(SELECT source.destination_folder_id FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.destination_folder_id IS NOT NULL LIMIT 1)),
 destination_folder_override=COALESCE(target.destination_folder_override,(SELECT source.destination_folder_override FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.destination_folder_override IS NOT NULL LIMIT 1)),
 album_groups_json=COALESCE(target.album_groups_json,(SELECT source.album_groups_json FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.album_groups_json IS NOT NULL LIMIT 1)),
 top_songs_enabled=COALESCE(target.top_songs_enabled,(SELECT source.top_songs_enabled FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.top_songs_enabled IS NOT NULL LIMIT 1)),
 latest_releases_only=COALESCE(target.latest_releases_only,(SELECT source.latest_releases_only FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.latest_releases_only IS NOT NULL LIMIT 1)),
 preferred_engine=COALESCE(target.preferred_engine,(SELECT source.preferred_engine FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.preferred_engine IS NOT NULL LIMIT 1)),
 download_engine_order_json=COALESCE(target.download_engine_order_json,(SELECT source.download_engine_order_json FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.download_engine_order_json IS NOT NULL LIMIT 1)),
 routing_rules_json=COALESCE(target.routing_rules_json,(SELECT source.routing_rules_json FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.routing_rules_json IS NOT NULL LIMIT 1)),
 atmos_destination_folder_id=COALESCE(target.atmos_destination_folder_id,(SELECT source.atmos_destination_folder_id FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.atmos_destination_folder_id IS NOT NULL LIMIT 1)),
 atmos_destination_folder_override=COALESCE(target.atmos_destination_folder_override,(SELECT source.atmos_destination_folder_override FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.atmos_destination_folder_override IS NOT NULL LIMIT 1)),
 download_variant_mode=COALESCE(target.download_variant_mode,(SELECT source.download_variant_mode FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.download_variant_mode IS NOT NULL LIMIT 1)),
 top_songs_sync_mode=COALESCE(target.top_songs_sync_mode,(SELECT source.top_songs_sync_mode FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.top_songs_sync_mode IS NOT NULL LIMIT 1)),
 download_discography_enabled=COALESCE(target.download_discography_enabled,(SELECT source.download_discography_enabled FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.download_discography_enabled IS NOT NULL LIMIT 1)),
 ignore_rules_json=COALESCE(target.ignore_rules_json,(SELECT source.ignore_rules_json FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.ignore_rules_json IS NOT NULL LIMIT 1)),
 spotify_id=COALESCE(target.spotify_id,(SELECT source.spotify_id FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.spotify_id IS NOT NULL LIMIT 1)),
 deezer_id=COALESCE(target.deezer_id,(SELECT source.deezer_id FROM artist_watch_canonical_map m JOIN artist_watchlist source ON source.artist_id=m.old_id WHERE m.canonical_id=target.artist_id AND source.deezer_id IS NOT NULL LIMIT 1))
WHERE EXISTS(SELECT 1 FROM artist_watch_canonical_map m WHERE m.canonical_id=target.artist_id);

INSERT OR IGNORE INTO artist_watch_album(artist_id,source,album_source_id,created_at)
SELECT m.canonical_id,a.source,a.album_source_id,a.created_at FROM artist_watch_album a JOIN artist_watch_canonical_map m ON m.old_id=a.artist_id;
DELETE FROM artist_watch_album WHERE artist_id IN (SELECT old_id FROM artist_watch_canonical_map);
INSERT OR REPLACE INTO artist_watch_state(artist_id,spotify_id,batch_next_offset,last_checked_utc,last_run_status,last_run_message,next_attempt_utc,consecutive_failures,current_phase,heartbeat_utc,deadline_utc,updated_at)
SELECT m.canonical_id,s.spotify_id,s.batch_next_offset,s.last_checked_utc,s.last_run_status,s.last_run_message,s.next_attempt_utc,s.consecutive_failures,s.current_phase,s.heartbeat_utc,s.deadline_utc,s.updated_at FROM artist_watch_state s JOIN artist_watch_canonical_map m ON m.old_id=s.artist_id
WHERE s.updated_at >= COALESCE((SELECT current.updated_at FROM artist_watch_state current WHERE current.artist_id=m.canonical_id),'');
DELETE FROM artist_watch_state WHERE artist_id IN (SELECT old_id FROM artist_watch_canonical_map);
UPDATE OR REPLACE playlist_watch_track SET source_id='artist:'||(SELECT canonical_id FROM artist_watch_canonical_map WHERE old_id=CAST(substr(source_id,8) AS INTEGER)) WHERE source_id LIKE 'artist:%' AND CAST(substr(source_id,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
UPDATE OR REPLACE playlist_watch_missing_track SET source_id='artist:'||(SELECT canonical_id FROM artist_watch_canonical_map WHERE old_id=CAST(substr(source_id,8) AS INTEGER)) WHERE source_id LIKE 'artist:%' AND CAST(substr(source_id,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
UPDATE OR REPLACE playlist_watch_download_claim SET source_id='artist:'||(SELECT canonical_id FROM artist_watch_canonical_map WHERE old_id=CAST(substr(source_id,8) AS INTEGER)) WHERE source_id LIKE 'artist:%' AND CAST(substr(source_id,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
UPDATE OR REPLACE playlist_watch_target_membership SET source_id='artist:'||(SELECT canonical_id FROM artist_watch_canonical_map WHERE old_id=CAST(substr(source_id,8) AS INTEGER)) WHERE source_id LIKE 'artist:%' AND CAST(substr(source_id,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
UPDATE OR REPLACE playlist_watch_artwork_state SET source_id='artist:'||(SELECT canonical_id FROM artist_watch_canonical_map WHERE old_id=CAST(substr(source_id,8) AS INTEGER)) WHERE source_id LIKE 'artist:%' AND CAST(substr(source_id,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
UPDATE OR REPLACE playlist_watch_artwork_target_state SET source_id='artist:'||(SELECT canonical_id FROM artist_watch_canonical_map WHERE old_id=CAST(substr(source_id,8) AS INTEGER)) WHERE source_id LIKE 'artist:%' AND CAST(substr(source_id,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
UPDATE OR REPLACE watchlist_sync_job SET playlist_id='artist:'||(SELECT canonical_id FROM artist_watch_canonical_map WHERE old_id=CAST(substr(playlist_id,8) AS INTEGER)) WHERE playlist_id LIKE 'artist:%' AND CAST(substr(playlist_id,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
UPDATE OR REPLACE watchlist_reconciliation_request SET identifier='artist:'||(SELECT canonical_id FROM artist_watch_canonical_map WHERE old_id=CAST(substr(identifier,8) AS INTEGER)) WHERE identifier LIKE 'artist:%' AND CAST(substr(identifier,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
DELETE FROM playlist_watch_track WHERE source_id LIKE 'artist:%' AND CAST(substr(source_id,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
DELETE FROM playlist_watch_missing_track WHERE source_id LIKE 'artist:%' AND CAST(substr(source_id,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
DELETE FROM playlist_watch_download_claim WHERE source_id LIKE 'artist:%' AND CAST(substr(source_id,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
DELETE FROM playlist_watch_target_membership WHERE source_id LIKE 'artist:%' AND CAST(substr(source_id,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
DELETE FROM playlist_watch_artwork_state WHERE source_id LIKE 'artist:%' AND CAST(substr(source_id,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
DELETE FROM playlist_watch_artwork_target_state WHERE source_id LIKE 'artist:%' AND CAST(substr(source_id,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
DELETE FROM watchlist_sync_job WHERE playlist_id LIKE 'artist:%' AND CAST(substr(playlist_id,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
DELETE FROM watchlist_reconciliation_request WHERE identifier LIKE 'artist:%' AND CAST(substr(identifier,8) AS INTEGER) IN (SELECT old_id FROM artist_watch_canonical_map);
DELETE FROM artist_watchlist WHERE artist_id IN (SELECT old_id FROM artist_watch_canonical_map);
DROP TABLE temp.artist_watch_canonical_map;
CREATE UNIQUE INDEX IF NOT EXISTS idx_artist_watchlist_spotify_id ON artist_watchlist(lower(trim(spotify_id))) WHERE spotify_id IS NOT NULL AND trim(spotify_id) <> '';
CREATE UNIQUE INDEX IF NOT EXISTS idx_artist_watchlist_deezer_id ON artist_watchlist(lower(trim(deezer_id))) WHERE deezer_id IS NOT NULL AND trim(deezer_id) <> '';
COMMIT;";
        try
        {
            await using var command = new SqliteCommand(sql, connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch
        {
            await using var rollback = new SqliteCommand("ROLLBACK;", connection);
            await rollback.ExecuteNonQueryAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task<bool> MigratePlayHistoryIdentityAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS app_schema_migration (
    migration_id TEXT NOT NULL PRIMARY KEY,
    completed_at_utc TEXT NOT NULL
);", cancellationToken);

        await using (var checkCommand = new SqliteCommand(
            "SELECT 1 FROM app_schema_migration WHERE migration_id = @migrationId LIMIT 1;",
            connection))
        {
            checkCommand.Parameters.AddWithValue("migrationId", PlayHistoryIdentityMigrationId);
            if (await checkCommand.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return false;
            }
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        const string rebuildSql = @"
DROP TABLE IF EXISTS play_history_canonical;
CREATE TABLE play_history_canonical (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    library_id BIGINT REFERENCES library(id) ON DELETE SET NULL,
    folder_id BIGINT REFERENCES folder(id) ON DELETE SET NULL,
    plex_user_id BIGINT NOT NULL REFERENCES plex_user(id) ON DELETE CASCADE,
    track_id BIGINT REFERENCES track(id) ON DELETE SET NULL,
    plex_track_key TEXT,
    plex_rating_key TEXT,
    event_key TEXT NOT NULL,
    played_at_utc TEXT NOT NULL,
    play_duration_ms INTEGER,
    source TEXT NOT NULL DEFAULT 'plex',
    metadata_json TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (plex_user_id, source, event_key)
);
INSERT OR IGNORE INTO play_history_canonical
    (id, library_id, folder_id, plex_user_id, track_id, plex_track_key, plex_rating_key, event_key,
     played_at_utc, play_duration_ms, source, metadata_json, created_at)
SELECT ph.id,
       CASE WHEN l.id IS NOT NULL THEN ph.library_id END,
       CASE WHEN f.id IS NOT NULL THEN ph.folder_id END,
       ph.plex_user_id,
       CASE WHEN t.id IS NOT NULL THEN ph.track_id END,
       ph.plex_track_key,
       ph.plex_rating_key,
       CASE
           WHEN TRIM(COALESCE(ph.plex_track_key, '')) <> ''
               THEN 'key:' || TRIM(ph.plex_track_key)
           WHEN TRIM(COALESCE(ph.plex_rating_key, '')) <> ''
               THEN 'rating:' || TRIM(ph.plex_rating_key)
           WHEN t.id IS NOT NULL
               THEN 'track:' || CAST(ph.track_id AS TEXT)
       END || '|' || ph.played_at_utc,
       ph.played_at_utc,
       ph.play_duration_ms,
       LOWER(TRIM(COALESCE(NULLIF(ph.source, ''), 'plex'))),
       ph.metadata_json,
       ph.created_at
FROM play_history ph
JOIN plex_user pu ON pu.id = ph.plex_user_id
LEFT JOIN library l ON l.id = ph.library_id
LEFT JOIN folder f ON f.id = ph.folder_id
LEFT JOIN track t ON t.id = ph.track_id
WHERE ph.played_at_utc IS NOT NULL
  AND (
      TRIM(COALESCE(ph.plex_track_key, '')) <> ''
      OR TRIM(COALESCE(ph.plex_rating_key, '')) <> ''
      OR t.id IS NOT NULL
  )
ORDER BY CASE WHEN t.id IS NULL THEN 1 ELSE 0 END, ph.id;
DROP TABLE play_history;
ALTER TABLE play_history_canonical RENAME TO play_history;";
        await using (var rebuildCommand = new SqliteCommand(rebuildSql, connection, transaction))
        {
            rebuildCommand.CommandTimeout = 0;
            await rebuildCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task MarkMigrationCompletedAsync(
        SqliteConnection connection,
        string migrationId,
        CancellationToken cancellationToken)
    {
        await using var markerCommand = new SqliteCommand(@"
INSERT INTO app_schema_migration (migration_id, completed_at_utc)
VALUES (@migrationId, @completedAtUtc)
ON CONFLICT(migration_id) DO UPDATE SET completed_at_utc = excluded.completed_at_utc;", connection);
        markerCommand.Parameters.AddWithValue("migrationId", migrationId);
        markerCommand.Parameters.AddWithValue("completedAtUtc", DateTimeOffset.UtcNow.ToString("O"));
        await markerCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task DropIndexIfExistsAsync(
        SqliteConnection connection,
        string indexName,
        CancellationToken cancellationToken)
    {
        await using var command = new SqliteCommand(SqliteSchemaUtils.BuildDropIndexSql(indexName), connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task VacuumAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqliteCommand("VACUUM;", connection)
        {
            CommandTimeout = 0
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task CheckpointWalAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = new SqliteCommand("PRAGMA wal_checkpoint(TRUNCATE);", connection)
        {
            CommandTimeout = 0
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MigrateTrackSourceMembershipAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        // Unlike artist/album identities, a recording can occur on several local editions.
        // Inspect native indexes, including old autoindexes; do not reset existing mappings.
        const string uniqueRecordingIndex = @"
SELECT COUNT(*) FROM pragma_index_list('track_source') AS indexes
WHERE indexes.[unique] = 1 AND indexes.origin <> 'pk'
 AND (SELECT group_concat(name, ',') FROM pragma_index_info(indexes.name)) = 'source,source_id';";
        await using var check = new SqliteCommand(uniqueRecordingIndex, connection);
        if (Convert.ToInt64(await check.ExecuteScalarAsync(cancellationToken)) > 0)
        {
            await RebuildTableIdentityAsync(connection,
                @"CREATE TABLE track_source_membership (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    source TEXT NOT NULL, source_id TEXT NOT NULL, url TEXT, data TEXT,
    PRIMARY KEY (track_id, source));",
                "INSERT INTO track_source_membership (track_id,source,source_id,url,data) SELECT track_id,source,source_id,url,data FROM track_source;",
                "DROP TABLE track_source;", "ALTER TABLE track_source_membership RENAME TO track_source;",
                "CREATE INDEX idx_track_source_recording ON track_source(source,source_id);",
                cancellationToken);
        }
        else
        {
            await using var index = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_track_source_recording ON track_source(source,source_id);", connection);
            await index.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task MigrateCanonicalArtistIdentitiesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        if (await TableUsesSourceIdentityKeyAsync(connection, "artist_source", cancellationToken))
        {
            await using var index = new SqliteCommand(
                "CREATE INDEX IF NOT EXISTS idx_artist_source_artist_provider ON artist_source (artist_id, source);",
                connection);
            await index.ExecuteNonQueryAsync(cancellationToken);
        }
        else if (await TableExistsAsync(connection, "artist_source", cancellationToken))
        {
            await RebuildArtistSourceIdentityAsync(connection, cancellationToken);
        }

        if (!await TableUsesBiographyIdentityKeyAsync(connection, cancellationToken)
            && await TableExistsAsync(connection, "artist_biography_cache", cancellationToken))
        {
            await RebuildArtistBiographyIdentityAsync(connection, cancellationToken);
        }
    }

    private static async Task<string> ReadCreateSqlAsync(
        SqliteConnection connection,
        string table,
        CancellationToken cancellationToken)
    {
        await using var command = new SqliteCommand(
            "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;",
            connection);
        command.Parameters.AddWithValue("$name", table);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is string sql ? sql : string.Empty;
    }

    private static async Task<bool> TableUsesSourceIdentityKeyAsync(
        SqliteConnection connection,
        string table,
        CancellationToken cancellationToken)
    {
        var sql = await ReadCreateSqlAsync(connection, table, cancellationToken);
        return sql.Contains("PRIMARY KEY (source, source_id)", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> TableUsesBiographyIdentityKeyAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var sql = await ReadCreateSqlAsync(connection, "artist_biography_cache", cancellationToken);
        return sql.Contains("PRIMARY KEY (artist_id, source, source_id)", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Column projection for an identity-table rebuild. An optional column is copied verbatim
    /// when the legacy table has it (including explicit NULLs); a domain default is used only
    /// when the column is genuinely absent from the legacy schema.
    /// </summary>
    private static string LegacyColumn(string column, string fallback, ISet<string> legacyColumns)
        => legacyColumns.Contains(column) ? column : fallback;

    private static async Task RebuildArtistSourceIdentityAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var legacy = await SqliteSchemaUtils.ReadColumnNamesAsync(connection, "artist_source", cancellationToken);
        var copySql = $@"
INSERT INTO artist_source_identity (
    artist_id, source, source_id, url, data, native_name, alias_name, is_primary, verification_state, evidence, verified_at)
SELECT artist_id,
       source,
       source_id,
       {LegacyColumn("url", "NULL", legacy)},
       {LegacyColumn("data", "NULL", legacy)},
       {LegacyColumn("native_name", "NULL", legacy)},
       {LegacyColumn("alias_name", "NULL", legacy)},
       {LegacyColumn("is_primary", "1", legacy)},
       {LegacyColumn("verification_state", "'verified'", legacy)},
       {LegacyColumn("evidence", "NULL", legacy)},
       {LegacyColumn("verified_at", "NULL", legacy)}
FROM artist_source;";

        await RebuildTableIdentityAsync(connection,
            @"CREATE TABLE artist_source_identity (
    artist_id BIGINT NOT NULL REFERENCES artist(id) ON DELETE CASCADE,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    url TEXT,
    data TEXT,
    native_name TEXT,
    alias_name TEXT,
    is_primary INTEGER NOT NULL DEFAULT 0,
    verification_state TEXT NOT NULL DEFAULT 'verified',
    evidence TEXT,
    verified_at TEXT,
    PRIMARY KEY (source, source_id)
);",
            copySql,
            "DROP TABLE artist_source;", "ALTER TABLE artist_source_identity RENAME TO artist_source;",
            "CREATE INDEX IF NOT EXISTS idx_artist_source_artist_provider ON artist_source (artist_id, source);",
            cancellationToken);
    }

    private static async Task RebuildArtistBiographyIdentityAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var legacy = await SqliteSchemaUtils.ReadColumnNamesAsync(connection, "artist_biography_cache", cancellationToken);
        // A legacy biography without its own source_id still needs one for the new key; only in
        // that case do we derive it from an existing artist_source row. When the column exists,
        // its stored value is authoritative and must never be replaced by another identity.
        var sourceId = legacy.Contains("source_id")
            ? "source_id"
            : @"COALESCE((
                SELECT source_id
                FROM artist_source
                WHERE artist_source.artist_id = artist_biography_cache.artist_id
                  AND artist_source.source = artist_biography_cache.source
                ORDER BY is_primary DESC, source_id
                LIMIT 1
            ), '')";
        var copySql = $@"
INSERT INTO artist_biography_cache_identity (
    artist_id, source, source_id, biography, language, selected, fetched_at, native_name, alias_name, diagnostic)
SELECT artist_id,
       source,
       {sourceId},
       {LegacyColumn("biography", "NULL", legacy)},
       {LegacyColumn("language", "NULL", legacy)},
       {LegacyColumn("selected", "0", legacy)},
       {LegacyColumn("fetched_at", "CURRENT_TIMESTAMP", legacy)},
       {LegacyColumn("native_name", "NULL", legacy)},
       {LegacyColumn("alias_name", "NULL", legacy)},
       {LegacyColumn("diagnostic", "NULL", legacy)}
FROM artist_biography_cache;";

        await RebuildTableIdentityAsync(connection,
            @"CREATE TABLE artist_biography_cache_identity (
    artist_id BIGINT NOT NULL REFERENCES artist(id) ON DELETE CASCADE,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL DEFAULT '',
    biography TEXT,
    language TEXT,
    selected INTEGER NOT NULL DEFAULT 0,
    fetched_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    native_name TEXT,
    alias_name TEXT,
    diagnostic TEXT,
    PRIMARY KEY (artist_id, source, source_id)
);",
            copySql,
            "DROP TABLE artist_biography_cache;", "ALTER TABLE artist_biography_cache_identity RENAME TO artist_biography_cache;",
            indexSql: null,
            cancellationToken);
    }

    private static async Task RebuildTableIdentityAsync(
        SqliteConnection connection,
        string createSql,
        string copySql,
        string dropTableSql,
        string renameTableSql,
        string? indexSql,
        CancellationToken cancellationToken)
    {
        await using var readForeignKeys = new SqliteCommand("PRAGMA foreign_keys;", connection);
        var foreignKeysWereEnabled = Convert.ToInt64(
            await readForeignKeys.ExecuteScalarAsync(cancellationToken)) != 0;
        try
        {
            if (foreignKeysWereEnabled)
            {
                await using var disableForeignKeys = new SqliteCommand("PRAGMA foreign_keys=OFF;", connection);
                await disableForeignKeys.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken))
            {
                await using (var create = new SqliteCommand(createSql, connection, transaction))
                {
                    await create.ExecuteNonQueryAsync(cancellationToken);
                }
                await using (var copy = new SqliteCommand(copySql, connection, transaction))
                {
                    await copy.ExecuteNonQueryAsync(cancellationToken);
                }
                await using (var drop = new SqliteCommand(dropTableSql, connection, transaction))
                {
                    await drop.ExecuteNonQueryAsync(cancellationToken);
                }
                await using (var rename = new SqliteCommand(renameTableSql, connection, transaction))
                {
                    await rename.ExecuteNonQueryAsync(cancellationToken);
                }
                if (indexSql is not null)
                {
                    await using var index = new SqliteCommand(indexSql, connection, transaction);
                    await index.ExecuteNonQueryAsync(cancellationToken);
                }
                await transaction.CommitAsync(cancellationToken);
            }
        }
        finally
        {
            if (foreignKeysWereEnabled)
            {
                // Cancellation must not strand this connection with referential checks disabled.
                // The transaction scope above has already disposed (and rolled back on failure).
                await using var enableForeignKeys = new SqliteCommand("PRAGMA foreign_keys=ON;", connection);
                await enableForeignKeys.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }
    }

    private static async Task EnsureTableAsync(
        SqliteConnection connection,
        string createSql,
        CancellationToken cancellationToken)
    {
        await using var command = new SqliteCommand(createSql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Shared target membership remains independent from local library existence. The presentation
    /// view reports verified local tracks as library content while retaining target progress for
    /// synchronization diagnostics. Views hold no data, so they are dropped and recreated on startup.
    /// </summary>
    private static async Task EnsurePlaylistWatchTargetSyncViewsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await EnsureTableAsync(connection, @"
UPDATE playlist_watch_missing_track
SET status='queued', updated_at=CURRENT_TIMESTAMP
WHERE lower(COALESCE(status, '')) = 'downloading';
UPDATE playlist_watch_track
SET status='completed', updated_at=strftime('%Y-%m-%d %H:%M:%f', 'now'), version = version + 1
WHERE local_track_id IS NOT NULL
  AND lower(COALESCE(identity_status, '')) <> 'review'
  AND lower(COALESCE(status, '')) <> 'completed';
DELETE FROM playlist_watch_missing_track
WHERE lower(COALESCE(status, '')) NOT IN ('missing', 'failed', 'queued')
  AND EXISTS (
    SELECT 1
    FROM playlist_watch_track track
    WHERE track.source=playlist_watch_missing_track.source
      AND track.source_id=playlist_watch_missing_track.source_id
      AND track.track_source_id=playlist_watch_missing_track.track_source_id
      AND track.local_track_id IS NOT NULL
      AND lower(COALESCE(track.identity_status, '')) <> 'review');", cancellationToken);
        await EnsureTableAsync(connection, "DROP VIEW IF EXISTS playlist_watch_track_presentation_status;", cancellationToken);
        await EnsureTableAsync(connection, "DROP VIEW IF EXISTS playlist_watch_track_sync_progress;", cancellationToken);
        await EnsureTableAsync(connection, "DROP VIEW IF EXISTS playlist_watch_configured_sync_targets;", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE VIEW playlist_watch_configured_sync_targets AS
SELECT preference.source AS source,
       preference.source_id AS source_id,
       lower(trim(configured.value)) AS target
FROM playlist_watch_preferences preference
JOIN json_each(CASE
    WHEN json_valid(preference.sync_targets_json)
         AND json_array_length(preference.sync_targets_json) > 0
        THEN preference.sync_targets_json
    ELSE json_array(preference.service)
END) configured
  ON lower(trim(configured.value)) IN ('plex', 'jellyfin', 'navidrome');", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE VIEW playlist_watch_track_sync_progress AS
SELECT track.source AS source,
       track.source_id AS source_id,
       track.track_source_id AS track_source_id,
       COALESCE(target_counts.configured_target_count, 0) AS configured_target_count,
       COALESCE(verified_counts.verified_target_count, 0) AS verified_target_count
FROM playlist_watch_track track
LEFT JOIN (
    SELECT source, source_id, COUNT(DISTINCT target) AS configured_target_count
    FROM playlist_watch_configured_sync_targets
    GROUP BY source, source_id
) target_counts
  ON target_counts.source = track.source
 AND target_counts.source_id = track.source_id
LEFT JOIN (
    SELECT membership.source AS source,
           membership.source_id AS source_id,
           membership.track_source_id AS track_source_id,
           COUNT(DISTINCT lower(membership.target_service)) AS verified_target_count
    FROM playlist_watch_target_membership membership
    JOIN playlist_watch_configured_sync_targets configured
      ON configured.source = membership.source
     AND configured.source_id = membership.source_id
     AND configured.target = lower(membership.target_service)
    WHERE lower(membership.sync_status) = 'playlist_synced'
    GROUP BY membership.source, membership.source_id, membership.track_source_id
) verified_counts
  ON verified_counts.source = track.source
 AND verified_counts.source_id = track.source_id
 AND verified_counts.track_source_id = track.track_source_id;", cancellationToken);
        await EnsureTableAsync(connection, @"
CREATE VIEW playlist_watch_track_presentation_status AS
SELECT playlist_watch_track.source AS source,
       playlist_watch_track.source_id AS source_id,
       playlist_watch_track.track_source_id AS track_source_id,
       CASE
         WHEN lower(COALESCE(identity_status, '')) = 'review' THEN 'review'
         WHEN lower(COALESCE(missing.status, '')) IN ('failed', 'missing', 'unmapped')
           THEN missing.status
         WHEN local_track_id IS NOT NULL
              AND COALESCE(progress.configured_target_count, 0) > 0
              AND COALESCE(progress.verified_target_count, 0) >= progress.configured_target_count
           THEN 'playlist_synced'
         WHEN local_track_id IS NOT NULL THEN 'library'
         WHEN lower(COALESCE(playlist_watch_track.mapping_status, '')) = 'mapping_retry' THEN 'mapping_retry'
         WHEN lower(COALESCE(playlist_watch_track.status, '')) = 'blocked' THEN 'blocked'
         WHEN lower(COALESCE(playlist_watch_track.status, '')) = 'failed' THEN 'failed'
         ELSE playlist_watch_track.status
       END AS presentation_status
FROM playlist_watch_track
LEFT JOIN playlist_watch_track_sync_progress progress
  ON progress.source = playlist_watch_track.source
 AND progress.source_id = playlist_watch_track.source_id
 AND progress.track_source_id = playlist_watch_track.track_source_id
LEFT JOIN playlist_watch_missing_membership missing_membership
  ON missing_membership.source = playlist_watch_track.source
 AND missing_membership.source_id = playlist_watch_track.source_id
 AND missing_membership.track_source_id = playlist_watch_track.track_source_id
LEFT JOIN playlist_watch_missing_track missing
  ON missing.id = missing_membership.missing_id
  OR (missing_membership.missing_id IS NULL
      AND missing.source = playlist_watch_track.source
      AND missing.source_id = playlist_watch_track.source_id
      AND missing.track_source_id = playlist_watch_track.track_source_id);", cancellationToken);
    }

    private static Task EnsureTrackValueTableAsync(
        SqliteConnection connection,
        string tableName,
        CancellationToken cancellationToken)
    {
        var createSql = $@"
CREATE TABLE IF NOT EXISTS {tableName} (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    value TEXT NOT NULL,
    PRIMARY KEY (track_id, value)
);";
        return EnsureTableAsync(connection, createSql, cancellationToken);
    }

    /// <summary>
    /// Moves the existing per-server playlist id columns into the generic link member table.
    /// Runs once, inside a transaction, and derives the link id from the source playlist so a
    /// repeated run is a no-op rather than a second link. The legacy columns are left in place:
    /// they are still read as a fallback until every writer reads the member table, so removing
    /// them now would strand a binding written between this migration and that change.
    /// </summary>
    private static async Task BackfillPlaylistSyncLinksAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using (var check = new SqliteCommand(
                         "SELECT 1 FROM app_schema_migration WHERE migration_id=@migrationId LIMIT 1;",
                         connection))
        {
            check.Parameters.AddWithValue("migrationId", PlaylistSyncLinkMigrationId);
            if (await check.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return;
            }
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        // A link per source playlist, whether or not it has any targets yet, so a member written
        // later always has a link to belong to.
        await using (var link = new SqliteCommand(@"
INSERT OR IGNORE INTO playlist_sync_link (link_id, source, source_id, direction, enabled)
SELECT source || ':' || source_id, source, source_id, 'oneway', 1
FROM playlist_watch_preferences;", connection))
        {
            link.Transaction = transaction;
            await link.ExecuteNonQueryAsync(cancellationToken);
        }

        // One member per configured target. The three legacy columns supply the bound playlist id
        // so an already-synced playlist keeps pointing at the playlist it created, instead of
        // creating a second one on the next pass.
        await using (var members = new SqliteCommand(@"
INSERT OR IGNORE INTO playlist_sync_link_member
    (link_id, target_id, target_kind, target_playlist_id, target_name, sync_mode, role, enabled, position)
SELECT p.source || ':' || p.source_id,
       j.value,
       CASE WHEN j.value IN ('plex', 'jellyfin', 'navidrome') THEN 'library' ELSE 'platform' END,
       CASE j.value
           WHEN 'plex' THEN p.plex_playlist_id
           WHEN 'jellyfin' THEN p.jellyfin_playlist_id
           WHEN 'navidrome' THEN p.navidrome_playlist_id
       END,
       p.source_id,
       CASE WHEN p.sync_mode = 'append' THEN 'append' ELSE 'mirror' END,
       'mirror',
       1,
       CAST(j.key AS INTEGER)
FROM playlist_watch_preferences AS p,
     json_each(COALESCE(p.sync_targets_json, '[]')) AS j
WHERE j.value IS NOT NULL
  AND TRIM(CAST(j.value AS TEXT)) <> '';", connection))
        {
            members.Transaction = transaction;
            await members.ExecuteNonQueryAsync(cancellationToken);
        }

        // A preference that names a target in a legacy column but not in sync_targets_json would
        // otherwise lose that binding. Recover it from the columns themselves.
        await using (var orphaned = new SqliteCommand(@"
INSERT OR IGNORE INTO playlist_sync_link_member
    (link_id, target_id, target_kind, target_playlist_id, target_name, sync_mode, role, enabled, position)
SELECT p.source || ':' || p.source_id, 'plex', 'library', p.plex_playlist_id, p.source_id,
       CASE WHEN p.sync_mode = 'append' THEN 'append' ELSE 'mirror' END, 'mirror', 1, 90
FROM playlist_watch_preferences AS p
WHERE NULLIF(TRIM(p.plex_playlist_id), '') IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM playlist_sync_link_member m
                  WHERE m.link_id = p.source || ':' || p.source_id AND m.target_id = 'plex');

INSERT OR IGNORE INTO playlist_sync_link_member
    (link_id, target_id, target_kind, target_playlist_id, target_name, sync_mode, role, enabled, position)
SELECT p.source || ':' || p.source_id, 'jellyfin', 'library', p.jellyfin_playlist_id, p.source_id,
       CASE WHEN p.sync_mode = 'append' THEN 'append' ELSE 'mirror' END, 'mirror', 1, 91
FROM playlist_watch_preferences AS p
WHERE NULLIF(TRIM(p.jellyfin_playlist_id), '') IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM playlist_sync_link_member m
                  WHERE m.link_id = p.source || ':' || p.source_id AND m.target_id = 'jellyfin');

INSERT OR IGNORE INTO playlist_sync_link_member
    (link_id, target_id, target_kind, target_playlist_id, target_name, sync_mode, role, enabled, position)
SELECT p.source || ':' || p.source_id, 'navidrome', 'library', p.navidrome_playlist_id, p.source_id,
       CASE WHEN p.sync_mode = 'append' THEN 'append' ELSE 'mirror' END, 'mirror', 1, 92
FROM playlist_watch_preferences AS p
WHERE NULLIF(TRIM(p.navidrome_playlist_id), '') IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM playlist_sync_link_member m
                  WHERE m.link_id = p.source || ':' || p.source_id AND m.target_id = 'navidrome');", connection))
        {
            orphaned.Transaction = transaction;
            await orphaned.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var marker = new SqliteCommand(
                         "INSERT OR IGNORE INTO app_schema_migration (migration_id) VALUES (@migrationId);",
                         connection))
        {
            marker.Transaction = transaction;
            marker.Parameters.AddWithValue("migrationId", PlaylistSyncLinkMigrationId);
            await marker.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task MigratePlaylistSyncTargetKindAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        try
        {
            await MigratePlaylistSyncTargetKindCoreAsync(connection, cancellationToken);
        }
        catch (SqliteException ex)
        {
            // This runs on every startup. A migration that throws here would stop the app from
            // starting at all, and a playlist-sync table is not worth that: the failure is
            // reported and the rest of the schema still applies. Syncs that need the table will
            // report no binding and recreate the destination playlist, which is recoverable, while
            // a dead app is not.
            System.Diagnostics.Debug.WriteLine(
                "Playlist sync link destination-kind upgrade failed; bindings may need recreating. " + ex.Message);
        }
    }

    private static async Task MigratePlaylistSyncTargetKindCoreAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using (var check = new SqliteCommand(
                         "SELECT 1 FROM app_schema_migration WHERE migration_id=@migrationId LIMIT 1;",
                         connection))
        {
            check.Parameters.AddWithValue("migrationId", PlaylistSyncTargetKindMigrationId);
            if (await check.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return;
            }
        }

        if (!await TableExistsAsync(connection, PlaylistSyncLinkMemberTable, cancellationToken))
        {
            return;
        }

        // Read the real column list once and decide from it, rather than probing column by
        // column. A mis-detected shape must not turn into a failed statement.
        var columns = await ReadColumnNamesAsync(connection, PlaylistSyncLinkMemberTable, cancellationToken);
        var hasKind = columns.Contains("target_kind");
        var hasLegacyName = columns.Contains("target_service");
        var hasTargetId = columns.Contains("target_id");

        if (hasKind && hasTargetId && !hasLegacyName)
        {
            // Already the current shape. Record it so the work is never repeated.
            await using var mark = new SqliteCommand(
                "INSERT OR IGNORE INTO app_schema_migration (migration_id) VALUES (@migrationId);",
                connection);
            mark.Parameters.AddWithValue("migrationId", PlaylistSyncTargetKindMigrationId);
            await mark.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        if (!hasTargetId && !hasLegacyName)
        {
            // Neither name is present. Nothing to rename; leave the table alone rather than guess.
            return;
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        if (!hasKind)
        {
            await using var addKind = new SqliteCommand(
                "ALTER TABLE playlist_sync_link_member ADD COLUMN target_kind TEXT NOT NULL DEFAULT 'library';",
                connection);
            addKind.Transaction = transaction;
            await addKind.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!hasTargetId && hasLegacyName)
        {
            await using var rename = new SqliteCommand(
                "ALTER TABLE playlist_sync_link_member RENAME COLUMN target_service TO target_id;",
                connection);
            rename.Transaction = transaction;
            await rename.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var backfill = new SqliteCommand(@"
UPDATE playlist_sync_link_member
SET target_kind = CASE
    WHEN target_id IN ('plex', 'jellyfin', 'navidrome') THEN 'library'
    ELSE 'platform'
END;", connection))
        {
            backfill.Transaction = transaction;
            await backfill.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var marker = new SqliteCommand(
                         "INSERT OR IGNORE INTO app_schema_migration (migration_id) VALUES (@migrationId);",
                         connection))
        {
            marker.Transaction = transaction;
            marker.Parameters.AddWithValue("migrationId", PlaylistSyncTargetKindMigrationId);
            await marker.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// The column names of an existing table. Used so a migration can decide what to do from the
    /// real shape instead of trying statements and reacting to failure.
    /// </summary>
    private static async Task<HashSet<string>> ReadColumnNamesAsync(
        SqliteConnection connection,
        string table,
        CancellationToken cancellationToken)
        => await SqliteSchemaUtils.ReadColumnNamesAsync(connection, table, cancellationToken);

    private static async Task EnsureIndexAsync(
        SqliteConnection connection,
        string indexName,
        string table,
        string column,
        bool unique,
        CancellationToken cancellationToken)
    {
        var sql = ResolveCreateIndexSql(indexName, table, column, unique);
        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string table,
        string column,
        string type,
        CancellationToken cancellationToken)
        => await SqliteSchemaUtils.EnsureColumnAsync(connection, table, column, type, cancellationToken);

    private static async Task DropColumnIfExistsAsync(
        SqliteConnection connection,
        string table,
        string column,
        CancellationToken cancellationToken)
    {
        if (!await ColumnExistsAsync(connection, table, column, cancellationToken))
        {
            return;
        }

        await using var command = new SqliteCommand(SqliteSchemaUtils.BuildDropColumnSql(table, column), connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureColumnsAsync(
        SqliteConnection connection,
        string table,
        CancellationToken cancellationToken,
        params (string Column, string Type)[] columns)
    {
        foreach (var (column, type) in columns)
        {
            await EnsureColumnAsync(connection, table, column, type, cancellationToken);
        }
    }

    private static async Task BackfillColumnFromLegacyAsync(
        SqliteConnection connection,
        string table,
        string column,
        string legacyColumn,
        CancellationToken cancellationToken)
    {
        if (!await ColumnExistsAsync(connection, table, column, cancellationToken)
            || !await ColumnExistsAsync(connection, table, legacyColumn, cancellationToken))
        {
            return;
        }

        var sql = ResolveBackfillLegacySql(table, column, legacyColumn);
        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Keeps only the latest outcome per track within a playlist check. Runs recorded
    /// before queue outcomes superseded check-time outcomes could contain both, which
    /// would count one track twice in the summary. Idempotent: after the repair the
    /// duplicate probe matches nothing and the method returns without writing.
    /// </summary>
    private static async Task RepairPlaylistWatchCheckTrackEventOutcomesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, PlaylistWatchCheckTrackEventTable, cancellationToken))
        {
            return;
        }

        await using var probe = new SqliteCommand(@"
SELECT EXISTS(
    SELECT 1
    FROM playlist_watch_check_track_event older
    JOIN playlist_watch_check_track_event newer
      ON newer.run_id = older.run_id
     AND newer.track_source_id = older.track_source_id
     AND newer.id > older.id);", connection);
        var needsRepair = await probe.ExecuteScalarAsync(cancellationToken) is long value && value != 0;
        if (!needsRepair)
        {
            return;
        }

        var categoryColumns = new[]
        {
            ("queued", "queued_count"),
            ("shared_queue_linked", "shared_queue_linked_count"),
            ("already_local", "already_local_count"),
            ("selected_for_admission", "selected_for_admission_count"),
            ("blocked", "blocked_count"),
            ("unavailable", "unavailable_count"),
            ("unmapped", "unmapped_count"),
            ("failed", "failed_count"),
            ("deferred", "deferred_count")
        };
        foreach (var (category, column) in categoryColumns)
        {
            var supersededCount = $@"
(SELECT COUNT(*)
 FROM playlist_watch_check_track_event e
 WHERE e.run_id = playlist_watch_check_run.id
   AND e.category = '{category}'
   AND EXISTS (
       SELECT 1 FROM playlist_watch_check_track_event newer
       WHERE newer.run_id = e.run_id
         AND newer.track_source_id = e.track_source_id
         AND newer.id > e.id))";
            await using var update = new SqliteCommand($@"
UPDATE playlist_watch_check_run
SET {column} = MAX({column} - {supersededCount}, 0)
WHERE EXISTS (
    SELECT 1 FROM playlist_watch_check_track_event e
    WHERE e.run_id = playlist_watch_check_run.id
      AND e.category = '{category}'
      AND EXISTS (
          SELECT 1 FROM playlist_watch_check_track_event newer
          WHERE newer.run_id = e.run_id
            AND newer.track_source_id = e.track_source_id
            AND newer.id > e.id));", connection);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var delete = new SqliteCommand(@"
DELETE FROM playlist_watch_check_track_event
WHERE EXISTS (
    SELECT 1 FROM playlist_watch_check_track_event newer
    WHERE newer.run_id = playlist_watch_check_track_event.run_id
      AND newer.track_source_id = playlist_watch_check_track_event.track_source_id
      AND newer.id > playlist_watch_check_track_event.id);", connection);
        await delete.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task BackfillWatchlistHistoryItemKeysAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = @"
UPDATE watchlist_history
SET item_key = lower(trim(watch_type)) || ':' || lower(trim(source)) || ':' || trim(source_id)
WHERE lower(trim(watch_type)) = 'playlist'
  AND (item_key IS NULL OR trim(item_key) = '');";
        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MigrateLegacyPlaylistWatchTargetMembershipAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var legacyColumns = new[] { "target_service", "target_playlist_id", "target_item_id", "sync_status" };
        var existingLegacyColumns = new List<string>(legacyColumns.Length);
        foreach (var column in legacyColumns)
        {
            if (await ColumnExistsAsync(connection, PlaylistWatchTrackTable, column, cancellationToken))
            {
                existingLegacyColumns.Add(column);
            }
        }
        if (existingLegacyColumns.Count == 0)
        {
            return;
        }

        if (existingLegacyColumns.Count == legacyColumns.Length)
        {
            const string migrateSql = @"
INSERT OR IGNORE INTO playlist_watch_target_membership (
    source, source_id, track_source_id, target_service, target_playlist_id,
    target_item_id, local_track_id, sync_status, verified_at_utc, updated_at)
SELECT source, source_id, track_source_id, target_service, target_playlist_id,
       target_item_id, local_track_id, COALESCE(sync_status, 'waiting_for_target'),
       COALESCE(verified_at_utc, CURRENT_TIMESTAMP), COALESCE(updated_at, CURRENT_TIMESTAMP)
FROM playlist_watch_track
WHERE target_service IS NOT NULL
  AND TRIM(target_service) <> ''
  AND target_playlist_id IS NOT NULL
  AND TRIM(target_playlist_id) <> '';";
            await using var command = new SqliteCommand(migrateSql, connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var column in existingLegacyColumns)
        {
            await DropColumnIfExistsAsync(connection, PlaylistWatchTrackTable, column, cancellationToken);
        }
    }

    private static async Task MigrateWatchlistSyncJobsToTargetsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        if (await ColumnExistsAsync(connection, "watchlist_sync_job", "target_service", cancellationToken))
        {
            await EnsureColumnAsync(connection, "watchlist_sync_job", "status", "TEXT NOT NULL DEFAULT 'pending'", cancellationToken);
            await EnsureColumnAsync(connection, "watchlist_sync_job", "lease_until_utc", TextType, cancellationToken);
            return;
        }

        await DropIndexIfExistsAsync(connection, "idx_watchlist_sync_job_due", cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        const string sql = @"
ALTER TABLE watchlist_sync_job RENAME TO watchlist_sync_job_legacy;

CREATE TABLE watchlist_sync_job (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    source TEXT NOT NULL,
    playlist_id TEXT NOT NULL,
    track_id TEXT NOT NULL,
    target_service TEXT NOT NULL,
    queue_uuid TEXT,
    destination_folder_id BIGINT,
    final_file_paths_json TEXT,
    attempt_count INTEGER NOT NULL DEFAULT 0,
    status TEXT NOT NULL DEFAULT 'pending',
    lease_owner TEXT,
    lease_until_utc TEXT,
    next_attempt_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    last_error TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (source, playlist_id, track_id, target_service)
);

INSERT OR IGNORE INTO watchlist_sync_job (
    source, playlist_id, track_id, target_service, queue_uuid, destination_folder_id,
    final_file_paths_json, attempt_count, status, next_attempt_utc,
    last_error, created_at, updated_at)
SELECT legacy.source,
       legacy.playlist_id,
       legacy.track_id,
       lower(trim(target.value)),
       NULL,
       legacy.destination_folder_id,
       legacy.final_file_paths_json,
       legacy.attempt_count,
       'pending',
       legacy.next_attempt_utc,
       legacy.last_error,
       legacy.created_at,
       legacy.updated_at
FROM watchlist_sync_job_legacy legacy
JOIN playlist_watch_preferences preference
  ON preference.source = legacy.source
 AND preference.source_id = legacy.playlist_id
JOIN json_each(
    CASE
        WHEN json_valid(preference.sync_targets_json)
             AND json_array_length(preference.sync_targets_json) > 0
            THEN preference.sync_targets_json
        ELSE json_array(preference.service)
    END) target
WHERE lower(trim(target.value)) IN ('plex', 'jellyfin', 'navidrome');

DROP TABLE watchlist_sync_job_legacy;";
        await using var command = new SqliteCommand(sql, connection, (SqliteTransaction)transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task MigrateWatchlistSyncJobsToPerTargetPlaylistScopeAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using (var check = new SqliteCommand(
            "SELECT 1 FROM app_schema_migration WHERE migration_id=@migrationId LIMIT 1;",
            connection))
        {
            check.Parameters.AddWithValue("migrationId", WatchlistPerTargetPlaylistSyncJobMigrationId);
            if (await check.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return;
            }
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        const string sql = @"
INSERT INTO watchlist_sync_job (
    source, playlist_id, track_id, target_service, attempt_count, status,
    next_attempt_utc, last_error, created_at, updated_at)
SELECT job.source,
       job.playlist_id,
       'playlist',
       lower(trim(configured.value)),
       0,
       'pending',
       COALESCE(MIN(NULLIF(job.next_attempt_utc, '')), CURRENT_TIMESTAMP),
       NULL,
       COALESCE(MIN(NULLIF(job.created_at, '')), CURRENT_TIMESTAMP),
       CURRENT_TIMESTAMP
FROM watchlist_sync_job job
JOIN playlist_watch_preferences preference
  ON preference.source = job.source
 AND preference.source_id = job.playlist_id
JOIN json_each(CASE
    WHEN json_valid(preference.sync_targets_json) AND json_array_length(preference.sync_targets_json) > 0
        THEN preference.sync_targets_json
    ELSE json_array(preference.service)
END) configured
WHERE lower(trim(configured.value)) IN ('plex','jellyfin','navidrome')
GROUP BY job.source, job.playlist_id, lower(trim(configured.value))
ON CONFLICT(source, playlist_id, track_id, target_service) DO UPDATE SET
    attempt_count = 0,
    status = 'pending',
    lease_owner = NULL,
    lease_until_utc = NULL,
    next_attempt_utc = excluded.next_attempt_utc,
    last_error = NULL,
    updated_at = CURRENT_TIMESTAMP;

DELETE FROM watchlist_sync_job
WHERE track_id <> 'playlist'
   OR lower(target_service) NOT IN ('plex', 'jellyfin', 'navidrome');";
        await using (var command = new SqliteCommand(sql, connection, (SqliteTransaction)transaction))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var marker = new SqliteCommand(@"
INSERT INTO app_schema_migration (migration_id,completed_at_utc)
VALUES (@migrationId,@completedAtUtc)
ON CONFLICT(migration_id) DO UPDATE SET completed_at_utc=excluded.completed_at_utc;", connection, (SqliteTransaction)transaction))
        {
            marker.Parameters.AddWithValue("migrationId", WatchlistPerTargetPlaylistSyncJobMigrationId);
            marker.Parameters.AddWithValue("completedAtUtc", DateTimeOffset.UtcNow.ToString("O"));
            await marker.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task BackfillManualUnavailableRetryDeadlinesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = @"
UPDATE manual_unavailable_track
SET next_retry_at_utc = datetime(added_at_utc, '+7 days')
WHERE next_retry_at_utc IS NULL OR trim(next_retry_at_utc) = '';";
        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static readonly string[] ManualUnavailableCoverKeys =
        ["cover", "Cover", "coverUrl", "CoverUrl", "albumCover", "AlbumCover"];
    private static readonly string[] ManualUnavailableDurationMsKeys = ["DurationMs", "durationMs"];
    private static readonly string[] ManualUnavailableDurationSecondsKeys = ["DurationSeconds", "durationSeconds"];
    private static readonly string[] ManualUnavailableTrackNumberKeys =
        ["TrackNumber", "trackNumber", "SpotifyTrackNumber", "spotifyTrackNumber"];
    private static readonly string[] ManualUnavailableTrackTotalKeys =
        ["TrackTotal", "trackTotal", "SpotifyTotalTracks", "spotifyTotalTracks"];
    private static readonly string[] ManualUnavailableDiscNumberKeys =
        ["DiscNumber", "discNumber", "SpotifyDiscNumber", "spotifyDiscNumber"];
    private static readonly string[] ManualUnavailableDiscTotalKeys = ["DiscTotal", "discTotal"];
    private static readonly string[] ManualUnavailableReleaseDateKeys =
        ["ReleaseDate", "releaseDate", "release_date"];
    private static readonly string[] ManualUnavailableExplicitKeys =
        ["Explicit", "explicit", "explicit_lyrics"];

    /// <summary>
    /// Repairs existing records from their own <c>payload_json</c>. The payload was always written, so
    /// nothing has to be re-fetched from a remote source and no user has to recreate a record.
    /// </summary>
    /// <remarks>
    /// Only absent values are filled. For the numeric and boolean columns "absent" means strictly
    /// NULL: a stored 0 or negative number is a committed fact, not a gap, because the model treats
    /// "not supplied" and "supplied" as different answers and a repair must not revise one. For the
    /// two text columns an empty or whitespace-only value also counts as absent, which is the only
    /// such state a write can produce (the repository maps blank text to NULL). The payload is read
    /// with <see cref="QueuePayloadJsonParser"/>, the SAME reader the live path uses, so a record
    /// written now and a record repaired from an old payload resolve to the same value. Re-implementing
    /// the parse in SQL is what previously made the two paths disagree.
    /// </remarks>
    private static async Task BackfillManualUnavailableMetadataAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var candidates = await ReadManualUnavailableMetadataBackfillCandidatesAsync(connection, cancellationToken);
        if (candidates.Count == 0)
        {
            return;
        }

        // COALESCE keeps the EXISTING value and only falls back to the payload. A stored 0 or
        // negative number is therefore preserved, not treated as a gap.
        const string sql = @"
UPDATE manual_unavailable_track
SET cover_url = COALESCE(NULLIF(trim(cover_url), ''), @coverUrl),
    duration_ms = COALESCE(duration_ms, @durationMs),
    track_number = COALESCE(track_number, @trackNumber),
    track_total = COALESCE(track_total, @trackTotal),
    disc_number = COALESCE(disc_number, @discNumber),
    disc_total = COALESCE(disc_total, @discTotal),
    release_date = COALESCE(NULLIF(trim(release_date), ''), @releaseDate),
    explicit = COALESCE(explicit, @explicit)
WHERE id = @id;";

        await using var command = new SqliteCommand(sql, connection);
        var coverUrl = command.Parameters.Add("@coverUrl", SqliteType.Text);
        var durationMs = command.Parameters.Add("@durationMs", SqliteType.Integer);
        var trackNumber = command.Parameters.Add("@trackNumber", SqliteType.Integer);
        var trackTotal = command.Parameters.Add("@trackTotal", SqliteType.Integer);
        var discNumber = command.Parameters.Add("@discNumber", SqliteType.Integer);
        var discTotal = command.Parameters.Add("@discTotal", SqliteType.Integer);
        var releaseDate = command.Parameters.Add("@releaseDate", SqliteType.Text);
        var explicitFlag = command.Parameters.Add("@explicit", SqliteType.Integer);
        var id = command.Parameters.Add("@id", SqliteType.Integer);

        foreach (var candidate in candidates)
        {
            // A payload that is malformed, empty or silent on a field yields null here, and COALESCE
            // then leaves that column exactly as it was.
            var payload = QueuePayloadJsonParser.Parse(candidate.PayloadJson);
            coverUrl.Value = (object?)QueuePayloadJsonParser.ReadCoverUrl(payload, ManualUnavailableCoverKeys)
                             ?? DBNull.Value;
            durationMs.Value = (object?)QueuePayloadJsonParser.ResolveDurationMs(
                payload,
                queueDurationMs: null,
                ManualUnavailableDurationMsKeys,
                ManualUnavailableDurationSecondsKeys) ?? DBNull.Value;
            trackNumber.Value = (object?)QueuePayloadJsonParser.ReadPositiveInt32(payload, ManualUnavailableTrackNumberKeys) ?? DBNull.Value;
            trackTotal.Value = (object?)QueuePayloadJsonParser.ReadPositiveInt32(payload, ManualUnavailableTrackTotalKeys) ?? DBNull.Value;
            discNumber.Value = (object?)QueuePayloadJsonParser.ReadPositiveInt32(payload, ManualUnavailableDiscNumberKeys) ?? DBNull.Value;
            discTotal.Value = (object?)QueuePayloadJsonParser.ReadPositiveInt32(payload, ManualUnavailableDiscTotalKeys) ?? DBNull.Value;
            releaseDate.Value = (object?)QueuePayloadJsonParser.ReadValue(payload, ManualUnavailableReleaseDateKeys) ?? DBNull.Value;
            explicitFlag.Value = QueuePayloadJsonParser.ReadBoolean(payload, ManualUnavailableExplicitKeys) is { } flag
                ? (flag ? 1 : 0)
                : DBNull.Value;
            id.Value = candidate.Id;

            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Rows that could gain something: a usable payload, and at least one column still absent.
    /// json_valid() is checked before the payload is handed to the reader as a cheap guard against
    /// malformed JSON; the reader is tolerant of it either way.
    /// </summary>
    /// <remarks>
    /// "Absent" has to mean the same thing here as in the UPDATE that follows, or a row would be
    /// skipped while still missing a value it could have gained. Blank text counts as absent to match
    /// COALESCE(NULLIF(trim(...), ''), ...); a stored number never does, so 0 and negatives are kept.
    /// </remarks>
    private static async Task<List<ManualUnavailableBackfillCandidate>> ReadManualUnavailableMetadataBackfillCandidatesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT id, payload_json
FROM manual_unavailable_track
WHERE payload_json IS NOT NULL
  AND json_valid(payload_json) = 1
  AND (cover_url IS NULL OR trim(cover_url) = ''
    OR duration_ms IS NULL
    OR track_number IS NULL
    OR track_total IS NULL
    OR disc_number IS NULL
    OR disc_total IS NULL
    OR release_date IS NULL OR trim(release_date) = ''
    OR explicit IS NULL);";

        var candidates = new List<ManualUnavailableBackfillCandidate>();
        await using var command = new SqliteCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            candidates.Add(new ManualUnavailableBackfillCandidate(
                reader.GetInt64(0),
                await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetString(1)));
        }

        return candidates;
    }

    private sealed record ManualUnavailableBackfillCandidate(long Id, string? PayloadJson);

    private static async Task RepairPlaylistCandidateAndTargetSyncRuntimeAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = @"
INSERT INTO watchlist_reconciliation_request (kind,source,identifier,status,next_attempt_utc)
SELECT 'playlist', cache.source, cache.source_id, 'pending', CURRENT_TIMESTAMP
FROM playlist_track_candidate_cache cache
JOIN playlist_watchlist playlist
  ON playlist.source=cache.source AND playlist.source_id=cache.source_id
WHERE cache.schema_version<>4 OR cache.is_complete=0
ON CONFLICT(kind,source,identifier) DO UPDATE SET
    status='pending',
    attempt_count=0,
    next_attempt_utc=CURRENT_TIMESTAMP,
    lease_owner=NULL,
    lease_until_utc=NULL,
    last_error=NULL,
    updated_at=CURRENT_TIMESTAMP;

INSERT INTO watchlist_reconciliation_request (kind,source,identifier,status,next_attempt_utc)
SELECT DISTINCT 'playlist', job.source, job.playlist_id, 'pending', CURRENT_TIMESTAMP
FROM watchlist_sync_job job
WHERE lower(job.track_id)='playlist'
  AND (job.snapshot_id IS NULL OR trim(job.snapshot_id)='')
ON CONFLICT(kind,source,identifier) DO UPDATE SET
    status='pending',
    attempt_count=0,
    next_attempt_utc=CURRENT_TIMESTAMP,
    lease_owner=NULL,
    lease_until_utc=NULL,
    last_error=NULL,
    updated_at=CURRENT_TIMESTAMP;

DELETE FROM watchlist_sync_job
WHERE lower(track_id)='playlist'
  AND (snapshot_id IS NULL OR trim(snapshot_id)='');";
        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task BackfillFolderLibraryLinksAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, FolderTable, cancellationToken)
            || !await TableExistsAsync(connection, LibraryTable, cancellationToken)
            || !await ColumnExistsAsync(connection, FolderTable, LibraryIdColumn, cancellationToken))
        {
            return;
        }

        const string insertLibrariesSql = @"
INSERT INTO library (name)
SELECT DISTINCT COALESCE(NULLIF(TRIM(display_name), ''), 'Library')
FROM folder
WHERE library_id IS NULL
ON CONFLICT(name) DO NOTHING;";
        await using (var insertLibraries = new SqliteCommand(insertLibrariesSql, connection))
        {
            await insertLibraries.ExecuteNonQueryAsync(cancellationToken);
        }

        const string assignLibrariesSql = @"
UPDATE folder
SET library_id = (
    SELECT l.id
    FROM library l
    WHERE l.name = COALESCE(NULLIF(TRIM(folder.display_name), ''), 'Library')
    LIMIT 1
)
WHERE library_id IS NULL;";
        await using var assignLibraries = new SqliteCommand(assignLibrariesSql, connection);
        await assignLibraries.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task BackfillPlayHistoryFolderLinksAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, PlayHistoryTable, cancellationToken)
            || !await ColumnExistsAsync(connection, PlayHistoryTable, "folder_id", cancellationToken))
        {
            return;
        }

        const string sql = @"
UPDATE play_history AS ph
SET folder_id = NULL,
    library_id = NULL
WHERE ph.track_id IS NOT NULL
  AND 1 <> (
      SELECT COUNT(DISTINCT af.folder_id)
      FROM track_local tl
      JOIN audio_file af ON af.id = tl.audio_file_id
      WHERE tl.track_id = ph.track_id
  );

UPDATE play_history AS ph
SET folder_id = (
    SELECT MIN(af.folder_id)
    FROM track_local tl
    JOIN audio_file af ON af.id = tl.audio_file_id
    WHERE tl.track_id = ph.track_id
    GROUP BY tl.track_id
    HAVING COUNT(DISTINCT af.folder_id) = 1
),
    library_id = (
        SELECT MIN(f.library_id)
        FROM track_local tl
        JOIN audio_file af ON af.id = tl.audio_file_id
        JOIN folder f ON f.id = af.folder_id
        WHERE tl.track_id = ph.track_id
        GROUP BY tl.track_id
        HAVING COUNT(DISTINCT af.folder_id) = 1
    )
WHERE ph.track_id IS NOT NULL
  AND 1 = (
      SELECT COUNT(DISTINCT af.folder_id)
      FROM track_local tl
      JOIN audio_file af ON af.id = tl.audio_file_id
      WHERE tl.track_id = ph.track_id
  );";
        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Separates station identities in generation state without guessing a real folder for
    /// legacy library-wide weekly rows. The provenance repair handles their cached selections.
    /// </summary>
    private static async Task MigrateWeeklyRecommendationFolderScopeAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await EnsureTableAsync(connection, @"
CREATE TABLE IF NOT EXISTS app_schema_migration (
    migration_id TEXT NOT NULL PRIMARY KEY,
    completed_at_utc TEXT NOT NULL
);", cancellationToken);

        await using (var check = new SqliteCommand(
            "SELECT 1 FROM app_schema_migration WHERE migration_id = @migrationId LIMIT 1;",
            connection))
        {
            check.Parameters.AddWithValue("migrationId", WeeklyRecommendationFolderScopeMigrationId);
            if (await check.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return;
            }
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        await using (var tableSql = new SqliteCommand(
            "SELECT COALESCE((SELECT sql FROM sqlite_master WHERE type='table' AND name='recommendation_generation_state'), '');",
            connection, transaction))
        {
            var definition = (await tableSql.ExecuteScalarAsync(cancellationToken)) as string ?? string.Empty;
            if (!definition.Contains("PRIMARY KEY (library_id, folder_id, target_day, station_id)", StringComparison.Ordinal))
            {
                const string rebuildSql = @"
CREATE TABLE recommendation_generation_state_new (
    library_id BIGINT NOT NULL,
    folder_id BIGINT NOT NULL,
    station_id TEXT NOT NULL,
    target_day TEXT NOT NULL,
    status TEXT NOT NULL,
    reason_code TEXT,
    started_at_utc TEXT,
    completed_at_utc TEXT,
    last_error TEXT,
    attempt_count INTEGER NOT NULL DEFAULT 0,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (library_id, folder_id, target_day, station_id)
);
INSERT INTO recommendation_generation_state_new
    (library_id, folder_id, station_id, target_day, status, reason_code, started_at_utc,
     completed_at_utc, last_error, attempt_count, updated_at_utc)
SELECT library_id, folder_id, station_id, target_day, status, reason_code, started_at_utc,
       completed_at_utc, last_error, attempt_count, updated_at_utc
FROM recommendation_generation_state;
DROP TABLE recommendation_generation_state;
ALTER TABLE recommendation_generation_state_new RENAME TO recommendation_generation_state;
CREATE INDEX IF NOT EXISTS idx_recommendation_generation_state_status
    ON recommendation_generation_state (status, target_day, updated_at_utc);";
                await using var rebuild = new SqliteCommand(rebuildSql, connection, transaction);
                rebuild.CommandTimeout = 0;
                await rebuild.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        // Preserve legacy rows as written. A library-wide selection has no proven folder
        // ownership; the separately versioned provenance repair excludes it from active reads.

        await using (var marker = new SqliteCommand(@"
INSERT INTO app_schema_migration (migration_id, completed_at_utc)
VALUES (@migrationId, @completedAtUtc);", connection, transaction))
        {
            marker.Parameters.AddWithValue("migrationId", WeeklyRecommendationFolderScopeMigrationId);
            marker.Parameters.AddWithValue("completedAtUtc", DateTimeOffset.UtcNow.ToString("O"));
            await marker.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task RepairWeeklyRecommendationFolderProvenanceAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var check = new SqliteCommand(
            "SELECT 1 FROM app_schema_migration WHERE migration_id=@migrationId;", connection, transaction);
        check.Parameters.AddWithValue("migrationId", WeeklyRecommendationFolderProvenanceMigrationId);
        if (await check.ExecuteScalarAsync(cancellationToken) is not null) return;

        // v1 renamed cache keys without changing their library-wide payload identities. Keep
        // those payloads and their rejections, but do not present them as folder-scoped evidence.
        const string sql = @"
UPDATE recommendation_rejection
SET station_id = 'legacy-scope-unverified:' || station_id
WHERE station_id LIKE 'library:%'
   OR station_id IN (
       SELECT source_id FROM playlist_track_candidate_cache
       WHERE source='recommendations-weekly-pool'
         AND (source_id LIKE 'library:%' OR
             CASE WHEN json_valid(candidates_json) THEN
                 COALESCE(json_extract(candidates_json, '$.Station.Id'), json_extract(candidates_json, '$.station.id'), '') <> source_id
             ELSE 1 END));

INSERT INTO playlist_track_candidate_cache
    (source, source_id, snapshot_id, candidates_json, updated_at, schema_version,
     identity_revision, provider_readiness_revision, is_complete)
SELECT 'recommendations-weekly-legacy-pool',
       CASE WHEN EXISTS (SELECT 1 FROM playlist_track_candidate_cache previous
           WHERE previous.source='recommendations-weekly-legacy-pool'
             AND previous.source_id=original.source_id
             AND previous.candidates_json<>original.candidates_json)
       THEN source_id || ':unverified:' || lower(hex(randomblob(16))) ELSE source_id END,
       snapshot_id, candidates_json, updated_at, schema_version, identity_revision, provider_readiness_revision, is_complete
FROM playlist_track_candidate_cache original
WHERE source='recommendations-weekly-pool'
  AND (source_id LIKE 'library:%' OR
       CASE WHEN json_valid(candidates_json) THEN
           COALESCE(json_extract(candidates_json, '$.Station.Id'), json_extract(candidates_json, '$.station.id'), '') <> source_id
       ELSE 1 END)
ON CONFLICT(source, source_id) DO NOTHING;

UPDATE recommendation_generation_state
SET status='pending', reason_code='weekly_folder_provenance_repair', started_at_utc=NULL, completed_at_utc=NULL
WHERE (station_id LIKE 'weekly-rotation:%' OR station_id LIKE 'library:%:weekly-%')
  AND station_id IN (
    SELECT source_id FROM playlist_track_candidate_cache
    WHERE source='recommendations-weekly-legacy-pool');

DELETE FROM playlist_track_candidate_cache
WHERE source='recommendations-weekly-pool'
  AND EXISTS (SELECT 1 FROM playlist_track_candidate_cache archived
      WHERE archived.source='recommendations-weekly-legacy-pool'
        AND (archived.source_id=playlist_track_candidate_cache.source_id
          OR substr(archived.source_id,1,length(playlist_track_candidate_cache.source_id)+12)=playlist_track_candidate_cache.source_id || ':unverified:')
        AND archived.candidates_json=playlist_track_candidate_cache.candidates_json);";
        await using var repair = new SqliteCommand(sql, connection, transaction);
        await repair.ExecuteNonQueryAsync(cancellationToken);
        await using var marker = new SqliteCommand(
            "INSERT INTO app_schema_migration (migration_id, completed_at_utc) VALUES (@migrationId,@completedAtUtc);", connection, transaction);
        marker.Parameters.AddWithValue("migrationId", WeeklyRecommendationFolderProvenanceMigrationId);
        marker.Parameters.AddWithValue("completedAtUtc", DateTimeOffset.UtcNow.ToString("O"));
        await marker.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task MigrateMelodayAutomaticScopeAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using (var check = new SqliteCommand(
            "SELECT 1 FROM app_schema_migration WHERE migration_id = @migrationId LIMIT 1;",
            connection))
        {
            check.Parameters.AddWithValue("migrationId", MelodayAutomaticScopeMigrationId);
            if (await check.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return;
            }
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        const string sql = @"
DELETE FROM mix_item
WHERE mix_cache_id IN (
    SELECT id FROM mix_cache WHERE mix_id LIKE 'meloday-%'
);
DELETE FROM mix_cache WHERE mix_id LIKE 'meloday-%';";
        await using (var cleanup = new SqliteCommand(sql, connection, transaction))
        {
            await cleanup.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var marker = new SqliteCommand(@"
INSERT INTO app_schema_migration (migration_id, completed_at_utc)
VALUES (@migrationId, @completedAtUtc);", connection, transaction))
        {
            marker.Parameters.AddWithValue("migrationId", MelodayAutomaticScopeMigrationId);
            marker.Parameters.AddWithValue("completedAtUtc", DateTimeOffset.UtcNow.ToString("O"));
            await marker.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection,
        string table,
        CancellationToken cancellationToken)
    {
        const string sql = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("$name", table);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result != null && result != DBNull.Value;
    }

    /// <summary>
    /// Builds the canonical recording key for a shared playlist-watch missing record.
    /// Strong platform identities win in a fixed priority order; unresolved rows fall back
    /// to the source-scoped track id, which still merges the same source track appearing
    /// in several playlists until identity resolution supplies a strong id.
    /// </summary>
    internal static string BuildPlaylistWatchMissingCanonicalKey(
        string? source,
        string? trackSourceId,
        string? isrc,
        string? deezerId,
        string? spotifyId,
        string? appleId,
        string? tidalId,
        string? qobuzId,
        string? amazonId)
    {
        var normalizedIsrc = NormalizeCanonicalIsrc(isrc);
        if (!string.IsNullOrWhiteSpace(normalizedIsrc))
        {
            return $"isrc:{normalizedIsrc}";
        }

        foreach (var (prefix, value) in new[]
        {
            ("deezer", deezerId), ("spotify", spotifyId), ("apple", appleId),
            ("tidal", tidalId), ("qobuz", qobuzId), ("amazon", amazonId)
        })
        {
            var trimmed = value?.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                return $"{prefix}:{trimmed}";
            }
        }

        return $"src:{(source ?? string.Empty).Trim().ToLowerInvariant()}:{(trackSourceId ?? string.Empty).Trim()}";
    }

    internal static string BuildPlaylistWatchMissingCanonicalKeyFromRow(
        string source,
        string trackSourceId,
        string? isrcColumn,
        string? deezerColumn,
        string? identityResolutionJson)
    {
        var identity = ParsePlaylistWatchMissingIdentityIds(identityResolutionJson);
        return BuildPlaylistWatchMissingCanonicalKey(
            source,
            trackSourceId,
            string.IsNullOrWhiteSpace(isrcColumn) ? identity.Isrc : isrcColumn,
            string.IsNullOrWhiteSpace(deezerColumn) ? identity.DeezerId : deezerColumn,
            identity.SpotifyId,
            identity.AppleId,
            identity.TidalId,
            identity.QobuzId,
            identity.AmazonId);
    }

    internal static string BuildPlaylistWatchMissingCanonicalKeyFromIdentityJson(
        string source,
        string trackSourceId,
        string? identityResolutionJson)
        => BuildPlaylistWatchMissingCanonicalKeyFromRow(source, trackSourceId, null, null, identityResolutionJson);

    /// <summary>
    /// Builds the canonical key from the strongest IDs known across both the incoming
    /// values and the row already stored (its ISRC/Deezer columns, its previous identity
    /// resolution, and the ID encoded in its existing canonical key). Both IDs are kept:
    /// a later resolution carrying only a Deezer ID can never replace an existing ISRC
    /// key, and a later ISRC still upgrades a Deezer-only key. The result simply follows
    /// the fixed priority order in <see cref="BuildPlaylistWatchMissingCanonicalKey"/>.
    /// </summary>
    internal static string BuildPlaylistWatchMissingCanonicalKeyMerged(
        string source,
        string trackSourceId,
        string? isrc,
        string? deezerId,
        string? identityResolutionJson,
        string? fallbackIsrc,
        string? fallbackDeezerId,
        string? fallbackIdentityResolutionJson,
        string? fallbackCanonicalKey = null)
    {
        var primary = ParsePlaylistWatchMissingIdentityIds(identityResolutionJson);
        var fallback = ParsePlaylistWatchMissingIdentityIds(fallbackIdentityResolutionJson);
        var keyIds = ParsePlaylistWatchMissingCanonicalKeyIds(fallbackCanonicalKey);
        return BuildPlaylistWatchMissingCanonicalKey(
            source,
            trackSourceId,
            FirstNonBlank(isrc, primary.Isrc, fallbackIsrc, fallback.Isrc, keyIds.Isrc),
            FirstNonBlank(deezerId, primary.DeezerId, fallbackDeezerId, fallback.DeezerId, keyIds.DeezerId),
            FirstNonBlank(primary.SpotifyId, fallback.SpotifyId, keyIds.SpotifyId),
            FirstNonBlank(primary.AppleId, fallback.AppleId, keyIds.AppleId),
            FirstNonBlank(primary.TidalId, fallback.TidalId, keyIds.TidalId),
            FirstNonBlank(primary.QobuzId, fallback.QobuzId, keyIds.QobuzId),
            FirstNonBlank(primary.AmazonId, fallback.AmazonId, keyIds.AmazonId));
    }

    /// <summary>
    /// Priority of a canonical key's ID kind (lower is stronger), matching the order in
    /// <see cref="BuildPlaylistWatchMissingCanonicalKey"/>: ISRC strongest, then Deezer,
    /// Spotify, Apple, Tidal, Qobuz, Amazon, and finally the source-scoped fallback.
    /// </summary>
    internal static int PlaylistWatchMissingCanonicalKeyRank(string? canonicalKey)
    {
        if (string.IsNullOrWhiteSpace(canonicalKey))
        {
            return int.MaxValue;
        }

        var separator = canonicalKey.IndexOf(':');
        var prefix = separator > 0 ? canonicalKey[..separator] : canonicalKey;
        return prefix.Trim().ToLowerInvariant() switch
        {
            "isrc" => 0,
            "deezer" => 1,
            "spotify" => 2,
            "apple" => 3,
            "tidal" => 4,
            "qobuz" => 5,
            "amazon" => 6,
            "src" => 7,
            _ => 8
        };
    }

    /// <summary>
    /// Picks the stronger of an existing canonical key and a freshly merged candidate.
    /// A weaker candidate never downgrades a stronger existing key; between equal-strength
    /// strong keys the freshly merged candidate wins (a corrected ID), while an existing
    /// weak <c>src:</c> placeholder is kept stable against an equally weak candidate.
    /// </summary>
    internal static string ChooseStrongerPlaylistWatchMissingCanonicalKey(string? existingKey, string candidateKey)
    {
        if (string.IsNullOrWhiteSpace(existingKey))
        {
            return candidateKey;
        }

        if (string.IsNullOrWhiteSpace(candidateKey))
        {
            return existingKey;
        }

        var existingRank = PlaylistWatchMissingCanonicalKeyRank(existingKey);
        var candidateRank = PlaylistWatchMissingCanonicalKeyRank(candidateKey);
        if (existingRank < candidateRank)
        {
            return existingKey;
        }

        if (candidateRank < existingRank)
        {
            return candidateKey;
        }

        return existingKey.StartsWith("src:", StringComparison.OrdinalIgnoreCase)
            ? existingKey
            : candidateKey;
    }

    private static string? FirstNonBlank(params string?[] values)
        => values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));

    private static PlaylistWatchMissingIdentityIds ParsePlaylistWatchMissingCanonicalKeyIds(string? canonicalKey)
    {
        var empty = new PlaylistWatchMissingIdentityIds(null, null, null, null, null, null, null);
        if (string.IsNullOrWhiteSpace(canonicalKey))
        {
            return empty;
        }

        var separator = canonicalKey.IndexOf(':');
        if (separator <= 0 || separator == canonicalKey.Length - 1)
        {
            return empty;
        }

        var prefix = canonicalKey[..separator].Trim().ToLowerInvariant();
        var value = canonicalKey[(separator + 1)..].Trim();
        if (value.Length == 0)
        {
            return empty;
        }

        return prefix switch
        {
            "isrc" => empty with { Isrc = value },
            "deezer" => empty with { DeezerId = value },
            "spotify" => empty with { SpotifyId = value },
            "apple" => empty with { AppleId = value },
            "tidal" => empty with { TidalId = value },
            "qobuz" => empty with { QobuzId = value },
            "amazon" => empty with { AmazonId = value },
            _ => empty
        };
    }

    internal static bool PlaylistWatchMissingIdentityJsonHasCatalogId(string? identityResolutionJson)
    {
        var identity = ParsePlaylistWatchMissingIdentityIds(identityResolutionJson);
        return !string.IsNullOrWhiteSpace(identity.DeezerId)
            || !string.IsNullOrWhiteSpace(identity.SpotifyId)
            || !string.IsNullOrWhiteSpace(identity.AppleId)
            || !string.IsNullOrWhiteSpace(identity.TidalId)
            || !string.IsNullOrWhiteSpace(identity.QobuzId)
            || !string.IsNullOrWhiteSpace(identity.AmazonId);
    }

    private static string? NormalizeCanonicalIsrc(string? isrc)
    {
        if (string.IsNullOrWhiteSpace(isrc))
        {
            return null;
        }

        var normalized = isrc.Trim().Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        return normalized.Length == 0 ? null : normalized;
    }

    internal sealed record PlaylistWatchMissingIdentityIds(
        string? Isrc,
        string? DeezerId,
        string? SpotifyId,
        string? AppleId,
        string? TidalId,
        string? QobuzId,
        string? AmazonId);

    internal static PlaylistWatchMissingIdentityIds ParsePlaylistWatchMissingIdentityIds(string? identityResolutionJson)
    {
        var empty = new PlaylistWatchMissingIdentityIds(null, null, null, null, null, null, null);
        if (string.IsNullOrWhiteSpace(identityResolutionJson))
        {
            return empty;
        }

        try
        {
            using var document = JsonDocument.Parse(identityResolutionJson);
            string? Get(string name)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                        && property.Value.ValueKind == JsonValueKind.String)
                    {
                        var value = property.Value.GetString()?.Trim();
                        return string.IsNullOrWhiteSpace(value) ? null : value;
                    }
                }

                return null;
            }

            return new PlaylistWatchMissingIdentityIds(
                Get("Isrc"), Get("DeezerId"), Get("SpotifyId"), Get("AppleId"),
                Get("TidalId"), Get("QobuzId"), Get("AmazonId"));
        }
        catch (JsonException)
        {
            return empty;
        }
    }

    internal static int PlaylistWatchMissingStatusPrecedence(string? status)
        => (status ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "queued" => 0,
            "resolved" => 1,
            "missing" => 2,
            "failed" => 3,
            "unavailable" => 4,
            "blocked" => 5,
            "unmapped" => 6,
            "review" => 7,
            _ => 8
        };

    /// <summary>
    /// Collapses the per-playlist missing ledger into one shared record per recording.
    /// Rows sharing a canonical key keep the highest-priority playlist's row as owner
    /// (sync_priority, then newest playlist, then track position); every collapsed row
    /// becomes a membership of the owner. Status merges by precedence so in-flight or
    /// already-resolved work is never lost. Idempotent: a run with no duplicate keys
    /// only backfills canonical keys and self-memberships.
    /// </summary>
    private static async Task MigratePlaylistWatchMissingTracksToSharedRecordsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        const string membershipTable = "playlist_watch_missing_membership";
        if (!await TableExistsAsync(connection, PlaylistWatchMissingTrackTable, cancellationToken)
            || !await TableExistsAsync(connection, membershipTable, cancellationToken))
        {
            return;
        }

        var rows = new List<LegacyMissingRow>();
        await using (var read = new SqliteCommand(@"
SELECT m.id, m.source, m.source_id, m.track_source_id, m.isrc, m.deezer_id, m.status,
       m.queue_uuid, m.last_error, m.retry_after_utc, m.mapping_status,
       m.identity_resolution_json, m.identity_resolved_at_utc, m.release_identity,
       m.source_position, COALESCE(p.sync_priority, 0) AS sync_priority, p.created_at AS playlist_created_at
FROM playlist_watch_missing_track m
LEFT JOIN playlist_watchlist p
  ON p.source = m.source AND p.source_id = m.source_id;", connection))
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                string? GetText(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
                rows.Add(new LegacyMissingRow(
                    reader.GetInt64(0),
                    GetText(1) ?? string.Empty,
                    GetText(2) ?? string.Empty,
                    GetText(3) ?? string.Empty,
                    GetText(4),
                    GetText(5),
                    (GetText(6) ?? "missing").Trim().ToLowerInvariant(),
                    GetText(7),
                    GetText(8),
                    GetText(9),
                    GetText(10),
                    GetText(11),
                    GetText(12),
                    GetText(13),
                    reader.IsDBNull(14) ? null : reader.GetInt32(14),
                    reader.IsDBNull(15) ? 0 : reader.GetInt32(15),
                    GetText(16)));
            }
        }

        if (rows.Count == 0)
        {
            return;
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        foreach (var group in rows.GroupBy(
                     row => BuildPlaylistWatchMissingCanonicalKeyFromRow(
                         row.Source, row.TrackSourceId, row.Isrc, row.DeezerId, row.IdentityResolutionJson),
                     StringComparer.OrdinalIgnoreCase))
        {
            var ordered = group
                .OrderBy(static row => row.SyncPriority <= 0 ? int.MaxValue : row.SyncPriority)
                .ThenByDescending(static row => row.PlaylistCreatedAt, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static row => row.SourcePosition ?? int.MaxValue)
                .ThenBy(static row => row.Id)
                .ToList();
            var owner = ordered[0];
            var winner = group
                .OrderBy(static row => PlaylistWatchMissingStatusPrecedence(row.Status))
                .ThenBy(row => row.Id == owner.Id ? 0 : 1)
                .ThenBy(row => ordered.IndexOf(row))
                .First();
            var mergedStatus = winner.Status;
            var identitySource = ordered.Concat(group)
                .FirstOrDefault(static row => PlaylistWatchMissingIdentityJsonHasCatalogId(row.IdentityResolutionJson))
                ?? owner;
            var identity = ParsePlaylistWatchMissingIdentityIds(identitySource.IdentityResolutionJson);
            string? mergedQueueUuid = null;
            if (mergedStatus is "queued" or "failed")
            {
                mergedQueueUuid = ordered.Concat(group)
                    .Select(static row => row.QueueUuid)
                    .FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));
            }

            await using (var update = new SqliteCommand(@"
UPDATE playlist_watch_missing_track
SET canonical_key=@canonicalKey,
    status=@status,
    queue_uuid=@queueUuid,
    last_error=@lastError,
    retry_after_utc=@retryAfterUtc,
    mapping_status=@mappingStatus,
    identity_resolution_json=@identityResolutionJson,
    identity_resolved_at_utc=@identityResolvedAtUtc,
    release_identity=@releaseIdentity,
    isrc=@isrc,
    deezer_id=@deezerId,
    updated_at=CURRENT_TIMESTAMP
WHERE id=@id;", connection, transaction))
            {
                update.Parameters.AddWithValue("canonicalKey", group.Key);
                update.Parameters.AddWithValue("status", mergedStatus);
                update.Parameters.AddWithValue("queueUuid", (object?)mergedQueueUuid ?? DBNull.Value);
                update.Parameters.AddWithValue("lastError", (object?)winner.LastError ?? DBNull.Value);
                update.Parameters.AddWithValue("retryAfterUtc", (object?)winner.RetryAfterUtc ?? DBNull.Value);
                update.Parameters.AddWithValue("mappingStatus", (object?)(mergedStatus == "unmapped" ? "unmapped" : winner.MappingStatus ?? owner.MappingStatus) ?? DBNull.Value);
                update.Parameters.AddWithValue("identityResolutionJson", (object?)identitySource.IdentityResolutionJson ?? DBNull.Value);
                update.Parameters.AddWithValue("identityResolvedAtUtc", (object?)identitySource.IdentityResolvedAtUtc ?? DBNull.Value);
                update.Parameters.AddWithValue("releaseIdentity", (object?)(owner.ReleaseIdentity ?? winner.ReleaseIdentity ?? group.Select(static row => row.ReleaseIdentity).FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))) ?? DBNull.Value);
                update.Parameters.AddWithValue("isrc", (object?)(owner.Isrc ?? winner.Isrc ?? identity.Isrc) ?? DBNull.Value);
                update.Parameters.AddWithValue("deezerId", (object?)(owner.DeezerId ?? winner.DeezerId ?? identity.DeezerId) ?? DBNull.Value);
                update.Parameters.AddWithValue("id", owner.Id);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            // Free member tuples still linked to loser rows from a partial earlier run;
            // the unique member index would otherwise make the INSERT OR IGNORE below
            // silently skip them and lose the membership when the loser is deleted.
            foreach (var loser in group.Where(row => row.Id != owner.Id))
            {
                await using var freeMemberships = new SqliteCommand(
                    "DELETE FROM playlist_watch_missing_membership WHERE missing_id=@loserId;", connection, transaction);
                freeMemberships.Parameters.AddWithValue("loserId", loser.Id);
                await freeMemberships.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var row in group)
            {
                await using var membership = new SqliteCommand(@"
INSERT OR IGNORE INTO playlist_watch_missing_membership (missing_id, source, source_id, track_source_id, source_position)
VALUES (@missingId, @source, @sourceId, @trackSourceId, @sourcePosition);", connection, transaction);
                membership.Parameters.AddWithValue("missingId", owner.Id);
                membership.Parameters.AddWithValue("source", row.Source);
                membership.Parameters.AddWithValue("sourceId", row.SourceId);
                membership.Parameters.AddWithValue("trackSourceId", row.TrackSourceId);
                membership.Parameters.AddWithValue("sourcePosition", (object?)row.SourcePosition ?? DBNull.Value);
                await membership.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var loser in group.Where(row => row.Id != owner.Id))
            {
                await using var deleteLoser = new SqliteCommand(
                    "DELETE FROM playlist_watch_missing_track WHERE id=@id;", connection, transaction);
                deleteLoser.Parameters.AddWithValue("id", loser.Id);
                await deleteLoser.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await using (var backfill = new SqliteCommand(@"
INSERT OR IGNORE INTO playlist_watch_missing_membership (missing_id, source, source_id, track_source_id, source_position)
SELECT m.id, m.source, m.source_id, m.track_source_id, m.source_position
FROM playlist_watch_missing_track m
WHERE NOT EXISTS (SELECT 1 FROM playlist_watch_missing_membership mm WHERE mm.missing_id = m.id);", connection, transaction))
        {
            await backfill.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var orphans = new SqliteCommand(@"
DELETE FROM playlist_watch_missing_membership
WHERE missing_id NOT IN (SELECT id FROM playlist_watch_missing_track);", connection, transaction))
        {
            await orphans.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        try
        {
            await using var index = new SqliteCommand(@"
CREATE UNIQUE INDEX IF NOT EXISTS ux_playlist_watch_missing_track_canonical
ON playlist_watch_missing_track(canonical_key)
WHERE canonical_key IS NOT NULL AND trim(canonical_key) <> '';", connection);
            await index.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException)
        {
            // Duplicate canonical keys remain (should not happen after the collapse above);
            // the read/write paths still dedupe by canonical lookup, so startup continues
            // without the unique index rather than failing to boot.
        }
    }

    private sealed record LegacyMissingRow(
        long Id,
        string Source,
        string SourceId,
        string TrackSourceId,
        string? Isrc,
        string? DeezerId,
        string Status,
        string? QueueUuid,
        string? LastError,
        string? RetryAfterUtc,
        string? MappingStatus,
        string? IdentityResolutionJson,
        string? IdentityResolvedAtUtc,
        string? ReleaseIdentity,
        int? SourcePosition,
        int SyncPriority,
        string? PlaylistCreatedAt);

    private static async Task MigrateAndDropWatchlistSharedIdentityAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        const string legacyTable = "watchlist_shared_identity";
        if (!await TableExistsAsync(connection, legacyTable, cancellationToken))
        {
            return;
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var migrate = new SqliteCommand(@"
INSERT INTO media_server_track_metadata (track_id,service,target_item_id,file_path,updated_at_utc)
SELECT local_track_id,lower(trim(target_service)),trim(target_item_id),NULL,COALESCE(updated_at,CURRENT_TIMESTAMP)
FROM watchlist_shared_identity
WHERE lower(status)='resolved'
  AND target_item_id IS NOT NULL
  AND trim(target_item_id)<>''
ON CONFLICT(track_id,service) DO UPDATE SET
    target_item_id=excluded.target_item_id,
    updated_at_utc=excluded.updated_at_utc;", connection, transaction))
        {
            await migrate.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var drop = new SqliteCommand(
                         "DROP TABLE watchlist_shared_identity;",
                         connection,
                         transaction))
        {
            await drop.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task MigrateSourceMappingTablesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await CopySourceMappingAsync(connection, "artist_external", "artist_source", ArtistIdColumn, cancellationToken);
        await CopySourceMappingAsync(connection, "album_external", "album_source", AlbumIdColumn, cancellationToken);
        await CopySourceMappingAsync(connection, "track_external", "track_source", "track_id", cancellationToken);
    }

    private static async Task CopySourceMappingAsync(
        SqliteConnection connection,
        string legacyTable,
        string newTable,
        string idColumn,
        CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, legacyTable, cancellationToken)
            || !await TableExistsAsync(connection, newTable, cancellationToken))
        {
            return;
        }

        var legacyHasSourceId = await ColumnExistsAsync(connection, legacyTable, SourceIdColumn, cancellationToken);
        var sql = ResolveCopySourceMappingSql(legacyTable, newTable, idColumn, legacyHasSourceId);
        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MigrateLibrarySettingsSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, LibrarySettingsTable, cancellationToken))
        {
            return;
        }

        await EnsureColumnAsync(connection, LibrarySettingsTable, "live_preview_ingest", $"{IntegerType} NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, LibrarySettingsTable, "enable_signal_analysis", $"{IntegerType} NOT NULL DEFAULT 0", cancellationToken);

        var columns = await GetTableColumnsAsync(connection, LibrarySettingsTable, cancellationToken);
        var hasLegacyColumns = columns.Contains("fuzzy_threshold") || columns.Contains("include_all_folders");
        if (!hasLegacyColumns)
        {
            return;
        }

        var preserveCreatedAt = columns.Contains(CreatedAtColumn);
        var preserveUpdatedAt = columns.Contains(UpdatedAtColumn);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        const string dropTempSql = "DROP TABLE IF EXISTS library_settings_migrated;";
        await using (var dropTempCommand = new SqliteCommand(dropTempSql, connection, transaction))
        {
            await dropTempCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        const string createTempSql = @"
CREATE TABLE library_settings_migrated (
    id SMALLINT PRIMARY KEY DEFAULT 1,
    live_preview_ingest INTEGER NOT NULL DEFAULT FALSE,
    enable_signal_analysis INTEGER NOT NULL DEFAULT FALSE,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);";
        await using (var createTempCommand = new SqliteCommand(createTempSql, connection, transaction))
        {
            await createTempCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        var copySql = ResolveLibrarySettingsCopySql(preserveCreatedAt, preserveUpdatedAt);
        await using (var copyCommand = new SqliteCommand(copySql, connection, transaction))
        {
            await copyCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        const string ensureRowSql = "INSERT INTO library_settings_migrated (id) VALUES (1) ON CONFLICT(id) DO NOTHING;";
        await using (var ensureRowCommand = new SqliteCommand(ensureRowSql, connection, transaction))
        {
            await ensureRowCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        const string dropOldSql = "DROP TABLE library_settings;";
        await using (var dropOldCommand = new SqliteCommand(dropOldSql, connection, transaction))
        {
            await dropOldCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        const string renameSql = "ALTER TABLE library_settings_migrated RENAME TO library_settings;";
        await using (var renameCommand = new SqliteCommand(renameSql, connection, transaction))
        {
            await renameCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task ApplyWatchlistReliabilityRepairAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using (var check = new SqliteCommand(
                         "SELECT 1 FROM app_schema_migration WHERE migration_id=@migrationId LIMIT 1;",
                         connection))
        {
            check.Parameters.AddWithValue("migrationId", WatchlistReliabilityRepairMigrationId);
            if (await check.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return;
            }
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using (var clearFalseUnavailable = new SqliteCommand(@"
UPDATE playlist_watch_track
SET status='pending',
    unavailable_reason=NULL,
    unavailable_since_utc=NULL,
    unavailable_last_checked_utc=NULL,
    unavailable_next_retry_utc=NULL,
    unavailable_settings_fingerprint=NULL,
    updated_at=strftime('%Y-%m-%d %H:%M:%f', 'now'),
    version=version + 1
WHERE lower(status)='unavailable'
  AND EXISTS (
      SELECT 1 FROM playlist_track_candidate_cache cache
      WHERE cache.source=playlist_watch_track.source
        AND cache.source_id=playlist_watch_track.source_id
        AND (cache.schema_version < 2 OR cache.is_complete=0)
  );", connection, transaction))
        {
            await clearFalseUnavailable.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var resetParserBackoff = new SqliteCommand(@"
UPDATE playlist_watch_state
SET last_run_status='pending',
    last_run_message='Deployment repair reset a parser-generated Watchlist backoff.',
    next_attempt_utc=NULL,
    consecutive_failures=0,
    current_phase='pending',
    heartbeat_utc=CURRENT_TIMESTAMP,
    deadline_utc=NULL,
    updated_at=CURRENT_TIMESTAMP
WHERE lower(COALESCE(last_run_status,''))='backoff'
  AND lower(COALESCE(last_run_message,'')) LIKE '%watchlist history status%';", connection, transaction))
        {
            await resetParserBackoff.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var enqueueGlobal = new SqliteCommand(@"
INSERT INTO watchlist_reconciliation_request (
    kind,source,identifier,status,attempt_count,next_attempt_utc,created_at,updated_at)
SELECT 'all','','','pending',0,CURRENT_TIMESTAMP,CURRENT_TIMESTAMP,CURRENT_TIMESTAMP
WHERE EXISTS (SELECT 1 FROM playlist_watchlist)
   OR EXISTS (SELECT 1 FROM artist_watchlist)
ON CONFLICT(kind,source,identifier) DO UPDATE SET
    status='pending',attempt_count=0,next_attempt_utc=CURRENT_TIMESTAMP,
    lease_owner=NULL,lease_until_utc=NULL,last_error=NULL,updated_at=CURRENT_TIMESTAMP;", connection, transaction))
        {
            await enqueueGlobal.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var marker = new SqliteCommand(@"
INSERT INTO app_schema_migration (migration_id,completed_at_utc)
VALUES (@migrationId,@completedAtUtc);", connection, transaction))
        {
            marker.Parameters.AddWithValue("migrationId", WatchlistReliabilityRepairMigrationId);
            marker.Parameters.AddWithValue("completedAtUtc", DateTimeOffset.UtcNow.ToString("O"));
            await marker.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static string ResolveCreateIndexSql(string indexName, string table, string column, bool unique)
    {
        if (!KnownIndexDefinitions.TryGetValue(indexName, out var definition)
            || !string.Equals(definition.Table, table, StringComparison.Ordinal)
            || !string.Equals(definition.Column, column, StringComparison.Ordinal)
            || definition.Unique != unique)
        {
            throw new InvalidOperationException(
                $"Unsupported index migration: name='{indexName}' table='{table}' column='{column}' unique={unique}.");
        }

        var uniqueSql = unique ? "UNIQUE " : string.Empty;
        return $"CREATE {uniqueSql}INDEX IF NOT EXISTS {indexName} ON {table} ({column});";
    }

    private static string ResolveLibrarySettingsCopySql(bool preserveCreatedAt, bool preserveUpdatedAt)
    {
        if (preserveCreatedAt && preserveUpdatedAt)
        {
            return @"
INSERT INTO library_settings_migrated (id, live_preview_ingest, enable_signal_analysis, created_at, updated_at)
SELECT COALESCE(id, 1),
       COALESCE(live_preview_ingest, 0),
       COALESCE(enable_signal_analysis, 0),
       COALESCE(created_at, CURRENT_TIMESTAMP),
       COALESCE(updated_at, CURRENT_TIMESTAMP)
FROM library_settings;";
        }

        if (preserveCreatedAt)
        {
            return @"
INSERT INTO library_settings_migrated (id, live_preview_ingest, enable_signal_analysis, created_at, updated_at)
SELECT COALESCE(id, 1),
       COALESCE(live_preview_ingest, 0),
       COALESCE(enable_signal_analysis, 0),
       COALESCE(created_at, CURRENT_TIMESTAMP),
       CURRENT_TIMESTAMP
FROM library_settings;";
        }

        if (preserveUpdatedAt)
        {
            return @"
INSERT INTO library_settings_migrated (id, live_preview_ingest, enable_signal_analysis, created_at, updated_at)
SELECT COALESCE(id, 1),
       COALESCE(live_preview_ingest, 0),
       COALESCE(enable_signal_analysis, 0),
       CURRENT_TIMESTAMP,
       COALESCE(updated_at, CURRENT_TIMESTAMP)
FROM library_settings;";
        }

        return @"
INSERT INTO library_settings_migrated (id, live_preview_ingest, enable_signal_analysis, created_at, updated_at)
SELECT COALESCE(id, 1),
       COALESCE(live_preview_ingest, 0),
       COALESCE(enable_signal_analysis, 0),
       CURRENT_TIMESTAMP,
       CURRENT_TIMESTAMP
FROM library_settings;";
    }

    private static string ResolveBackfillLegacySql(string table, string column, string legacyColumn)
    {
        if (!IsSupportedLegacyBackfillTable(table)
            || !string.Equals(column, SourceIdColumn, StringComparison.Ordinal)
            || !string.Equals(legacyColumn, ExternalIdColumn, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Unsupported legacy backfill migration: table='{table}', column='{column}', legacy='{legacyColumn}'.");
        }

        return BuildBackfillLegacySql(table, column, legacyColumn);
    }

    private static string ResolveCopySourceMappingSql(string legacyTable, string newTable, string idColumn, bool legacyHasSourceId)
    {
        if (!IsSupportedSourceMappingMigration(legacyTable, newTable, idColumn))
        {
            throw new InvalidOperationException(
                $"Unsupported source mapping migration: legacy='{legacyTable}', new='{newTable}', id='{idColumn}', hasSourceId={legacyHasSourceId}.");
        }

        var sourceValueColumn = legacyHasSourceId ? SourceIdColumn : ExternalIdColumn;
        return BuildCopySourceMappingSql(legacyTable, newTable, idColumn, sourceValueColumn);
    }

    private static bool IsSupportedLegacyBackfillTable(string table)
        => table is PlaylistWatchlistTable
            or PlaylistWatchPreferencesTable
            or PlaylistWatchStateTable
            or PlaylistWatchTrackTable
            or PlaylistWatchIgnoreTable
            or WatchlistHistoryTable;

    private static string BuildBackfillLegacySql(string table, string sourceColumn, string legacyColumn) => $@"
UPDATE {table}
SET {sourceColumn} = {legacyColumn}
WHERE ({sourceColumn} IS NULL OR {sourceColumn} = '')
  AND {legacyColumn} IS NOT NULL
  AND {legacyColumn} <> '';";

    private static bool IsSupportedSourceMappingMigration(string legacyTable, string newTable, string idColumn)
        => (legacyTable, newTable, idColumn) is
            ("artist_external", "artist_source", ArtistIdColumn)
            or ("album_external", "album_source", AlbumIdColumn)
            or ("track_external", "track_source", "track_id");

    private static string BuildCopySourceMappingSql(
        string legacyTable,
        string newTable,
        string idColumn,
        string sourceValueColumn) => $@"
INSERT OR IGNORE INTO {newTable} ({idColumn}, source, {SourceIdColumn})
SELECT {idColumn}, source, {sourceValueColumn}
FROM {legacyTable}
WHERE {sourceValueColumn} IS NOT NULL AND {sourceValueColumn} <> '';";

    private static async Task<bool> ColumnExistsAsync(
        SqliteConnection connection,
        string table,
        string column,
        CancellationToken cancellationToken)
        => await SqliteSchemaUtils.ColumnExistsAsync(connection, table, column, cancellationToken);

    private static async Task<HashSet<string>> GetTableColumnsAsync(
        SqliteConnection connection,
        string table,
        CancellationToken cancellationToken)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const string sql = "SELECT name FROM pragma_table_info(@tableName);";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("@tableName", table);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!await reader.IsDBNullAsync(0, cancellationToken))
            {
                columns.Add(reader.GetString(0));
            }
        }

        return columns;
    }

    private static async Task BackfillAudioFileRelativePathsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        const string selectSql = @"
SELECT af.id,
       af.path,
       f.root_path
FROM audio_file af
JOIN folder f ON f.id = af.folder_id
WHERE af.relative_path IS NULL OR af.relative_path = '';";

        await using var select = new SqliteCommand(selectSql, connection);
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        var updates = new List<(long Id, string RelativePath)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetInt64(0);
            var fullPath = await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetString(1);
            var root = await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetString(2);
            if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            var relative = TryComputeRelativePath(root, fullPath);
            if (string.IsNullOrWhiteSpace(relative))
            {
                continue;
            }

            updates.Add((id, relative));
        }

        await reader.DisposeAsync();
        if (updates.Count == 0)
        {
            return;
        }

        const string updateSql = "UPDATE audio_file SET relative_path = @relative WHERE id = @id;";
        await using var update = new SqliteCommand(updateSql, connection);
        var idParam = update.CreateParameter();
        idParam.ParameterName = "id";
        update.Parameters.Add(idParam);
        var relParam = update.CreateParameter();
        relParam.ParameterName = "relative";
        update.Parameters.Add(relParam);

        foreach (var row in updates)
        {
            idParam.Value = row.Id;
            relParam.Value = row.RelativePath;
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task NormalizeWatchlistKeysAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // Deduplicate by canonical source/source_id (or source/source_id/track_source_id) before normalization
        // to avoid unique/primary key conflicts during updates.
        await ExecuteIfTableExistsAsync(connection, PlaylistWatchlistTable, @"
DELETE FROM playlist_watchlist
WHERE id NOT IN (
    SELECT MAX(id)
    FROM playlist_watchlist
    GROUP BY LOWER(TRIM(source)), TRIM(source_id)
);", cancellationToken);

        await ExecuteIfTableExistsAsync(connection, PlaylistWatchPreferencesTable, @"
DELETE FROM playlist_watch_preferences
WHERE rowid NOT IN (
    SELECT MAX(rowid)
    FROM playlist_watch_preferences
    GROUP BY LOWER(TRIM(source)), TRIM(source_id)
);", cancellationToken);

        await ExecuteIfTableExistsAsync(connection, PlaylistWatchStateTable, @"
DELETE FROM playlist_watch_state
WHERE rowid NOT IN (
    SELECT MAX(rowid)
    FROM playlist_watch_state
    GROUP BY LOWER(TRIM(source)), TRIM(source_id)
);", cancellationToken);

        await ExecuteIfTableExistsAsync(connection, "playlist_track_candidate_cache", @"
DELETE FROM playlist_track_candidate_cache
WHERE rowid NOT IN (
    SELECT MAX(rowid)
    FROM playlist_track_candidate_cache
    GROUP BY LOWER(TRIM(source)), TRIM(source_id)
);", cancellationToken);

        await ExecuteIfTableExistsAsync(connection, PlaylistWatchTrackTable, @"
DELETE FROM playlist_watch_track
WHERE rowid NOT IN (
    SELECT MAX(rowid)
    FROM playlist_watch_track
    GROUP BY LOWER(TRIM(source)), TRIM(source_id), TRIM(track_source_id)
);", cancellationToken);

        await ExecuteIfTableExistsAsync(connection, PlaylistWatchDownloadClaimTable, @"
DELETE FROM playlist_watch_download_claim
WHERE rowid NOT IN (
    SELECT MAX(rowid)
    FROM playlist_watch_download_claim
    GROUP BY LOWER(TRIM(source)), TRIM(source_id), TRIM(track_source_id), TRIM(queue_uuid)
);", cancellationToken);

        await ExecuteIfTableExistsAsync(connection, PlaylistWatchIgnoreTable, @"
DELETE FROM playlist_watch_ignore
WHERE rowid NOT IN (
    SELECT MAX(rowid)
    FROM playlist_watch_ignore
    GROUP BY LOWER(TRIM(source)), TRIM(source_id), TRIM(track_source_id)
);", cancellationToken);

        await ExecuteIfTableExistsAsync(connection, PlaylistWatchlistTable, @"
UPDATE playlist_watchlist
SET source = LOWER(TRIM(source)),
    source_id = TRIM(source_id)
WHERE source <> LOWER(TRIM(source))
   OR source_id <> TRIM(source_id);", cancellationToken);

        await ExecuteIfTableExistsAsync(connection, PlaylistWatchPreferencesTable, @"
UPDATE playlist_watch_preferences
SET source = LOWER(TRIM(source)),
    source_id = TRIM(source_id)
WHERE source <> LOWER(TRIM(source))
   OR source_id <> TRIM(source_id);", cancellationToken);

        await ExecuteIfTableExistsAsync(connection, PlaylistWatchStateTable, @"
UPDATE playlist_watch_state
SET source = LOWER(TRIM(source)),
    source_id = TRIM(source_id)
WHERE source <> LOWER(TRIM(source))
   OR source_id <> TRIM(source_id);", cancellationToken);

        await ExecuteIfTableExistsAsync(connection, "playlist_track_candidate_cache", @"
UPDATE playlist_track_candidate_cache
SET source = LOWER(TRIM(source)),
    source_id = TRIM(source_id)
WHERE source <> LOWER(TRIM(source))
   OR source_id <> TRIM(source_id);", cancellationToken);

        await ExecuteIfTableExistsAsync(connection, PlaylistWatchTrackTable, @"
UPDATE playlist_watch_track
SET source = LOWER(TRIM(source)),
    source_id = TRIM(source_id),
    track_source_id = TRIM(track_source_id)
WHERE source <> LOWER(TRIM(source))
   OR source_id <> TRIM(source_id)
   OR track_source_id <> TRIM(track_source_id);", cancellationToken);

        await ExecuteIfTableExistsAsync(connection, PlaylistWatchDownloadClaimTable, @"
UPDATE playlist_watch_download_claim
SET source = LOWER(TRIM(source)),
    source_id = TRIM(source_id),
    track_source_id = TRIM(track_source_id),
    queue_uuid = TRIM(queue_uuid)
WHERE source <> LOWER(TRIM(source))
   OR source_id <> TRIM(source_id)
   OR track_source_id <> TRIM(track_source_id)
   OR queue_uuid <> TRIM(queue_uuid);", cancellationToken);

        await ExecuteIfTableExistsAsync(connection, PlaylistWatchIgnoreTable, @"
UPDATE playlist_watch_ignore
SET source = LOWER(TRIM(source)),
    source_id = TRIM(source_id),
    track_source_id = TRIM(track_source_id)
WHERE source <> LOWER(TRIM(source))
   OR source_id <> TRIM(source_id)
   OR track_source_id <> TRIM(track_source_id);", cancellationToken);

        await ExecuteIfTableExistsAsync(connection, WatchlistHistoryTable, @"
UPDATE watchlist_history
SET source = LOWER(TRIM(source)),
    source_id = TRIM(source_id)
WHERE source <> LOWER(TRIM(source))
   OR source_id <> TRIM(source_id);", cancellationToken);

        await ExecuteIfTableExistsAsync(connection, ArtistWatchlistTable, @"
UPDATE artist_watchlist
SET spotify_id = TRIM(spotify_id),
    deezer_id = TRIM(deezer_id)
WHERE (spotify_id IS NOT NULL AND spotify_id <> TRIM(spotify_id))
   OR (deezer_id IS NOT NULL AND deezer_id <> TRIM(deezer_id));", cancellationToken);
    }

    private static async Task ExecuteIfTableExistsAsync(
        SqliteConnection connection,
        string table,
        string sql,
        CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, table, cancellationToken))
        {
            return;
        }

        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task BackfillPlaylistWatchlistPrioritiesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        const string sql = @"
WITH ordered AS (
    SELECT id,
           ROW_NUMBER() OVER (ORDER BY created_at DESC, id DESC)
               + COALESCE((SELECT MAX(sync_priority) FROM playlist_watchlist WHERE sync_priority > 0), 0) AS priority
    FROM playlist_watchlist
    WHERE sync_priority IS NULL OR sync_priority <= 0
)
UPDATE playlist_watchlist
SET sync_priority = (
    SELECT priority
    FROM ordered
    WHERE ordered.id = playlist_watchlist.id
)
WHERE id IN (SELECT id FROM ordered);";
        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task BackfillAudioFileVariantsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        const string atmosCodecPredicate = @"
(
    LOWER(COALESCE(codec, '')) LIKE '%ec-3%'
    OR LOWER(COALESCE(codec, '')) LIKE '%eac3%'
    OR LOWER(COALESCE(codec, '')) LIKE '%ac-3%'
    OR LOWER(COALESCE(codec, '')) LIKE '%ac3%'
    OR LOWER(COALESCE(codec, '')) LIKE '%truehd%'
    OR LOWER(COALESCE(codec, '')) LIKE '%mlp%'
    OR LOWER(COALESCE(extension, '')) IN ('.ec3', '.ac3', '.mlp')
)";
        const string atmosPathPredicate = @"
(
    LOWER(REPLACE(COALESCE(path, ''), '\', '/')) LIKE '%/atmos/%'
    OR LOWER(REPLACE(COALESCE(path, ''), '\', '/')) LIKE '%/dolby atmos/%'
    OR LOWER(REPLACE(COALESCE(path, ''), '\', '/')) LIKE '%/spatial/%'
    OR LOWER(COALESCE(path, '')) LIKE '%atmos%'
)";
        const string sql = @"
UPDATE audio_file
SET audio_variant = CASE
    WHEN (
        LOWER(COALESCE(codec, '')) LIKE '%dolby atmos%'
        OR LOWER(COALESCE(codec, '')) LIKE '%joc%'
        OR LOWER(COALESCE(codec, '')) LIKE '%atmos%'
    ) THEN 'atmos'
    WHEN (
        " + atmosCodecPredicate + @"
        AND channels IS NOT NULL
        AND channels > 2
    ) THEN 'atmos'
    WHEN (
        " + atmosPathPredicate + @"
        AND (
            (channels IS NOT NULL AND channels > 2)
            OR " + atmosCodecPredicate + @"
        )
    ) THEN 'atmos'
    ELSE 'stereo'
END
WHERE audio_variant IS NULL OR TRIM(audio_variant) = '';";

        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task BackfillAudioFileAtmosQualityRanksAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        const string sql = @"
UPDATE audio_file
SET quality_rank = 5
WHERE LOWER(TRIM(COALESCE(audio_variant, ''))) = 'atmos'
  AND COALESCE(quality_rank, 0) < 5;";

        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string? TryComputeRelativePath(string rootPath, string fullPath)
    {
        try
        {
            var rootFull = Path.GetFullPath(rootPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fileFull = Path.GetFullPath(fullPath);
            if (!fileFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var relative = Path.GetRelativePath(rootFull, fileFull);
            if (relative.StartsWith(".."))
            {
                return null;
            }

            return relative.Replace('\\', '/');
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

}
