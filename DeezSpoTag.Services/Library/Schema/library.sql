CREATE TABLE IF NOT EXISTS artist (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT NOT NULL,
    sort_name TEXT,
    preferred_image_path TEXT,
    preferred_background_path TEXT,
    apple_biography TEXT,
    apple_biography_checked_at TEXT,
    lastfm_images_checked_at TEXT,
    deezer_id TEXT,
    metadata_json TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS album (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    artist_id BIGINT NOT NULL REFERENCES artist(id) ON DELETE CASCADE,
    title TEXT NOT NULL,
    release_date DATE,
    preferred_cover_path TEXT,
    has_animated_artwork INTEGER NOT NULL DEFAULT 0,
    deezer_id TEXT,
    metadata_json TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS track (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    album_id BIGINT NOT NULL REFERENCES album(id) ON DELETE CASCADE,
    title TEXT NOT NULL,
    duration_ms INTEGER,
    disc INTEGER,
    track_no INTEGER,
    lyrics_status TEXT,
    lyrics_type TEXT,
    deezer_id TEXT,
    tag_title TEXT,
    tag_artist TEXT,
    tag_album TEXT,
    tag_album_artist TEXT,
    tag_version TEXT,
    tag_label TEXT,
    tag_catalog_number TEXT,
    tag_bpm INTEGER,
    tag_key TEXT,
    tag_track_total INTEGER,
    tag_duration_ms INTEGER,
    tag_year INTEGER,
    tag_track_no INTEGER,
    tag_disc INTEGER,
    tag_genre TEXT,
    tag_isrc TEXT,
    tag_release_date TEXT,
    tag_publish_date TEXT,
    tag_url TEXT,
    tag_release_id TEXT,
    tag_track_id TEXT,
    tag_meta_tagged_date TEXT,
    lyrics_unsynced TEXT,
    lyrics_synced TEXT,
    metadata_json TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);


CREATE TABLE IF NOT EXISTS artist_source (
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
);

CREATE INDEX IF NOT EXISTS idx_artist_source_artist_provider
ON artist_source (artist_id, source);

CREATE TABLE IF NOT EXISTS artist_metadata_policy (
    artist_id BIGINT NOT NULL REFERENCES artist(id) ON DELETE CASCADE,
    sync_blocked INTEGER NOT NULL DEFAULT 0,
    ocr_text_art_blocking_enabled INTEGER NOT NULL DEFAULT 1,
    selected_targets_json TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (artist_id)
);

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
);

CREATE INDEX IF NOT EXISTS idx_artist_artwork_cache_artist_role
ON artist_artwork_cache (artist_id, role);

CREATE TABLE IF NOT EXISTS artist_biography_cache (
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
);

CREATE TABLE IF NOT EXISTS artist_biography_rotation (
    artist_id BIGINT NOT NULL REFERENCES artist(id) ON DELETE CASCADE,
    last_source TEXT NOT NULL,
    last_source_id TEXT NOT NULL DEFAULT '',
    profile_cursors_json TEXT NOT NULL DEFAULT '{}',
    used_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (artist_id)
);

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
);

CREATE INDEX IF NOT EXISTS idx_artist_server_sync_state_artist
ON artist_server_sync_state (artist_id);

CREATE TABLE IF NOT EXISTS album_source (
    album_id BIGINT NOT NULL REFERENCES album(id) ON DELETE CASCADE,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    url TEXT,
    data TEXT,
    PRIMARY KEY (album_id, source),
    UNIQUE (source, source_id)
);

CREATE TABLE IF NOT EXISTS track_source (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    url TEXT,
    data TEXT,
    PRIMARY KEY (track_id, source)
);
-- The same recording may have local memberships on different album editions.
CREATE INDEX IF NOT EXISTS idx_track_source_recording ON track_source (source, source_id);

CREATE TABLE IF NOT EXISTS library (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT NOT NULL UNIQUE,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS folder (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    root_path TEXT NOT NULL UNIQUE,
    display_name TEXT NOT NULL,
    enabled INTEGER NOT NULL DEFAULT TRUE,
    library_id BIGINT REFERENCES library(id) ON DELETE SET NULL,
    auto_tag_profile_id TEXT,
    auto_tag_enabled INTEGER NOT NULL DEFAULT TRUE,
    desired_quality INTEGER NOT NULL DEFAULT 27,
    desired_quality_value TEXT NOT NULL DEFAULT '27',
    convert_enabled INTEGER NOT NULL DEFAULT 0,
    convert_format TEXT,
    convert_bitrate TEXT,
    soulseek_share_enabled INTEGER NOT NULL DEFAULT 0,
    soulseek_share_alias TEXT,
    soulseek_share_include TEXT,
    soulseek_share_exclude TEXT,
    soulseek_share_scan_status TEXT,
    soulseek_share_scan_at TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS folder_alias (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    folder_id BIGINT NOT NULL REFERENCES folder(id) ON DELETE CASCADE,
    alias_name TEXT NOT NULL,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (folder_id, alias_name)
);

CREATE TABLE IF NOT EXISTS audio_file (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    path TEXT NOT NULL UNIQUE,
    relative_path TEXT,
    folder_id BIGINT NOT NULL REFERENCES folder(id) ON DELETE CASCADE,
    size BIGINT,
    mtime TEXT,
    content_hash TEXT,
    duration_ms INTEGER,
    bitrate INTEGER,
    codec TEXT,
    bitrate_kbps INTEGER,
    extension TEXT,
    sample_rate_hz INTEGER,
    bits_per_sample INTEGER,
    channels INTEGER,
    quality_rank INTEGER,
    audio_variant TEXT,
    queue_order INTEGER,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);


CREATE INDEX IF NOT EXISTS idx_audio_file_content_hash ON audio_file (content_hash);
CREATE UNIQUE INDEX IF NOT EXISTS idx_audio_file_folder_relative ON audio_file (folder_id, relative_path);
CREATE INDEX IF NOT EXISTS idx_artist_name_nocase ON artist (name COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS idx_album_artist_id ON album (artist_id);
CREATE INDEX IF NOT EXISTS idx_track_album_id ON track (album_id);

CREATE TABLE IF NOT EXISTS track_local (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    audio_file_id BIGINT NOT NULL REFERENCES audio_file(id) ON DELETE CASCADE,
    PRIMARY KEY (track_id, audio_file_id)
);
CREATE INDEX IF NOT EXISTS idx_track_local_audio_file_id ON track_local (audio_file_id);

CREATE TABLE IF NOT EXISTS track_genre (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    value TEXT NOT NULL,
    PRIMARY KEY (track_id, value)
);

CREATE TABLE IF NOT EXISTS track_style (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    value TEXT NOT NULL,
    PRIMARY KEY (track_id, value)
);

CREATE TABLE IF NOT EXISTS track_mood (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    value TEXT NOT NULL,
    PRIMARY KEY (track_id, value)
);

CREATE TABLE IF NOT EXISTS track_remixer (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    value TEXT NOT NULL,
    PRIMARY KEY (track_id, value)
);

CREATE TABLE IF NOT EXISTS track_other_tag (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    tag_key TEXT NOT NULL,
    tag_value TEXT NOT NULL,
    PRIMARY KEY (track_id, tag_key, tag_value)
);

CREATE TABLE IF NOT EXISTS album_local (
    album_id BIGINT NOT NULL REFERENCES album(id) ON DELETE CASCADE,
    folder_id BIGINT NOT NULL REFERENCES folder(id) ON DELETE CASCADE,
    PRIMARY KEY (album_id, folder_id)
);

CREATE TABLE IF NOT EXISTS match_candidate (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    entity_type TEXT NOT NULL,
    local_entity_id BIGINT,
    source TEXT,
    source_id TEXT,
    score REAL NOT NULL,
    status TEXT NOT NULL DEFAULT 'pending',
    payload TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS scan_job (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    folder_id BIGINT REFERENCES folder(id) ON DELETE SET NULL,
    status TEXT NOT NULL,
    started_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    finished_at TEXT,
    stats TEXT,
    error TEXT
);

CREATE TABLE IF NOT EXISTS spotizerr_task (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    type TEXT NOT NULL,
    status TEXT NOT NULL,
    source_id TEXT,
    payload TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (source_id)
);

CREATE TABLE IF NOT EXISTS spotizerr_task_item (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    task_id BIGINT NOT NULL REFERENCES spotizerr_task(id) ON DELETE CASCADE,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    status TEXT NOT NULL,
    payload TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (task_id, source, source_id)
);

CREATE TABLE IF NOT EXISTS library_settings (
    id SMALLINT PRIMARY KEY DEFAULT 1,
    live_preview_ingest INTEGER NOT NULL DEFAULT FALSE,
    enable_signal_analysis INTEGER NOT NULL DEFAULT FALSE,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS library_scan_state (
    id SMALLINT PRIMARY KEY DEFAULT 1,
    last_run_utc TEXT,
    artist_count INTEGER NOT NULL DEFAULT 0,
    album_count INTEGER NOT NULL DEFAULT 0,
    track_count INTEGER NOT NULL DEFAULT 0,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS apple_animated_artwork_cache (
    cache_key TEXT PRIMARY KEY,
    resource_type TEXT NOT NULL,
    resource_id TEXT NOT NULL,
    storefront TEXT NOT NULL,
    max_resolution INTEGER NOT NULL,
    static_artwork_url TEXT,
    square_url TEXT,
    tall_url TEXT,
    status TEXT NOT NULL,
    checked_utc TEXT NOT NULL,
    expires_utc TEXT
);

CREATE INDEX IF NOT EXISTS ix_apple_animated_artwork_resource
    ON apple_animated_artwork_cache(resource_type, resource_id, storefront);

CREATE TABLE IF NOT EXISTS apple_animated_artwork_artifact (
    file_path TEXT PRIMARY KEY,
    cache_key TEXT NOT NULL,
    variant TEXT NOT NULL,
    format TEXT NOT NULL,
    verified_utc TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_apple_animated_artwork_artifact_cache
    ON apple_animated_artwork_artifact(cache_key);

CREATE TABLE IF NOT EXISTS library_log (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    timestamp_utc TEXT NOT NULL,
    level TEXT NOT NULL,
    message TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_library_log_timestamp ON library_log (timestamp_utc);

CREATE TABLE IF NOT EXISTS artist_page_cache (
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    payload_json TEXT NOT NULL,
    fetched_utc TEXT NOT NULL,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (source, source_id)
);

CREATE INDEX IF NOT EXISTS idx_artist_page_cache_fetched ON artist_page_cache (fetched_utc);

CREATE TABLE IF NOT EXISTS artist_page_genre (
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    genre TEXT NOT NULL,
    PRIMARY KEY (source, source_id, genre)
);

CREATE INDEX IF NOT EXISTS idx_artist_page_genre ON artist_page_genre (source, source_id);

CREATE TABLE IF NOT EXISTS spotify_metadata_cache (
    type TEXT NOT NULL,
    source_id TEXT NOT NULL,
    payload_json TEXT NOT NULL,
    fetched_utc TEXT NOT NULL,
    created_at TEXT DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (type, source_id)
);

CREATE INDEX IF NOT EXISTS idx_spotify_metadata_cache_fetched ON spotify_metadata_cache (fetched_utc);

CREATE TABLE IF NOT EXISTS discovery_spotlight_history (
    user_scope TEXT NOT NULL,
    generation_id TEXT NOT NULL,
    canonical_key TEXT NOT NULL,
    seen_at_utc TEXT NOT NULL,
    PRIMARY KEY (user_scope, generation_id, canonical_key)
);

CREATE INDEX IF NOT EXISTS idx_discovery_spotlight_history_seen
    ON discovery_spotlight_history (user_scope, generation_id, seen_at_utc DESC);

CREATE TABLE IF NOT EXISTS artist_watchlist (
    artist_id BIGINT NOT NULL UNIQUE,
    artist_name TEXT NOT NULL,
    spotify_id TEXT,
    deezer_id TEXT,
    destination_folder_id BIGINT,
    destination_folder_override INTEGER,
    album_groups_json TEXT,
    top_songs_enabled INTEGER,
    latest_releases_only INTEGER,
    preferred_engine TEXT,
    download_engine_order_json TEXT,
    routing_rules_json TEXT,
    atmos_destination_folder_id BIGINT,
    atmos_destination_folder_override INTEGER,
    download_variant_mode TEXT,
    top_songs_sync_mode TEXT,
    download_discography_enabled INTEGER,
    ignore_rules_json TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS artist_watch_state (
    artist_id BIGINT NOT NULL,
    spotify_id TEXT,
    batch_next_offset INTEGER,
    last_checked_utc TEXT,
    last_run_status TEXT,
    last_run_message TEXT,
    next_attempt_utc TEXT,
    consecutive_failures INTEGER,
    current_phase TEXT,
    heartbeat_utc TEXT,
    deadline_utc TEXT,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (artist_id)
);

CREATE TABLE IF NOT EXISTS artist_watch_album (
    artist_id BIGINT NOT NULL,
    source TEXT NOT NULL,
    album_source_id TEXT NOT NULL,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (artist_id, source, album_source_id)
);

CREATE INDEX IF NOT EXISTS idx_artist_watch_album_artist
    ON artist_watch_album (artist_id, source);

CREATE TABLE IF NOT EXISTS playlist_watchlist (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    name TEXT NOT NULL,
    image_url TEXT,
    description TEXT,
    track_count INTEGER,
    source_url TEXT,
    source_storefront TEXT,
    sync_priority INTEGER,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (source, source_id)
);

CREATE TABLE IF NOT EXISTS playlist_watch_preferences (
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    destination_folder_id BIGINT,
    atmos_destination_folder_id BIGINT,
    service TEXT,
    sync_targets_json TEXT,
    preferred_engine TEXT,
    download_engine_order_json TEXT,
    download_variant_mode TEXT,
    sync_mode TEXT,
    update_artwork INTEGER NOT NULL DEFAULT 1,
    reuse_saved_artwork INTEGER NOT NULL DEFAULT 0,
    plex_playlist_id TEXT,
    jellyfin_playlist_id TEXT,
    navidrome_playlist_id TEXT,
    routing_rules_json TEXT,
    ignore_rules_json TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (source, source_id)
);

CREATE TABLE IF NOT EXISTS playlist_watch_state (
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    snapshot_id TEXT,
    track_count INTEGER,
    batch_next_offset INTEGER,
    batch_processing_snapshot_id TEXT,
    last_checked_utc TEXT,
    last_run_status TEXT,
    last_run_message TEXT,
    next_attempt_utc TEXT,
    consecutive_failures INTEGER,
    current_phase TEXT,
    current_track_index INTEGER,
    current_track_total INTEGER,
    heartbeat_utc TEXT,
    deadline_utc TEXT,
    recovery_generation INTEGER NOT NULL DEFAULT 0,
    ignored_blocked_track_count INTEGER,
    rerouted_track_count INTEGER,
    presentation_updated_at TEXT,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (source, source_id)
);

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
    zero_queue_streak INTEGER NOT NULL DEFAULT 0,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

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
);

CREATE TABLE IF NOT EXISTS watchlist_target_capability (
    target_service TEXT NOT NULL,
    capability TEXT NOT NULL,
    supported INTEGER NOT NULL,
    last_checked_utc TEXT NOT NULL,
    last_error TEXT,
    PRIMARY KEY (target_service, capability)
);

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
);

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
);

CREATE INDEX IF NOT EXISTS idx_boomplay_deezer_track_mapping_deezer
    ON boomplay_deezer_track_mapping (deezer_track_id);

CREATE INDEX IF NOT EXISTS idx_boomplay_deezer_track_mapping_retry
    ON boomplay_deezer_track_mapping (status, next_retry_utc);

CREATE TABLE IF NOT EXISTS boomplay_slug_mapping (
    content_type TEXT NOT NULL,
    boomplay_slug TEXT NOT NULL,
    numeric_id TEXT NOT NULL,
    source_url TEXT,
    created_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (content_type, boomplay_slug)
);

CREATE INDEX IF NOT EXISTS idx_boomplay_slug_mapping_numeric
    ON boomplay_slug_mapping (numeric_id);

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
);

CREATE INDEX IF NOT EXISTS idx_recommendation_rejection_library
    ON recommendation_rejection (library_id, folder_id, station_id);

CREATE INDEX IF NOT EXISTS idx_recommendation_rejection_rejected
    ON recommendation_rejection (rejected_at_utc);

CREATE TABLE IF NOT EXISTS recommendation_generation_state (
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

CREATE INDEX IF NOT EXISTS idx_recommendation_generation_state_status
    ON recommendation_generation_state (status, target_day, updated_at_utc);

CREATE TABLE IF NOT EXISTS playlist_watch_track (
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    track_source_id TEXT NOT NULL,
    isrc TEXT,
    status TEXT NOT NULL DEFAULT 'queued',
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    unavailable_reason TEXT,
    unavailable_since_utc TEXT,
    unavailable_last_checked_utc TEXT,
    unavailable_next_retry_utc TEXT,
    unavailable_settings_fingerprint TEXT,
    local_track_id BIGINT,
    identity_status TEXT,
    identity_reason TEXT,
    redirect_track_source_id TEXT,
    redirect_reason TEXT,
    verified_at_utc TEXT,
    source_position INTEGER,
    title TEXT,
    artist TEXT,
    album TEXT,
    duration_ms INTEGER,
    cover_url TEXT,
    candidate_revision TEXT,
    last_snapshot_id TEXT,
    mapping_status TEXT,
    PRIMARY KEY (source, source_id, track_source_id)
);

CREATE INDEX IF NOT EXISTS idx_playlist_watch_track_playlist
    ON playlist_watch_track (source, source_id);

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
    release_identity TEXT,
    canonical_key TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE(source, source_id, track_source_id)
);

CREATE TABLE IF NOT EXISTS playlist_watch_missing_membership (
    missing_id INTEGER NOT NULL REFERENCES playlist_watch_missing_track(id) ON DELETE CASCADE,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    track_source_id TEXT NOT NULL,
    source_position INTEGER,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (missing_id, source, source_id, track_source_id)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_playlist_watch_missing_membership_member
    ON playlist_watch_missing_membership (source, source_id, track_source_id);

CREATE INDEX IF NOT EXISTS idx_playlist_watch_missing_membership_missing
    ON playlist_watch_missing_membership (missing_id);

CREATE INDEX IF NOT EXISTS idx_playlist_watch_missing_track_canonical
    ON playlist_watch_missing_track (canonical_key);

CREATE INDEX IF NOT EXISTS idx_playlist_watch_missing_track_playlist
    ON playlist_watch_missing_track (source, source_id, status, source_position);

CREATE INDEX IF NOT EXISTS idx_playlist_watch_missing_track_due
    ON playlist_watch_missing_track (status, retry_after_utc, source, source_id, source_position);

CREATE INDEX IF NOT EXISTS idx_playlist_watch_missing_track_queue
    ON playlist_watch_missing_track (queue_uuid, status);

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
);

CREATE INDEX IF NOT EXISTS idx_playlist_watch_target_membership_target
    ON playlist_watch_target_membership (target_service, target_playlist_id);

CREATE INDEX IF NOT EXISTS idx_playlist_watch_target_membership_track
    ON playlist_watch_target_membership (source, source_id, track_source_id);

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
);

CREATE INDEX IF NOT EXISTS idx_playlist_watch_download_claim_queue
    ON playlist_watch_download_claim (queue_uuid, status);

CREATE INDEX IF NOT EXISTS idx_playlist_watch_download_claim_status_updated
    ON playlist_watch_download_claim (status, updated_at);

CREATE TABLE IF NOT EXISTS watchlist_sync_job (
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
    dirty INTEGER NOT NULL DEFAULT 0,
    lease_owner TEXT,
    lease_until_utc TEXT,
    next_attempt_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    last_error TEXT,
    plex_identity_probe_next_utc TEXT,
    plex_identity_probe_deadline_utc TEXT,
    plex_identity_probe_state TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (source, playlist_id, track_id, target_service)
);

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
);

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
);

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
    destination_folder_id BIGINT,
    plex_handoff_required INTEGER NOT NULL DEFAULT 0,
    plex_handoff_state TEXT NOT NULL DEFAULT 'none',
    plex_handoff_evidence_hash TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE INDEX IF NOT EXISTS idx_watchlist_finalization_outbox_due
    ON watchlist_finalization_outbox (status, next_attempt_utc, lease_until_utc, id);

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
);

CREATE INDEX IF NOT EXISTS idx_media_server_refresh_outbox_due
    ON media_server_refresh_outbox (status, next_attempt_utc, lease_until_utc, id);

CREATE INDEX IF NOT EXISTS idx_watchlist_sync_job_due
    ON watchlist_sync_job (next_attempt_utc, id);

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
);

CREATE INDEX IF NOT EXISTS idx_watchlist_reconciliation_request_stage_due
    ON watchlist_reconciliation_request (stage, status, next_attempt_utc);

CREATE INDEX IF NOT EXISTS idx_watchlist_reconciliation_request_updated
    ON watchlist_reconciliation_request (updated_at, kind, source, identifier);

CREATE TABLE IF NOT EXISTS playlist_watch_ignore (
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    track_source_id TEXT NOT NULL,
    isrc TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (source, source_id, track_source_id)
);

CREATE INDEX IF NOT EXISTS idx_playlist_watch_ignore_playlist
    ON playlist_watch_ignore (source, source_id);

CREATE TABLE IF NOT EXISTS download_blocklist (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    field TEXT NOT NULL,
    value TEXT NOT NULL,
    normalized_value TEXT NOT NULL,
    is_enabled INTEGER NOT NULL DEFAULT 1,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (field, normalized_value)
);

CREATE INDEX IF NOT EXISTS idx_download_blocklist_field
    ON download_blocklist (field, is_enabled);

CREATE INDEX IF NOT EXISTS idx_download_blocklist_normalized
    ON download_blocklist (normalized_value, is_enabled);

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
    added_at_utc TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_manual_unavailable_track_added
    ON manual_unavailable_track (added_at_utc DESC);

CREATE INDEX IF NOT EXISTS idx_manual_unavailable_track_destination
    ON manual_unavailable_track (destination_folder_id);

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
);

CREATE INDEX IF NOT EXISTS idx_track_shazam_cache_status
    ON track_shazam_cache (status);

CREATE INDEX IF NOT EXISTS idx_track_shazam_cache_scanned
    ON track_shazam_cache (scanned_at_utc);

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
);

CREATE INDEX IF NOT EXISTS idx_local_duplicate_resolution_event_duplicate
    ON local_duplicate_resolution_event (duplicate_track_id, created_at_utc DESC);

CREATE TABLE IF NOT EXISTS watchlist_history (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    source TEXT NOT NULL,
    watch_type TEXT NOT NULL,
    source_id TEXT NOT NULL,
    name TEXT NOT NULL,
    collection_type TEXT NOT NULL,
    track_count INTEGER NOT NULL,
    status TEXT NOT NULL,
    artist_name TEXT,
    item_key TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    run_id BIGINT,
    display_name TEXT
);

CREATE INDEX IF NOT EXISTS idx_watchlist_history_created
    ON watchlist_history (created_at);

CREATE INDEX IF NOT EXISTS idx_watchlist_history_run_id
    ON watchlist_history (run_id);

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
);

CREATE INDEX IF NOT EXISTS idx_playlist_watch_check_run_playlist_started
    ON playlist_watch_check_run (source, source_id, started_at_utc DESC, id DESC);

CREATE INDEX IF NOT EXISTS idx_playlist_watch_check_run_started
    ON playlist_watch_check_run (started_at_utc DESC, id DESC);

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
);

CREATE INDEX IF NOT EXISTS idx_playlist_watch_check_track_event_run_category
    ON playlist_watch_check_track_event (run_id, category, id);

CREATE TABLE IF NOT EXISTS download_artist (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    deezer_id TEXT,
    metadata_json TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS download_album (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    download_artist_id BIGINT REFERENCES download_artist(id) ON DELETE SET NULL,
    deezer_id TEXT,
    metadata_json TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS download_track (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    download_album_id BIGINT REFERENCES download_album(id) ON DELETE SET NULL,
    deezer_id TEXT,
    lyrics_status TEXT,
    file_extension TEXT,
    bitrate_kbps INTEGER,
    metadata_json TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS plex_user (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    username TEXT,
    plex_user_id TEXT,
    plex_server_url TEXT,
    plex_machine_identifier TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (plex_user_id, plex_server_url)
);

CREATE TABLE IF NOT EXISTS play_history (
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
    remote_library_id TEXT,
    metadata_json TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (plex_user_id, source, event_key)
);

CREATE INDEX IF NOT EXISTS idx_play_history_library ON play_history (library_id);
CREATE INDEX IF NOT EXISTS idx_play_history_user_source_time
    ON play_history (plex_user_id, source, played_at_utc DESC);
CREATE INDEX IF NOT EXISTS idx_play_history_user_library_time
    ON play_history (plex_user_id, library_id, played_at_utc DESC);
CREATE INDEX IF NOT EXISTS idx_play_history_user_library_track_time
    ON play_history (plex_user_id, library_id, track_id, played_at_utc DESC);

CREATE TABLE IF NOT EXISTS background_job_state (
    job_key TEXT NOT NULL PRIMARY KEY,
    status TEXT NOT NULL DEFAULT 'idle',
    last_started_at_utc TEXT,
    last_finished_at_utc TEXT,
    next_due_at_utc TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE INDEX IF NOT EXISTS idx_background_job_state_due
    ON background_job_state (status, next_due_at_utc);

CREATE TABLE IF NOT EXISTS mix_cache (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    mix_id TEXT NOT NULL,
    library_id BIGINT REFERENCES library(id) ON DELETE SET NULL,
    plex_user_id BIGINT REFERENCES plex_user(id) ON DELETE SET NULL,
    name TEXT NOT NULL,
    description TEXT,
    track_count INTEGER NOT NULL DEFAULT 0,
    cover_urls_json TEXT,
    mix_type TEXT,
    generated_at_utc TEXT NOT NULL,
    expires_at_utc TEXT NOT NULL,
    metadata_json TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (mix_id, library_id, plex_user_id)
);

CREATE TABLE IF NOT EXISTS mix_item (
    mix_cache_id BIGINT NOT NULL REFERENCES mix_cache(id) ON DELETE CASCADE,
    position INTEGER NOT NULL,
    track_id BIGINT REFERENCES track(id) ON DELETE SET NULL,
    plex_track_key TEXT,
    metadata_json TEXT,
    PRIMARY KEY (mix_cache_id, position)
);

CREATE TABLE IF NOT EXISTS mix_sync (
    mix_cache_id BIGINT NOT NULL REFERENCES mix_cache(id) ON DELETE CASCADE,
    target TEXT NOT NULL,
    playlist_id TEXT,
    last_synced_utc TEXT,
    status TEXT NOT NULL DEFAULT 'pending',
    message TEXT,
    metadata_json TEXT,
    PRIMARY KEY (mix_cache_id, target)
);

-- A sync link is the portable pairing between one source playlist and the
-- destinations it is pushed to. Ported from the reference implementation's
-- PlaylistLink, which stores members as a provider_id -> playlist_id map so a
-- new platform is data rather than code. The per-server playlist id columns on
-- playlist_watch_preferences could not express that: each platform needed its
-- own column and its own branch in the writer.
CREATE TABLE IF NOT EXISTS playlist_sync_link (
    link_id TEXT NOT NULL,
    source TEXT NOT NULL,
    source_id TEXT NOT NULL,
    direction TEXT NOT NULL DEFAULT 'oneway',
    enabled INTEGER NOT NULL DEFAULT 1,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (link_id)
);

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
);

CREATE INDEX IF NOT EXISTS idx_playlist_sync_link_source
    ON playlist_sync_link (source, source_id);

CREATE INDEX IF NOT EXISTS idx_playlist_sync_link_member_target
    ON playlist_sync_link_member (target_id, target_playlist_id);

-- What each member of a link held at the last reconcile. Ported from the reference, where
-- reconcile() diffs every peer against a stored canonical snapshot so a change on ANY member
-- propagates to all. The membership is stored as source track ids, which is the one identity
-- every member can be expressed in - playlist_watch_target_membership already maps each
-- member's own item id back to its source track, so no new identity scheme is needed.
CREATE TABLE IF NOT EXISTS playlist_sync_snapshot (
    link_id TEXT NOT NULL,
    target_id TEXT NOT NULL,
    track_source_ids_json TEXT NOT NULL,
    recorded_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (link_id, target_id)
);

CREATE TABLE IF NOT EXISTS track_analysis (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    library_id BIGINT REFERENCES library(id) ON DELETE SET NULL,
    status TEXT NOT NULL DEFAULT 'pending',
    energy REAL,
    rms REAL,
    zero_crossing REAL,
    spectral_centroid REAL,
    bpm REAL,
    beats_count INTEGER,
    key TEXT,
    key_scale TEXT,
    key_strength REAL,
    loudness REAL,
    dynamic_range REAL,
    danceability REAL,
    instrumentalness REAL,
    acousticness REAL,
    speechiness REAL,
    danceability_ml REAL,
    valence REAL,
    arousal REAL,
    analyzed_at_utc TEXT,
    error TEXT,
    analysis_mode TEXT,
    analysis_version TEXT,
    mood_tags TEXT,
    mood_happy REAL,
    mood_sad REAL,
    mood_relaxed REAL,
    mood_aggressive REAL,
    mood_party REAL,
    mood_acoustic REAL,
    mood_electronic REAL,
    essentia_genres TEXT,
    lastfm_tags TEXT,
    metadata_json TEXT,
    PRIMARY KEY (track_id)
);

CREATE INDEX IF NOT EXISTS idx_track_analysis_library ON track_analysis (library_id);

-- Sonic Analysis: learned audio embeddings, one row per track and embedding version.
-- Deliberately a separate table from track_analysis. Ordinary analysis queries
-- load large TrackAnalysisResultDto batches, and a 1280-float vector (~5 KB)
-- must not ride along with every one of them. Sonic services load this table
-- only when they need a vector.
--
-- The vector is a BLOB of little-endian float32 values, L2 normalized, with a
-- declared dimension that a reader must verify against the blob length.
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
);

CREATE INDEX IF NOT EXISTS idx_track_sonic_embedding_library
    ON track_sonic_embedding (library_id, model_id, model_version, embedding_version);

CREATE INDEX IF NOT EXISTS idx_track_sonic_embedding_analyzed
    ON track_sonic_embedding (analyzed_at_utc DESC);

-- Meloday DJ domain.
--
-- Provenance for a Meloday playlist: which DJ filled it, on what evidence, and why
-- each track was chosen.
--
-- This replaced a separate DJ definition/schedule/run-state product. A DJ is not a
-- thing that runs on its own schedule — it is a personality applied inside Meloday's
-- existing generation, using that time slot's own history. So it inherits Meloday's
-- scheduler and Meloday's once-per-day guard, and needs no second cadence, no second
-- run state and no identity of its own.
--
-- mix_id is deliberately NOT part of a DJ's identity and does not appear here. It is
-- already on mix_cache, keyed to the playlist, and adding a DJ to it would mean a new
-- remote playlist every time Random DJ resolved differently.
--
-- Occurrence is the identity of the generation, not of the playlist: one per library,
-- slot and local day, and shared by every mode of that day. That is what lets Direct
-- and Sonic be compared under one DJ, and what makes a retry reproduce the same choice.
CREATE TABLE IF NOT EXISTS meloday_generation (
    meloday_generation_id INTEGER PRIMARY KEY AUTOINCREMENT,
    mix_cache_id BIGINT REFERENCES mix_cache(id) ON DELETE CASCADE,
    mix_id TEXT NOT NULL,
    library_id BIGINT REFERENCES library(id) ON DELETE SET NULL,
    slot_id TEXT NOT NULL,
    weekday_id TEXT NOT NULL,
    -- The concrete mode that ran: direct or sonic. "both" is two rows.
    mode TEXT NOT NULL,
    -- What the user configured ("random" or a strategy id) and what actually ran.
    -- Recording both is the only way to tell a deliberate choice from a roll.
    configured_dj TEXT NOT NULL,
    resolved_dj TEXT NOT NULL,
    was_random INTEGER NOT NULL DEFAULT 0,
    occurrence_key TEXT NOT NULL,
    -- "daypart" or "all-day-fallback". Recorded because Meloday silently falls back when
    -- a slot has no eligible history of its own, and a playlist built that way is not
    -- evidence of the time of day it is named for.
    context_source TEXT NOT NULL,
    -- The sonic model that was current, so an old playlist can be read as "made with
    -- an older model" rather than quietly compared against today's.
    sonic_model_version TEXT,
    sonic_coverage_percent REAL,
    seed_summary TEXT,
    track_count INTEGER NOT NULL DEFAULT 0,
    diagnostics_json TEXT,
    started_at_utc TEXT,
    completed_at_utc TEXT NOT NULL,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    -- One row per playlist per run-day. A retry replaces its row rather than stacking a
    -- second, so re-running does not make the history look like more than one attempt.
    UNIQUE (mix_id, library_id)
);

-- The tracklist, with the reason each track was chosen. Kept because a DJ that picked a
-- track has to be able to say why, and because it is the only record of a Random DJ's
-- reasoning once the DJ has moved on to something else next week.
CREATE TABLE IF NOT EXISTS meloday_generation_item (
    meloday_generation_id BIGINT NOT NULL REFERENCES meloday_generation(meloday_generation_id) ON DELETE CASCADE,
    position INTEGER NOT NULL,
    track_id BIGINT REFERENCES track(id) ON DELETE SET NULL,
    similarity REAL,
    -- "seed", "neighbour", "companion" or "journey", as classified by the strategy.
    reason TEXT,
    -- The seed this track was measured against, when the strategy measured one.
    related_seed_id BIGINT,
    PRIMARY KEY (meloday_generation_id, position)
);

CREATE INDEX IF NOT EXISTS idx_meloday_generation_library
    ON meloday_generation (library_id, completed_at_utc DESC);

CREATE INDEX IF NOT EXISTS idx_meloday_generation_occurrence
    ON meloday_generation (occurrence_key);

CREATE INDEX IF NOT EXISTS idx_meloday_generation_item_track
    ON meloday_generation_item (track_id);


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
    -- Nullable on purpose: NULL means "never configured", which is different from
    -- an empty list meaning "the user wants nothing blocked".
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
-- The indexes over it are created after that column is added.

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
-- history is not destroyed, and nothing writes them any more. A database that
-- still has them as NOT NULL is relaxed in place; this script does not add them.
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

CREATE TABLE IF NOT EXISTS mood_bucket (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    mood TEXT NOT NULL,
    score REAL NOT NULL DEFAULT 0,
    updated_at_utc TEXT,
    PRIMARY KEY (track_id, mood)
);

CREATE INDEX IF NOT EXISTS idx_mood_bucket_mood_score ON mood_bucket (mood, score DESC);

CREATE TABLE IF NOT EXISTS track_plex_metadata (
    track_id BIGINT NOT NULL REFERENCES track(id) ON DELETE CASCADE,
    plex_rating_key TEXT,
    user_rating INTEGER,
    genres_json TEXT,
    moods_json TEXT,
    updated_at_utc TEXT,
    PRIMARY KEY (track_id)
);

CREATE TABLE IF NOT EXISTS media_server_track_metadata (
    track_id BIGINT NOT NULL,
    service TEXT NOT NULL,
    target_item_id TEXT NOT NULL,
    file_path TEXT,
    updated_at_utc TEXT NOT NULL,
    PRIMARY KEY (track_id, service)
);

CREATE TABLE IF NOT EXISTS media_server_track_variant_metadata (
    track_id BIGINT NOT NULL,
    service TEXT NOT NULL,
    audio_variant TEXT NOT NULL,
    target_item_id TEXT NOT NULL,
    file_path TEXT,
    updated_at_utc TEXT NOT NULL,
    PRIMARY KEY (track_id, service, audio_variant)
);

CREATE INDEX IF NOT EXISTS idx_media_server_track_variant_metadata_service_item
    ON media_server_track_variant_metadata (service, audio_variant, target_item_id);

CREATE TABLE IF NOT EXISTS download_task (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    queue_uuid TEXT UNIQUE,
    engine TEXT NOT NULL DEFAULT 'deezer',
    artist_name TEXT NOT NULL,
    track_title TEXT NOT NULL,
    isrc TEXT,
    deezer_track_id TEXT,
    deezer_album_id TEXT,
    deezer_artist_id TEXT,
    spotify_track_id TEXT,
    spotify_album_id TEXT,
    spotify_artist_id TEXT,
    apple_track_id TEXT,
    apple_album_id TEXT,
    apple_artist_id TEXT,
    duration_ms INTEGER,
    destination_folder_id INTEGER,
    move_status TEXT,
    enrichment_status TEXT,
    quality_rank INTEGER,
    lyrics_status TEXT,
    file_extension TEXT,
    bitrate_kbps INTEGER,
    content_type TEXT,
    status TEXT NOT NULL DEFAULT 'queued',
    payload TEXT,
    final_destinations_json TEXT,
    progress REAL,
    downloaded INTEGER,
    failed INTEGER,
    error TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);


CREATE UNIQUE INDEX IF NOT EXISTS idx_download_task_queue_uuid ON download_task (queue_uuid);
CREATE INDEX IF NOT EXISTS idx_download_task_status ON download_task (status);
CREATE INDEX IF NOT EXISTS idx_download_task_created_at ON download_task (created_at);

CREATE TABLE IF NOT EXISTS quality_scan_automation_settings (
    id SMALLINT PRIMARY KEY DEFAULT 1,
    enabled INTEGER NOT NULL DEFAULT 0,
    interval_minutes INTEGER NOT NULL DEFAULT 360,
    scope TEXT NOT NULL DEFAULT 'watchlist',
    folder_id BIGINT REFERENCES folder(id) ON DELETE SET NULL,
    queue_atmos_alternatives INTEGER NOT NULL DEFAULT 0,
    cooldown_minutes INTEGER NOT NULL DEFAULT 1440,
    last_started_utc TEXT,
    last_finished_utc TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS quality_scan_run (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    trigger TEXT NOT NULL,
    status TEXT NOT NULL,
    scope TEXT NOT NULL,
    folder_id BIGINT REFERENCES folder(id) ON DELETE SET NULL,
    queue_atmos_alternatives INTEGER NOT NULL DEFAULT 0,
    total_tracks INTEGER NOT NULL DEFAULT 0,
    processed_tracks INTEGER NOT NULL DEFAULT 0,
    quality_met INTEGER NOT NULL DEFAULT 0,
    low_quality INTEGER NOT NULL DEFAULT 0,
    upgrades_queued INTEGER NOT NULL DEFAULT 0,
    atmos_queued INTEGER NOT NULL DEFAULT 0,
    duplicate_skipped INTEGER NOT NULL DEFAULT 0,
    match_missed INTEGER NOT NULL DEFAULT 0,
    phase TEXT,
    error_message TEXT,
    started_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    finished_at_utc TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE INDEX IF NOT EXISTS idx_quality_scan_run_started ON quality_scan_run (started_at_utc);
CREATE INDEX IF NOT EXISTS idx_quality_scan_run_trigger ON quality_scan_run (trigger);

CREATE TABLE IF NOT EXISTS quality_scan_track_state (
    track_id BIGINT PRIMARY KEY REFERENCES track(id) ON DELETE CASCADE,
    last_run_id BIGINT REFERENCES quality_scan_run(id) ON DELETE SET NULL,
    last_scanned_utc TEXT,
    best_quality_rank INTEGER,
    desired_quality_rank INTEGER,
    last_action TEXT,
    last_upgrade_queued_utc TEXT,
    last_atmos_queued_utc TEXT,
    last_error TEXT,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS quality_scan_action_log (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    run_id BIGINT REFERENCES quality_scan_run(id) ON DELETE CASCADE,
    track_id BIGINT REFERENCES track(id) ON DELETE CASCADE,
    action_type TEXT NOT NULL,
    source TEXT,
    quality TEXT,
    content_type TEXT,
    destination_folder_id BIGINT REFERENCES folder(id) ON DELETE SET NULL,
    queue_uuid TEXT,
    message TEXT,
    created_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE INDEX IF NOT EXISTS idx_quality_scan_action_run ON quality_scan_action_log (run_id);
CREATE INDEX IF NOT EXISTS idx_quality_scan_action_track ON quality_scan_action_log (track_id);

CREATE TABLE IF NOT EXISTS artist_alias_group (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    preferred_name TEXT NOT NULL,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS artist_alias (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    group_id BIGINT NOT NULL REFERENCES artist_alias_group(id) ON DELETE CASCADE,
    name TEXT NOT NULL,
    normalized_name TEXT NOT NULL,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE INDEX IF NOT EXISTS idx_artist_alias_group ON artist_alias (group_id);
CREATE UNIQUE INDEX IF NOT EXISTS idx_artist_alias_normalized ON artist_alias (normalized_name);
