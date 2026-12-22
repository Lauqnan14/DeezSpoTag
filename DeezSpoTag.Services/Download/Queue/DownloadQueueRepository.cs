using System.Linq;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using DeezSpoTag.Core.Security;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Download.Soulseek;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Utils;

namespace DeezSpoTag.Services.Download.Queue;

public enum QueueRequeueOrigin
{
    Manual = 0,
    AutoRetry = 1,
    /// <summary>
    /// Automatic re-check of items previously marked unavailable (ManualUnavailableRetryService).
    /// Non-manual: an unavailable item that the user cancelled must stay cancelled.
    /// </summary>
    Monitoring = 2,
    QueueUpgradeRecovery = 3,
    FallbackAdvance = 4,
    Unknown = 99
}

public sealed record DownloadQueueStatusCounts(int ActiveDownloads, int CompletedDownloads);

public sealed record DownloadQueueRetryRequest(
    string QueueUuid,
    string Engine,
    string Reason,
    int MaxAttempts,
    TimeSpan? MinimumDelay = null,
    int RetryDelaySeconds = 3,
    int RetryDelayIncrease = 5,
    string? PayloadJson = null,
    string? PreparedEngine = null);

public sealed class DownloadQueueRepository
{
    public sealed record QueueStateChangedEvent(
        string QueueUuid,
        string Status,
        double? Progress = null,
        long? ProgressGeneration = null);
    public static event Action<QueueStateChangedEvent>? QueueStateChanged;

    private static readonly SemaphoreSlim DequeueGate = new(1, 1);
    private static readonly SemaphoreSlim EnqueueAdmissionGate = new(1, 1);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SchemaGates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private const string DownloadTaskTable = "download_task";
    private const string FilesPropertyLower = "files";
    private const string FilesProperty = "Files";
    private const string PayloadParameterName = "payload";
    private const string EngineParameterName = "@engine";
    private const string PayloadDependencyParameterName = "@payload";
    private const string StatusParameterName = "@status";
    private const string FailedParameterName = StatusFailed;
    private const string LyricsArtifactsKey = "lyricsArtifacts";
    private const string LyricsArtifactsLegacyKey = "LyricsArtifacts";
    private const string MoveStatusPending = "pending";
    private const string QueueStatusRunning = "running";
    private const string QueueStatusCompleted = "completed";
    private const string MoveStatusRunning = QueueStatusRunning;
    private const string MoveStatusMoved = "moved";
    // Terminal move state owned by orchestration finalization: set only after the
    // moved files are verified ingested into the library. Plain "moved" (set by
    // the move service when it persists destinations) means files moved but
    // ingestion not yet verified, so it is recoverable pending work, not done.
    private const string MoveStatusVerified = "verified";
    private const string MoveStatusBlocked = "blocked";
    private const string StatusFailed = "failed";
    private const string MoveStatusFailed = StatusFailed;
    private const string StereoContentType = "stereo";
    private const string MoveStatusNotRequired = "not_required";
    private const string EnrichmentStatusPending = "pending";
    private const string EnrichmentStatusRunning = QueueStatusRunning;
    private const string EnrichmentStatusCompleted = QueueStatusCompleted;
    private const string EnrichmentStatusFailed = StatusFailed;
    private const string EnrichmentStatusCanceled = "canceled";
    private const string EnrichmentStatusInterrupted = "interrupted";
    private const string EnrichmentStatusNotRequired = "not_required";
    private const string CompletedQueueStatusSqlCondition = "lower(status) IN ('completed', 'complete')";
    // A cooldown deferral may only move a row that is still in a retryable lifecycle. This mirrors
    // the active/retryable status set used elsewhere in the queue, deliberately excluding 'paused':
    // a user pause must survive a cooldown notification that arrives after processing began.
    private const string DeferralEligibleStatusSqlCondition =
        "lower(status) IN ('failed', 'retry_waiting', 'queued', 'resolving', 'inqueue', 'running', 'downloading', 'retrying')";
    private const string MatrixLookupRetryReason = "matrix_lookup_failed";
    private const string SqlEmptyString = "''";
    private const string ResolutionStatusSql = "lower(CASE WHEN json_valid(payload) THEN COALESCE(CAST(json_extract(payload, '$.ResolutionStatus') AS TEXT), CAST(json_extract(payload, '$.resolutionStatus') AS TEXT), '') ELSE " + SqlEmptyString + " END)";
    private const string QueuedItemReadyForDownloadSqlCondition =
        "(" + ResolutionStatusSql + " = '' OR " + ResolutionStatusSql + " IN ('pending', 'failed', 'resolved'))";
    private const string UpdateDownloadTaskSqlPrefix = "\nUPDATE " + DownloadTaskTable;
    // Shared requeue mutation body. The guarded retry/verification admissions deliberately reuse
    // this statement so they can never diverge from the ordinary requeue's payload/engine and
    // schedule handling; only their WHERE clauses differ.
    private const string RequeueUpdateSetClause = @"
SET status = 'queued',
    error = NULL,
    progress = 0,
    progress_generation = COALESCE(progress_generation, 0) + 1,
    downloaded = 0,
    failed = 0,
    -- The prepared state is applied by the same statement that flips the status, so a
    -- processor waking on the queued signal can never observe the pre-retry payload/engine.
    payload = COALESCE(@payloadJson, payload),
    engine = COALESCE(@engine, engine),
    move_status = CASE
        WHEN destination_folder_id IS NOT NULL THEN '" + MoveStatusPending + @"'
        ELSE NULL
    END,
    enrichment_status = CASE
        WHEN destination_folder_id IS NOT NULL THEN '" + EnrichmentStatusPending + @"'
        ELSE '" + EnrichmentStatusNotRequired + @"'
    END,
    queue_order = @queueOrder,
    retry_next_at = NULL,
    retry_reason = NULL,
    retry_engine = NULL,
    activities_cleared_at = NULL,
    updated_at = CURRENT_TIMESTAMP";
    private readonly string _connectionString;
    private readonly DownloadStagingCleanupService? _stagingCleanupService;
    private readonly DownloadQueueWakeSignal? _queueWakeSignal;
    private readonly ILogger<DownloadQueueRepository> _logger;
    private volatile bool _schemaEnsured;
    private readonly SemaphoreSlim _schemaGate;

    public DownloadQueueRepository(
        IConfiguration configuration,
        ILogger<DownloadQueueRepository> logger,
        DownloadStagingCleanupService? stagingCleanupService = null,
        DownloadQueueWakeSignal? queueWakeSignal = null)
    {
        _logger = logger;
        _stagingCleanupService = stagingCleanupService;
        _queueWakeSignal = queueWakeSignal;
        var rawConnection =
            Environment.GetEnvironmentVariable("QUEUE_DB")
            ?? configuration.GetConnectionString("Queue")
            ?? Environment.GetEnvironmentVariable("LIBRARY_DB")
            ?? configuration.GetConnectionString("Library");

        _connectionString = SqliteConnectionStringResolver.Resolve(rawConnection, "queue.db")
            ?? throw new InvalidOperationException("Queue database connection string is not configured.");
        // The resolver canonicalizes file paths. Connection options must not give
        // two repository instances separate migration gates for the same database.
        var dataSource = new SqliteConnectionStringBuilder(_connectionString).DataSource;
        _schemaGate = SchemaGates.GetOrAdd(dataSource, static _ => new SemaphoreSlim(1, 1));
    }

    public static bool IsConfigured => true;

    public async Task<long?> EnqueueAsync(DownloadQueueItem item, CancellationToken cancellationToken = default)
        => await EnqueueAsync(item, skipDuplicateCheck: false, cancellationToken);

    public async Task<long?> EnqueueAsync(
        DownloadQueueItem item,
        bool skipDuplicateCheck,
        CancellationToken cancellationToken = default)
    {
        // Eligibility is independent of historical verification: sessions can expire and APIs
        // can go down after they were verified. Every enqueue path reaches this repository.
        item = item with { PublicApiUnverifiedWhenQueued = item.PublicApiUnverifiedWhenQueued
            || VerificationRetryService.GetPublicApiSources(item).Count > 0 };
        await EnsureSchemaAsync(cancellationToken);
        await EnqueueAdmissionGate.WaitAsync(cancellationToken);
        try
        {
            if (!skipDuplicateCheck && await ExistsDuplicateAsync(
                    DuplicateLookupRequest.FromQueueItem(item),
                    cancellationToken))
            {
                return null;
            }

            await using var connection = await OpenConnectionAsync(cancellationToken);
            var queueOrder = item.QueueOrder ?? await GetNextQueueOrderAsync(connection, cancellationToken);
            const string sql = @"
	INSERT OR IGNORE INTO " + DownloadTaskTable + @"
	    (queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id, spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id, qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id, duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status, status, payload, progress, downloaded, failed, error, public_api_unverified_when_queued, last_queued_at_utc, progress_generation, created_at, updated_at)
	VALUES
	    (@queueUuid, @engine, @artistName, @trackTitle, @isrc, @deezerTrackId, @deezerAlbumId, @deezerArtistId, @spotifyTrackId, @spotifyAlbumId, @spotifyArtistId, @appleTrackId, @appleAlbumId, @appleArtistId, @qobuzTrackId, @qobuzAlbumId, @qobuzArtistId, @tidalTrackId, @tidalAlbumId, @tidalArtistId, @amazonTrackId, @amazonAlbumId, @amazonArtistId, @durationMs, @destinationFolderId, @qualityRank, @queueOrder, @contentType, @moveStatus, @enrichmentStatus, @status, @payload, @progress, @downloaded, @failed, @error, @publicApiUnverifiedWhenQueued, @lastQueuedAtUtc, @progressGeneration, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP);
SELECT CASE
    WHEN changes() = 0 THEN NULL
	    ELSE last_insert_rowid()
	END;";
            await using var command = new SqliteCommand(sql, connection);
            BindCommonParameters(command, item with { QueueOrder = queueOrder });
            var result = await command.ExecuteScalarAsync(cancellationToken);
            var id = result is null or DBNull ? (long?)null : Convert.ToInt64(result);
            if (id.HasValue)
            {
                PublishQueueStateChanged(item.QueueUuid, item.Status, item.Progress, item.ProgressGeneration);
            }

            return id;
        }
        finally
        {
            EnqueueAdmissionGate.Release();
        }
    }

    public Task<bool> RequeueAsync(
        string queueUuid,
        QueueRequeueOrigin origin,
        CancellationToken cancellationToken = default)
        => RequeueAsync(queueUuid, origin, requeueToFront: false, newestFirst: false, payloadJson: null, engine: null, cancellationToken);

    public Task<bool> RequeueAsync(
        string queueUuid,
        QueueRequeueOrigin origin,
        string? payloadJson,
        string? engine,
        CancellationToken cancellationToken = default)
        => RequeueAsync(queueUuid, origin, requeueToFront: false, newestFirst: false, payloadJson, engine, cancellationToken);

    public Task<bool> RequeueAsync(
        string queueUuid,
        QueueRequeueOrigin origin,
        bool requeueToFront,
        bool newestFirst,
        CancellationToken cancellationToken = default)
        => RequeueAsync(queueUuid, origin, requeueToFront, newestFirst, payloadJson: null, engine: null, cancellationToken);

    public async Task<bool> RequeueAsync(
        string queueUuid,
        QueueRequeueOrigin origin,
        bool requeueToFront,
        bool newestFirst,
        string? payloadJson,
        string? engine,
        CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var currentStatus = await GetStatusAsync(connection, queueUuid, cancellationToken);
        if (IsCanceledStatus(currentStatus) && origin != QueueRequeueOrigin.Manual)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Blocked non-manual requeue for cancelled item {QueueUuid} (origin={Origin})",
                    LogSanitizer.OneLine(queueUuid),
                    origin);
            }

            return false;
        }

        var queueOrder = requeueToFront
            ? await GetFrontQueueOrderAsync(connection, newestFirst, cancellationToken)
            : await GetExistingQueueOrderAsync(connection, queueUuid, cancellationToken);
        const string sql = UpdateDownloadTaskSqlPrefix + RequeueUpdateSetClause + @"
WHERE queue_uuid = @queueUuid
  -- Re-checked in the mutation itself: a cancellation landing after the SELECT above
  -- must not be overwritten by a non-manual requeue.
  AND (@originManual = 1 OR lower(status) NOT IN ('canceled', 'cancelled'))
RETURNING progress, progress_generation;";
        await using var command = new SqliteCommand(sql, connection);
        BindRequeueUpdate(command, queueUuid, queueOrder, origin == QueueRequeueOrigin.Manual, payloadJson, engine);
        double? publishedProgress = null;
        long? publishedGeneration = null;
        bool affected;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            affected = await reader.ReadAsync(cancellationToken);
            if (affected)
            {
                publishedProgress = reader.IsDBNull(0) ? null : reader.GetDouble(0);
                publishedGeneration = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            }
        }

        if (affected)
        {
            PublishQueueStateChanged(queueUuid, "queued", publishedProgress, publishedGeneration);
        }

        return affected;
    }

    private static void BindRequeueUpdate(
        SqliteCommand command,
        string queueUuid,
        int queueOrder,
        bool originManual,
        string? payloadJson,
        string? engine)
    {
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        command.Parameters.AddWithValue("queueOrder", queueOrder);
        command.Parameters.AddWithValue("originManual", originManual ? 1 : 0);
        command.Parameters.AddWithValue("payloadJson", string.IsNullOrWhiteSpace(payloadJson) ? DBNull.Value : payloadJson);
        command.Parameters.AddWithValue("engine", string.IsNullOrWhiteSpace(engine) ? DBNull.Value : engine);
    }

    private static bool IsCanceledStatus(string? status)
    {
        var normalized = (status ?? string.Empty).Trim().ToLowerInvariant();
        return normalized is "canceled" or "cancelled";
    }

    private static async Task<string?> GetStatusAsync(
        SqliteConnection connection,
        string queueUuid,
        CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT status
FROM download_task
WHERE queue_uuid = @queueUuid
LIMIT 1;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result as string;
    }

    public async Task UpdateProgressAsync(
        string queueUuid,
        double? progress,
        int? downloaded,
        int? failed,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET progress = COALESCE(@progress, progress),
    downloaded = COALESCE(@downloaded, downloaded),
    failed = COALESCE(@failed, failed),
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        command.Parameters.AddWithValue("progress", progress ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("downloaded", downloaded ?? (object)DBNull.Value);
        command.Parameters.AddWithValue(FailedParameterName, failed ?? (object)DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task UpdateProgressAsync(string queueUuid, double progress, CancellationToken cancellationToken = default)
    {
        return UpdateProgressAsync(queueUuid, progress, downloaded: null, failed: null, cancellationToken);
    }

    /// <summary>
    /// Attempt-scoped progress write: applies only when the row still carries the caller's
    /// progress generation. A late callback from a previous attempt (or a cancelled row) is
    /// rejected instead of resurrecting that attempt's percentage into the new one.
    /// Returns whether the write applied.
    /// </summary>
    public async Task<bool> UpdateProgressForGenerationAsync(
        string queueUuid,
        double? progress,
        int? downloaded,
        int? failed,
        long progressGeneration,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return false;
        }

        if (progress.HasValue)
        {
            progress = Math.Clamp(progress.Value, 0d, 100d);
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET progress = COALESCE(@progress, progress),
    downloaded = COALESCE(@downloaded, downloaded),
    failed = COALESCE(@failed, failed),
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid
  AND COALESCE(progress_generation, 0) = @progressGeneration
  AND lower(status) NOT IN ('canceled', 'cancelled');";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        command.Parameters.AddWithValue("progress", progress ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("downloaded", downloaded ?? (object)DBNull.Value);
        command.Parameters.AddWithValue(FailedParameterName, failed ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("progressGeneration", Math.Max(0L, progressGeneration));
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>
    /// Batch lookup of queue item existence and status for watchlist ledger ownership
    /// reconciliation. Returns only the requested uuids that still exist, keyed by uuid.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> GetLiveQueueUuidStatusesAsync(
        IReadOnlyCollection<string> queueUuids,
        CancellationToken cancellationToken = default)
    {
        var requested = queueUuids
            .Where(static uuid => !string.IsNullOrWhiteSpace(uuid))
            .Select(static uuid => uuid.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (requested.Count == 0)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new SqliteCommand(@"
SELECT queue_uuid, status
FROM download_task
WHERE lower(queue_uuid) IN (SELECT lower(value) FROM json_each(@uuidsJson));", connection);
        command.Parameters.AddWithValue("uuidsJson", System.Text.Json.JsonSerializer.Serialize(requested));
        var results = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results[reader.GetString(0)] = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
        }

        return results;
    }

    /// <summary>
    /// Batch lookup of the minimal queue state needed to present watchlist counts and verify
    /// pending-claim ownership. Unlike <see cref="GetTasksAsync"/>, this does not materialize
    /// payloads, progress, errors, track metadata, or unrelated queue rows.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, WatchlistQueueState>> GetWatchlistQueueStatesAsync(
        IReadOnlyCollection<string> queueUuids,
        CancellationToken cancellationToken = default)
    {
        var requested = queueUuids
            .Where(static uuid => !string.IsNullOrWhiteSpace(uuid))
            .Select(static uuid => uuid.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (requested.Count == 0)
        {
            return new Dictionary<string, WatchlistQueueState>(StringComparer.OrdinalIgnoreCase);
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new SqliteCommand(@"
SELECT queue_uuid, status, enrichment_status, move_status, updated_at
FROM download_task
WHERE lower(queue_uuid) IN (SELECT lower(value) FROM json_each(@uuidsJson));", connection);
        command.Parameters.AddWithValue("uuidsJson", System.Text.Json.JsonSerializer.Serialize(requested));
        var results = new Dictionary<string, WatchlistQueueState>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var state = new WatchlistQueueState(
                reader.GetString(0),
                reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                GetNullableString(reader, 2),
                GetNullableString(reader, 3),
                ParseTimestampOrUtcNow(GetNullableString(reader, 4)));
            results[state.QueueUuid] = state;
        }

        return results;
    }

    /// <summary>
    /// Full queue rows for the requested uuids only. Callers that own a small uuid set
    /// (for example the Watchlist batch gate, which owns its claims) must not materialize
    /// the whole download history just to resolve those rows.
    /// </summary>
    public async Task<IReadOnlyList<DownloadQueueItem>> GetTasksByUuidsAsync(
        IReadOnlyCollection<string> queueUuids,
        CancellationToken cancellationToken = default)
    {
        var requested = queueUuids
            .Where(static uuid => !string.IsNullOrWhiteSpace(uuid))
            .Select(static uuid => uuid.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (requested.Count == 0)
        {
            return Array.Empty<DownloadQueueItem>();
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT id, queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id,
       spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id,
       duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status,
       status, payload, progress, downloaded, failed, error, created_at, updated_at, final_destinations_json,
       qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id, progress_generation, matrix_lookup_failure_count, deferred_retry_cycle_started_at_utc
FROM download_task
WHERE lower(queue_uuid) IN (SELECT lower(value) FROM json_each(@uuidsJson));";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("uuidsJson", System.Text.Json.JsonSerializer.Serialize(requested));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<DownloadQueueItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadItem(reader));
        }

        return items;
    }

    public async Task<DownloadQueueItem?> GetByUuidAsync(string queueUuid, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return null;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT id, queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id,
       spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id,
       duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status,
       status, payload, progress, downloaded, failed, error, created_at, updated_at, final_destinations_json,
       qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id,
        retry_attempt_count, retry_next_at, retry_reason, progress_generation, matrix_lookup_failure_count, deferred_retry_cycle_started_at_utc
FROM download_task
WHERE queue_uuid = @queueUuid
LIMIT 1;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadItem(reader);
    }

    public async Task<DownloadQueueItem?> DequeueNextAsync(string engine, bool newestFirst, CancellationToken cancellationToken = default)
    {
        return await DequeueNextCoreAsync(
            newestFirst,
            command => command.Parameters.AddWithValue("engine", engine),
            "AND engine = @engine",
            cancellationToken);
    }

    public async Task<DownloadQueueItem?> DequeueNextAnyAsync(bool newestFirst, CancellationToken cancellationToken = default)
    {
        return await DequeueNextCoreAsync(newestFirst, null, string.Empty, cancellationToken);
    }

    public async Task<DownloadQueueItem?> DequeueNextAnyExceptAsync(
        IReadOnlyCollection<string> excludedEngines,
        bool newestFirst,
        CancellationToken cancellationToken = default)
    {
        if (excludedEngines.Count == 0)
        {
            return await DequeueNextAnyAsync(newestFirst, cancellationToken);
        }

        var placeholders = string.Join(", ", excludedEngines.Select((_, index) => $"@exclude{index}"));
        return await DequeueNextCoreAsync(
            newestFirst,
            command =>
            {
                var indexer = 0;
                foreach (var engine in excludedEngines)
                {
                    command.Parameters.AddWithValue($"exclude{indexer}", engine.Trim().ToLowerInvariant());
                    indexer++;
                }
            },
            $"AND lower(engine) NOT IN ({placeholders})",
            cancellationToken);
    }

    public async Task<DownloadQueueItem?> DequeueNextWithPublicEngineLimitAsync(
        IReadOnlyCollection<string> publicEngines,
        bool newestFirst,
        CancellationToken cancellationToken = default)
    {
        if (publicEngines.Count == 0)
        {
            return await DequeueNextAnyAsync(newestFirst, cancellationToken);
        }

        await DequeueGate.WaitAsync(cancellationToken);
        try
        {
            await EnsureSchemaAsync(cancellationToken);
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            var normalizedEngines = publicEngines
                .Where(engine => !string.IsNullOrWhiteSpace(engine))
                .Select(engine => engine.Trim().ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (normalizedEngines.Length == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            var publicEnginePlaceholders = string.Join(", ", normalizedEngines.Select((_, index) => $"@publicEngine{index}"));
            var hasRunningPublicEngine = await HasRunningPublicEngineAsync(
                connection,
                transaction,
                normalizedEngines,
                publicEnginePlaceholders,
                cancellationToken);
            var extraWhereClause = hasRunningPublicEngine
                ? $"AND lower(engine) NOT IN ({publicEnginePlaceholders})"
                : string.Empty;

            var sql = BuildDequeueSelectSql(newestFirst, extraWhereClause);
            await using var selectCommand = new SqliteCommand(sql, connection, transaction);
            BindPublicEngineParameters(selectCommand, normalizedEngines);

            await using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            var item = ReadItem(reader);
            await UpdateDequeuedItemStatusAsync(connection, transaction, item.Id, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return item with { Status = QueueStatusRunning };
        }
        finally
        {
            DequeueGate.Release();
        }
    }

    public async Task<IReadOnlyList<DownloadQueueItem>> GetTasksAsync(string? engine = null, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT id, queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id,
       spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id,
       duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status,
       status, payload, progress, downloaded, failed, error, created_at, updated_at, final_destinations_json,
       qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id, progress_generation, matrix_lookup_failure_count, deferred_retry_cycle_started_at_utc
FROM download_task
WHERE (@engine IS NULL OR engine = @engine)
ORDER BY (queue_order IS NULL), queue_order ASC, created_at;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("engine", (object?)engine ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<DownloadQueueItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadItem(reader));
        }

        return items;
    }

    /// <summary>
    /// Final failed items created or last updated after <paramref name="sinceUtc"/>. Terminal failure
    /// statuses only: cancelled, unavailable, retry-waiting and successful rows are excluded.
    /// </summary>
    public async Task<IReadOnlyList<DownloadQueueItem>> GetFinalFailuresSinceAsync(
        DateTimeOffset sinceUtc,
        DateTimeOffset untilUtc,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT id, queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id,
       spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id,
       duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status,
       status, payload, progress, downloaded, failed, error, created_at, updated_at, final_destinations_json,
       qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id, progress_generation, matrix_lookup_failure_count, deferred_retry_cycle_started_at_utc
FROM download_task
WHERE lower(status) IN ('failed', 'error') AND updated_at >= @since AND updated_at <= @until";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("@since", sinceUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@until", untilUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<DownloadQueueItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadItem(reader));
        }

        return items;
    }

    public async Task<IReadOnlyList<DownloadQueueItem>> GetCompletedTasksAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT id, queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id,
       spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id,
       duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status,
       status, payload, progress, downloaded, failed, error, created_at, updated_at, final_destinations_json,
       qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id, progress_generation, matrix_lookup_failure_count, deferred_retry_cycle_started_at_utc
FROM download_task
WHERE lower(status) IN ('completed', 'complete', 'finished')
ORDER BY updated_at ASC, id ASC;";
        await using var command = new SqliteCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<DownloadQueueItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadItem(reader));
        }

        return items;
    }

    /// <summary>
    /// Completed queue rows that can carry Watchlist finalization evidence: rows referenced
    /// by a watchlist claim uuid, or rows whose payload has watchlist context (every context
    /// property name contains "watchlist", so the SQL prefilter has no false negatives).
    /// Terminal non-candidates are never materialized.
    /// </summary>
    public async Task<IReadOnlyList<DownloadQueueItem>> GetCompletedWatchlistCandidatesAsync(
        IReadOnlyCollection<string> claimedQueueUuids,
        CancellationToken cancellationToken = default)
    {
        var requested = claimedQueueUuids
            .Where(static uuid => !string.IsNullOrWhiteSpace(uuid))
            .Select(static uuid => uuid.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT id, queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id,
       spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id,
       duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status,
       status, payload, progress, downloaded, failed, error, created_at, updated_at, final_destinations_json,
       qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id, progress_generation, matrix_lookup_failure_count, deferred_retry_cycle_started_at_utc
FROM download_task
WHERE lower(status) IN ('completed', 'complete')
  AND (lower(queue_uuid) IN (SELECT lower(value) FROM json_each(@uuidsJson))
       OR lower(COALESCE(payload, '')) LIKE '%watchlist%')
ORDER BY updated_at ASC, id ASC;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("uuidsJson", System.Text.Json.JsonSerializer.Serialize(requested));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<DownloadQueueItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadItem(reader));
        }

        return items;
    }

    public async Task<IReadOnlyList<string>> GetPipelineOwnedPayloadPathsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT payload
FROM download_task
WHERE lower(status) IN ('resolving', 'queued', 'inqueue', 'running', 'downloading', 'paused', 'retrying')
   OR (
        lower(status) IN ('completed', 'complete')
        AND (
            lower(COALESCE(enrichment_status, '')) NOT IN ('completed', 'not_required')
            OR lower(COALESCE(move_status, '')) NOT IN ('verified', 'not_required')
        )
   );";
        await using var command = new SqliteCommand(sql, connection);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            AddPayloadPaths(GetNullableString(reader, 0), paths);
        }

        return paths.ToList();
    }

    public async Task<IReadOnlyList<DownloadQueueItem>> GetPreResolutionWindowAsync(
        bool newestFirst,
        int limit,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var direction = newestFirst ? "DESC" : "ASC";
        var sql = BuildPreResolutionWindowSql(direction);
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, 25));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<DownloadQueueItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadItem(reader));
        }

        return items;
    }

    public async Task<IReadOnlyList<DownloadQueueItem>> GetActivitiesTasksAsync(
        int terminalItemLimit,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var sql = BuildActivitiesQueueSql();
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("terminalLimit", Math.Max(0, terminalItemLimit));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<DownloadQueueItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadItem(reader));
        }

        return items;
    }

    public async Task<IReadOnlyList<DownloadQueueItem>> GetRunningTasksOlderThanAsync(
        TimeSpan age,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
	SELECT id, queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id,
	       spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id,
	       duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status,
	       status, payload, progress, downloaded, failed, error, created_at, updated_at, final_destinations_json,
	       qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id, progress_generation, matrix_lookup_failure_count, deferred_retry_cycle_started_at_utc
	FROM download_task
	WHERE status = 'running'
  AND updated_at <= datetime('now', '-' || @ageSeconds || ' seconds')
ORDER BY updated_at ASC;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("ageSeconds", Math.Max(1, (int)Math.Ceiling(age.TotalSeconds)));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<DownloadQueueItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadItem(reader));
        }

        return items;
    }

    public async Task<int> GetQueuedCountAsync(string engine, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT COUNT(*)
FROM download_task
WHERE status IN ('queued', 'resolving')
  AND engine = @engine;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("engine", engine);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? 0 : Convert.ToInt32(result);
    }

    public async Task<int> GetQueuedCountAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT COUNT(*)
FROM download_task
WHERE status IN ('queued', 'resolving');";
        await using var command = new SqliteCommand(sql, connection);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? 0 : Convert.ToInt32(result);
    }

    public Task<bool> ScheduleRetryAsync(
        string queueUuid,
        string engine,
        string reason,
        int maxAttempts,
        CancellationToken cancellationToken = default)
        => ScheduleRetryAsync(
            new DownloadQueueRetryRequest(queueUuid, engine, reason, maxAttempts),
            cancellationToken);

    public async Task<bool> ScheduleRetryAsync(
        DownloadQueueRetryRequest request,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        // A failed attempt with budget remaining returns straight to the QUEUED state; there is
        // no separate retry state. The queue worker orders dequeue by the attempt counter first
        // (lowest pass first), so this row cannot overtake files still awaiting their first
        // attempt. There is no per-retry timer: the pass itself spaces retries. Scheduling this
        // ordinary retry also ends any consecutive matrix-lookup streak: the execution that
        // produced it answered (or failed in acquisition), so it is not another unanswered
        // catalogue execution. Only an executed attempt (or a caller-marked failure) may
        // schedule, so a queued row awaiting its first execution can never double-book a pass.
        const string sql = @"
UPDATE download_task
SET status = 'queued',
    progress = 0,
    progress_generation = COALESCE(progress_generation, 0) + 1,
    downloaded = 0,
    failed = 0,
    payload = COALESCE(@payloadJson, payload),
    engine = COALESCE(@preparedEngine, engine),
    retry_next_at = CASE
        WHEN @minimumDelaySeconds > 0 THEN strftime(
            '%Y-%m-%dT%H:%M:%fZ',
            'now',
            '+' || @minimumDelaySeconds || ' seconds')
        ELSE NULL END,
    retry_attempt_count = retry_attempt_count + 1,
    matrix_lookup_failure_count = 0,
    retry_reason = @reason,
    retry_engine = @engine,
    error = @reason,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid
  AND retry_attempt_count < @maxAttempts
  AND lower(status) IN ('running', 'downloading', 'retrying', 'failed')
RETURNING progress, progress_generation;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("preparedEngine", string.IsNullOrWhiteSpace(request.PreparedEngine) ? DBNull.Value : request.PreparedEngine);
        command.Parameters.AddWithValue("payloadJson", string.IsNullOrWhiteSpace(request.PayloadJson) ? DBNull.Value : request.PayloadJson);
        command.Parameters.AddWithValue("maxAttempts", Math.Max(0, request.MaxAttempts));
        // A provider-imposed minimum delay gates the requeued row in the queued state; the
        // ordinary pass ordering spaces retries when no provider window applies.
        command.Parameters.AddWithValue("minimumDelaySeconds", Math.Max(0L, (long)Math.Ceiling(request.MinimumDelay?.TotalSeconds ?? 0)));
        command.Parameters.AddWithValue("reason", request.Reason ?? string.Empty);
        command.Parameters.AddWithValue("engine", request.Engine ?? string.Empty);
        command.Parameters.AddWithValue("queueUuid", request.QueueUuid);
        double? publishedProgress = null;
        long? publishedGeneration = null;
        bool affected;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            affected = await reader.ReadAsync(cancellationToken);
            if (affected)
            {
                publishedProgress = reader.IsDBNull(0) ? null : reader.GetDouble(0);
                publishedGeneration = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            }
        }

        if (affected)
        {
            PublishQueueStateChanged(request.QueueUuid, "queued", publishedProgress, publishedGeneration);
        }
        return affected;
    }

    /// <summary>
    /// Extends a scheduled retry to a provider cooldown instant. A deferral that follows an
    /// actual execution (the row is executing, carries a reserved retry engine,
    /// or already consumed attempts) consumes one retry attempt and is refused once the
    /// attempt budget is spent — otherwise provider-side waits (e.g. session verification
    /// that needs user action) would defer forever without ever failing. A deferral of a
    /// never-executed hold (queued/resolving, no reserved attempt) stays budget-free.
    /// An already-later due time is preserved so a shorter cooldown cannot pull work forward.
    /// </summary>
    public async Task<bool> DeferRetryAsync(
        string queueUuid, string reason, DateTimeOffset until, int maxAttempts,
        CancellationToken cancellationToken = default,
        string? preparedPayloadJson = null, string? preparedEngine = null)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        // A deferred retry is held in the QUEUED state with a future eligibility instant; there
        // is no separate retry state. When the cooldown expires the row re-enters with a fresh
        // pass budget — including for a row whose budget was already spent, per the
        // deferred-retries-are-fresh rule — and it KEEPS its queued position: only the pass
        // counter decides when it runs, never a position change. Settled rows
        // (paused/canceled/completed/unavailable) are never eligible here.
        const string sql = @"
UPDATE download_task
SET status = 'queued',
    progress = 0,
    progress_generation = COALESCE(progress_generation, 0) + 1,
    downloaded = 0,
    failed = 0,
    payload = COALESCE(@preparedPayload, payload),
    engine = COALESCE(@preparedEngine, engine),
    retry_attempt_count = 0,
    retry_next_at = CASE
        WHEN retry_next_at IS NULL OR @until > retry_next_at THEN @until
        ELSE retry_next_at END,
    deferred_retry_cycle_started_at_utc = NULL,
    retry_reason = @reason,
    retry_engine = COALESCE(@preparedEngine, retry_engine),
    error = @reason,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid
  AND " + DeferralEligibleStatusSqlCondition + @"
RETURNING progress, progress_generation;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("until",
            until.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("reason", reason ?? string.Empty);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        command.Parameters.AddWithValue("maxAttempts", Math.Max(0, maxAttempts));
        command.Parameters.AddWithValue("preparedPayload", string.IsNullOrWhiteSpace(preparedPayloadJson) ? DBNull.Value : preparedPayloadJson);
        command.Parameters.AddWithValue("preparedEngine", string.IsNullOrWhiteSpace(preparedEngine) ? DBNull.Value : preparedEngine);
        double? publishedProgress = null;
        long? publishedGeneration = null;
        bool affected;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            affected = await reader.ReadAsync(cancellationToken);
            if (affected)
            {
                publishedProgress = reader.IsDBNull(0) ? null : reader.GetDouble(0);
                publishedGeneration = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            }
        }

        if (affected)
        {
            PublishQueueStateChanged(queueUuid, "queued", publishedProgress, publishedGeneration);
        }
        return affected;
    }

    public enum MatrixLookupScheduleResult
    {
        NotEligible,
        Scheduled,
        ExhaustedUnavailable
    }

    /// <summary>
    /// Records one catalogue execution that failed before answering. Executions one
    /// through eight wait for the next matrix recheck while staying QUEUED with a future
    /// eligibility instant; the ninth execution (48 hours after the first failure) becomes
    /// Unavailable instead. The fast retry budget is untouched: this is a separate
    /// matrix-update schedule, and the recheck re-enters with a fresh budget while keeping
    /// its queued position.
    /// </summary>
    public async Task<MatrixLookupScheduleResult> ScheduleMatrixLookupRetryAsync(
        string queueUuid,
        string engine,
        string reason,
        DateTimeOffset nextCheckAtUtc,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return MatrixLookupScheduleResult.NotEligible;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET progress = 0,
    downloaded = 0,
    failed = 0,
    progress_generation = COALESCE(progress_generation, 0) + 1,
    matrix_lookup_failure_count = COALESCE(matrix_lookup_failure_count, 0) + 1,
    status = CASE
        WHEN COALESCE(matrix_lookup_failure_count, 0) + 1 >= @maxExecutions THEN 'unavailable'
        ELSE 'queued' END,
    retry_attempt_count = CASE
        WHEN COALESCE(matrix_lookup_failure_count, 0) + 1 >= @maxExecutions THEN retry_attempt_count
        ELSE 0 END,
    retry_next_at = CASE
        WHEN COALESCE(matrix_lookup_failure_count, 0) + 1 >= @maxExecutions THEN NULL
        ELSE @nextCheckAt END,
    deferred_retry_cycle_started_at_utc = NULL,
    retry_reason = CASE
        WHEN COALESCE(matrix_lookup_failure_count, 0) + 1 >= @maxExecutions THEN NULL
        ELSE '" + MatrixLookupRetryReason + @"' END,
    retry_engine = @engine,
    error = @reason,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid
  AND COALESCE(matrix_lookup_failure_count, 0) < @maxExecutions
  AND lower(status) NOT IN ('completed', 'complete', 'finished', 'canceled', 'cancelled', 'paused', 'unavailable')
RETURNING status;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        command.Parameters.AddWithValue("engine", string.IsNullOrWhiteSpace(engine) ? "unknown" : engine);
        command.Parameters.AddWithValue("reason", reason ?? string.Empty);
        command.Parameters.AddWithValue("nextCheckAt", nextCheckAtUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("maxExecutions", FallbackFailureClassifier.MatrixLookupMaxExecutions);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return MatrixLookupScheduleResult.NotEligible;
        }

        var status = reader.GetString(0);
        PublishQueueStateChanged(queueUuid, status);
        return string.Equals(status, "unavailable", StringComparison.OrdinalIgnoreCase)
            ? MatrixLookupScheduleResult.ExhaustedUnavailable
            : MatrixLookupScheduleResult.Scheduled;
    }

    public async Task ClearMatrixLookupFailuresAsync(
        string queueUuid,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new SqliteCommand(
            "UPDATE download_task SET matrix_lookup_failure_count = 0 WHERE queue_uuid = @queueUuid;",
            connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// True while download work is intentionally not yet eligible for the worker: a row
    /// waiting out a provider cooldown or matrix recheck (queued with a future retry_next_at),
    /// or a legacy retry_waiting row that has not been migrated yet. Automatic retry release
    /// no longer exists as a sweep for these rows; the queue worker wakes on their due time.
    /// </summary>
    public async Task<bool> HasScheduledRetriesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new SqliteCommand(@"
SELECT 1 FROM download_task
WHERE lower(status) = 'retry_waiting'
   OR (retry_next_at IS NOT NULL AND datetime(retry_next_at) > datetime('now')
       AND lower(status) IN ('queued', 'resolving', 'inqueue', 'running', 'downloading', 'retrying'))
LIMIT 1;", connection);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <summary>
    /// The earliest instant at which an eligibility-gated queued row (provider cooldown or
    /// matrix recheck) becomes dequeueable, or null when no row is waiting on a future time.
    /// The queue worker waits on this instead of exiting, so the retry releases itself.
    /// </summary>
    public async Task<DateTimeOffset?> GetEarliestRetryDueUtcAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new SqliteCommand(@"
SELECT MIN(retry_next_at)
FROM download_task
WHERE retry_next_at IS NOT NULL
  AND datetime(retry_next_at) > datetime('now')
  AND lower(status) IN ('queued', 'retry_waiting', 'resolving', 'inqueue');", connection);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is string stored && DateTimeOffset.TryParse(
            stored, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    /// <summary>
    /// One-time compatibility conversion for rows persisted by the removed retry-waiting
    /// lifecycle: they return to the queued state with their attempt counter and eligibility
    /// instant preserved, so no row is stranded or granted a fresh budget by the upgrade.
    /// New deferrals use the fresh-entry transition instead.
    /// </summary>
    public async Task<int> MigrateLegacyRetryWaitingRowsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var uuids = new List<string>();
        var manualSoulseekUuids = new List<string>();
        await using (var select = new SqliteCommand(
            "SELECT queue_uuid, payload FROM download_task WHERE lower(status) = 'retry_waiting';", connection))
        {
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var uuid = GetNullableString(reader, 0);
                if (string.IsNullOrWhiteSpace(uuid)) continue;
                uuids.Add(uuid);
                var payload = QueuePreResolutionPayload.ParseOrEmpty(GetNullableString(reader, 1));
                if (SoulseekPinnedCandidatePolicy.IsManualSelection(payload))
                {
                    manualSoulseekUuids.Add(uuid);
                }
            }
        }

        if (uuids.Count == 0)
        {
            return 0;
        }

        // A manually selected Soulseek peer must never come back queued automatically: the
        // removed release sweep settled those rows as failed, and the migration preserves that.
        var settled = manualSoulseekUuids.Count;
        var excluded = string.Empty;
        if (settled > 0)
        {
            excluded = " AND queue_uuid NOT IN ("
                + string.Join(",", manualSoulseekUuids.Select((_, index) => $"@manual{index}")) + ")";
            await using var settle = new SqliteCommand(@"
UPDATE download_task
SET status = 'failed',
    retry_next_at = NULL,
    deferred_retry_cycle_started_at_utc = NULL,
    updated_at = CURRENT_TIMESTAMP
WHERE lower(status) = 'retry_waiting'
  AND queue_uuid IN (" + string.Join(",", manualSoulseekUuids.Select((_, index) => $"@manual{index}")) + ");", connection);
            for (var index = 0; index < manualSoulseekUuids.Count; index++)
            {
                settle.Parameters.AddWithValue($"manual{index}", manualSoulseekUuids[index]);
            }

            await settle.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var update = new SqliteCommand(@"
UPDATE download_task
SET status = 'queued',
    progress_generation = COALESCE(progress_generation, 0) + 1,
    deferred_retry_cycle_started_at_utc = NULL,
    updated_at = CURRENT_TIMESTAMP
WHERE lower(status) = 'retry_waiting'" + excluded + ";", connection);
        if (settled > 0)
        {
            for (var index = 0; index < manualSoulseekUuids.Count; index++)
            {
                update.Parameters.AddWithValue($"manual{index}", manualSoulseekUuids[index]);
            }
        }

        var migrated = await update.ExecuteNonQueryAsync(cancellationToken);
        foreach (var uuid in uuids)
        {
            PublishQueueStateChanged(uuid, manualSoulseekUuids.Contains(uuid) ? "failed" : "queued");
        }

        return settled + migrated;
    }

    /// <summary>
    /// Sets the durable attempt counter when a verification release grants a bounded budget.
    /// Never reopens a terminal cancelled row.
    /// </summary>
    public async Task SetRetryAttemptCountAsync(
        string queueUuid,
        int retryAttemptCount,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new SqliteCommand(
            "UPDATE download_task SET retry_attempt_count = @count WHERE queue_uuid = @uuid "
            + "AND lower(status) NOT IN ('canceled','cancelled');", connection);
        command.Parameters.AddWithValue("count", Math.Max(0, retryAttemptCount));
        command.Parameters.AddWithValue("uuid", queueUuid);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ClearRetryScheduleAsync(
        string queueUuid,
        bool resetAttempts,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET retry_attempt_count = CASE WHEN @resetAttempts = 1 THEN 0 ELSE retry_attempt_count END,
    retry_next_at = NULL,
    retry_reason = NULL,
    retry_engine = NULL,
    deferred_retry_cycle_started_at_utc = NULL,
    matrix_lookup_failure_count = CASE WHEN @resetAttempts = 1 THEN 0 ELSE matrix_lookup_failure_count END
WHERE queue_uuid = @queueUuid;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("resetAttempts", resetAttempts ? 1 : 0);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> GetRunnableDownloadCountAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT COUNT(*)
FROM download_task
WHERE lower(status) IN ('inqueue', 'running', 'downloading', 'retrying')
   OR (lower(status) = 'queued' AND " + QueuedItemReadyForDownloadSqlCondition + @");";
        await using var command = new SqliteCommand(sql, connection);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? 0 : Convert.ToInt32(result);
    }

    public async Task<DownloadQueueStatusCounts> GetStatusCountsAsync(
        DateTimeOffset completedSinceUtc,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT
    SUM(CASE WHEN lower(status) IN ('running', 'downloading', 'inprogress', 'retrying') THEN 1 ELSE 0 END),
    SUM(CASE WHEN lower(status) IN ('completed', 'complete', 'finished')
              AND updated_at >= @completedSinceUtc THEN 1 ELSE 0 END)
FROM download_task;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("completedSinceUtc", completedSinceUtc.ToString("O"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new DownloadQueueStatusCounts(0, 0);
        }
        return new DownloadQueueStatusCounts(
            reader.IsDBNull(0) ? 0 : reader.GetInt32(0),
            reader.IsDBNull(1) ? 0 : reader.GetInt32(1));
    }

    public async Task<bool> HasActiveDownloadsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT 1
FROM download_task
	WHERE lower(status) IN ('queued', 'resolving', 'preparing', 'prepared', 'inqueue', 'running', 'downloading', 'paused', 'retrying')
	LIMIT 1;";
        await using var command = new SqliteCommand(sql, connection);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is not null && result is not DBNull;
    }

    /// <summary>
    /// True while any file is still awaiting or undergoing an attempt in the active
    /// download queue: queued (including rows not yet ready to dequeue, e.g. still
    /// resolving their identity), resolving, or processor-owned. Retry-waiting,
    /// paused, terminal and held rows do not count. Automatic retry releases gate on
    /// this so a failed file is only retried after the whole active queue has been
    /// tried: the next untried file always takes over before any retry runs.
    /// </summary>
    public async Task<bool> HasQueuedOrInProgressDownloadsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT 1
FROM download_task
WHERE lower(status) IN ('queued', 'resolving', 'inqueue', 'running', 'downloading', 'retrying')
LIMIT 1;";
        await using var command = new SqliteCommand(sql, connection);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is not null && result is not DBNull;
    }

    /// <summary>
    /// Orchestration-specific acquisition activity. Unlike the broad membership check used by
    /// manual/UI guards, this excludes unowned paused rows, future retry rows and held/prepared
    /// rows that cannot currently be dequeued. Genuine resolution and processor-owned execution
    /// still count, matching the readiness predicate used by dequeue and runnable counts.
    /// </summary>
    public async Task<bool> HasActiveAcquisitionWorkAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT 1
FROM download_task
WHERE lower(status) IN ('resolving', 'inqueue', 'running', 'downloading', 'retrying')
   OR (lower(status) = 'queued' AND " + QueuedItemReadyForDownloadSqlCondition + @")
LIMIT 1;";
        await using var command = new SqliteCommand(sql, connection);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is not null && result is not DBNull;
    }

    public async Task<int> ReleaseEnhancementBatchAsync(
        string enhancementBatchId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(enhancementBatchId))
        {
            return 0;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET status = 'queued',
    error = NULL,
    updated_at = CURRENT_TIMESTAMP
WHERE lower(status) = 'enhancement_held'
  AND json_valid(payload)
  AND lower(COALESCE(
      json_extract(payload, '$.EnhancementBatchId'),
      json_extract(payload, '$.enhancementBatchId'),
      '')) = lower(@batchId);";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("batchId", enhancementBatchId.Trim());
        var released = await command.ExecuteNonQueryAsync(cancellationToken);
        return released;
    }

    public async Task<int> CancelEnhancementBatchAsync(
        string enhancementBatchId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(enhancementBatchId))
        {
            return 0;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET status = 'canceled',
    failed = 1,
    error = @reason,
    updated_at = CURRENT_TIMESTAMP
WHERE lower(status) = 'enhancement_held'
  AND json_valid(payload)
  AND lower(COALESCE(
      json_extract(payload, '$.EnhancementBatchId'),
      json_extract(payload, '$.enhancementBatchId'),
      '')) = lower(@batchId);";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("batchId", enhancementBatchId.Trim());
        command.Parameters.AddWithValue("reason", string.IsNullOrWhiteSpace(reason)
            ? "Enhancement batch was not released."
            : reason.Trim());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> CancelOrphanedEnhancementBatchesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET status = 'canceled',
    failed = 1,
    error = 'Enhancement batch was interrupted before admission completed.',
    updated_at = CURRENT_TIMESTAMP
WHERE lower(status) = 'enhancement_held';";
        await using var command = new SqliteCommand(sql, connection);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> HasActiveDownloadPipelineAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT 1
FROM download_task
WHERE lower(status) IN ('queued', 'resolving', 'preparing', 'prepared', 'inqueue', 'running', 'downloading', 'paused', 'retrying')
   OR (
       lower(status) IN ('completed', 'complete')
       AND destination_folder_id IS NOT NULL
       AND (
           lower(COALESCE(move_status, '')) = 'running'
           OR lower(COALESCE(enrichment_status, '')) = 'running'
           OR (
               datetime(updated_at) >= datetime(@postDownloadLeaseUtc)
               AND (
                   lower(COALESCE(move_status, '')) IN ('', 'pending')
                   OR lower(COALESCE(enrichment_status, '')) IN ('', 'pending')
               )
           )
       )
   )
LIMIT 1;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue(
            "postDownloadLeaseUtc",
            (DateTimeOffset.UtcNow - DownloadQueueRecoveryPolicy.PostDownloadPendingLease).ToString("O"));
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is not null && result is not DBNull;
    }

    public async Task<int> RecoverExpiredPostDownloadPipelineStatesAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET move_status=CASE
        WHEN lower(COALESCE(move_status, ''))='running' THEN 'pending'
        ELSE move_status END,
    enrichment_status=CASE
        WHEN lower(COALESCE(enrichment_status, ''))='running' THEN 'pending'
        ELSE enrichment_status END
WHERE lower(status) IN ('completed', 'complete')
  AND destination_folder_id IS NOT NULL
  AND (
      lower(COALESCE(move_status, ''))='running'
      OR lower(COALESCE(enrichment_status, ''))='running'
  );";
        await using var command = new SqliteCommand(sql, connection);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<DownloadQueueItem>> GetPostDownloadRecoveryCandidatesAsync(
        CancellationToken cancellationToken = default)
    {
        var items = await GetTasksAsync(cancellationToken: cancellationToken);
        return items.Where(IsPostDownloadRecoveryCandidate).ToList();
    }

    public async Task PromoteToPendingPostDownloadAsync(
        string queueUuid,
        long? destinationFolderId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET status = 'completed',
    failed = 0,
    downloaded = 1,
    progress = 100,
    error = NULL,
    destination_folder_id = COALESCE(@destinationFolderId, destination_folder_id),
    move_status = CASE
        WHEN lower(COALESCE(move_status, '')) IN ('" + MoveStatusMoved + @"', '" + MoveStatusVerified + @"', '" + MoveStatusNotRequired + @"') THEN move_status
        ELSE '" + MoveStatusPending + @"'
    END,
    enrichment_status = CASE
        WHEN lower(COALESCE(enrichment_status, '')) IN ('" + EnrichmentStatusCompleted + @"', '" + EnrichmentStatusNotRequired + @"') THEN enrichment_status
        ELSE '" + EnrichmentStatusPending + @"'
    END,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        command.Parameters.AddWithValue("destinationFolderId", (object?)destinationFolderId ?? DBNull.Value);
        var updated = await command.ExecuteNonQueryAsync(cancellationToken);
        if (updated > 0)
        {
            PublishQueueStateChanged(queueUuid, QueueStatusCompleted);
        }
    }

    private static bool IsPostDownloadRecoveryCandidate(DownloadQueueItem item)
    {
        if (DownloadStagingFileOwnership.ReadDestinationFolderId(item) is not > 0)
        {
            return false;
        }

        var status = item.Status?.Trim().ToLowerInvariant();
        if (status is QueueStatusRunning or "downloading" or StatusFailed or "retrying")
        {
            return true;
        }

        if (status is not QueueStatusCompleted and not "complete")
        {
            return false;
        }

        var enrichment = item.EnrichmentStatus?.Trim().ToLowerInvariant();
        var move = item.FinalizationStatus?.Trim().ToLowerInvariant();
        var enrichmentDone = enrichment is EnrichmentStatusCompleted or EnrichmentStatusNotRequired;
        var moveDone = move is MoveStatusVerified or MoveStatusNotRequired;
        return !enrichmentDone || !moveDone;
    }

    public async Task<bool> HasActiveWatchlistDownloadsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT 1
FROM download_task
WHERE (
      lower(status) IN ('queued', 'resolving', 'preparing', 'prepared', 'inqueue', 'running', 'downloading', 'paused', 'retrying')
      OR (
          lower(status) IN ('completed', 'complete')
          AND destination_folder_id IS NOT NULL
          AND (
              lower(COALESCE(move_status, '')) = 'running'
              OR lower(COALESCE(enrichment_status, '')) = 'running'
              OR (
                  datetime(updated_at) >= datetime(@postDownloadLeaseUtc)
                  AND (
                      lower(COALESCE(move_status, '')) IN ('', 'pending')
                      OR lower(COALESCE(enrichment_status, '')) IN ('', 'pending')
                  )
              )
          )
      )
  )
  AND json_valid(payload)
  AND (
      COALESCE(CAST(json_extract(payload, '$.WatchlistOrigin') AS TEXT), '') <> ''
      OR COALESCE(CAST(json_extract(payload, '$.watchlistOrigin') AS TEXT), '') <> ''
      OR COALESCE(CAST(json_extract(payload, '$.WatchlistSource') AS TEXT), '') <> ''
      OR COALESCE(CAST(json_extract(payload, '$.watchlistSource') AS TEXT), '') <> ''
      OR COALESCE(CAST(json_extract(payload, '$.WatchlistPlaylistId') AS TEXT), '') <> ''
      OR COALESCE(CAST(json_extract(payload, '$.watchlistPlaylistId') AS TEXT), '') <> ''
      OR COALESCE(CAST(json_extract(payload, '$.WatchlistTrackId') AS TEXT), '') <> ''
      OR COALESCE(CAST(json_extract(payload, '$.watchlistTrackId') AS TEXT), '') <> ''
  )
LIMIT 1;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue(
            "postDownloadLeaseUtc",
            (DateTimeOffset.UtcNow - DownloadQueueRecoveryPolicy.PostDownloadPendingLease).ToString("O"));
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is not null && result is not DBNull;
    }

    public async Task<bool> HasRunnableDownloadsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT 1
FROM download_task
WHERE lower(status) IN ('inqueue', 'running', 'downloading', 'retrying')
   OR (lower(status) = 'queued' AND " + QueuedItemReadyForDownloadSqlCondition + @")
LIMIT 1;";
        await using var command = new SqliteCommand(sql, connection);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is not null && result is not DBNull;
    }

    public async Task<bool> UpdateStatusAsync(string queueUuid, string status, string? error = null, int? downloaded = null, int? failed = null, double? progress = null, CancellationToken cancellationToken = default)
    {
        var completed = string.Equals(status, QueueStatusCompleted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "complete", StringComparison.OrdinalIgnoreCase);
        if (progress.HasValue)
        {
            progress = completed
                ? 100d
                : Math.Clamp(progress.Value, 0d, 95d);
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET status = @status,
    public_api_unverified_when_queued = CASE WHEN lower(@status) IN ('completed', 'complete', 'finished', 'canceled', 'cancelled') THEN 0 ELSE public_api_unverified_when_queued END,
    error = @error,
    downloaded = COALESCE(@downloaded, downloaded),
    failed = COALESCE(@failed, failed),
    progress = CASE
        WHEN @progress IS NOT NULL
            THEN @progress
        WHEN lower(@status) IN ('queued', 'inqueue', 'retrying', 'retry_waiting')
            THEN 0
        WHEN lower(@status) IN ('completed', 'complete')
            THEN 100
        ELSE progress
    END,
    progress_generation = COALESCE(progress_generation, 0)
        + CASE WHEN lower(@status) IN ('queued', 'inqueue', 'retrying', 'retry_waiting')
            THEN 1 ELSE 0 END,
    move_status = CASE
        WHEN lower(@status) IN ('completed', 'complete')
             AND destination_folder_id IS NOT NULL
            THEN '" + MoveStatusPending + @"'
        WHEN lower(@status) IN ('completed', 'complete')
             AND destination_folder_id IS NULL
            THEN '" + MoveStatusNotRequired + @"'
        ELSE move_status
    END,
    enrichment_status = CASE
        WHEN lower(@status) IN ('queued', 'inqueue', 'running', 'downloading', 'retrying')
             AND destination_folder_id IS NOT NULL
            THEN '" + EnrichmentStatusPending + @"'
        WHEN lower(@status) IN ('queued', 'inqueue', 'running', 'downloading', 'retrying')
             AND destination_folder_id IS NULL
            THEN '" + EnrichmentStatusNotRequired + @"'
        WHEN lower(@status) IN ('completed', 'complete')
             AND destination_folder_id IS NOT NULL
            THEN '" + EnrichmentStatusPending + @"'
        WHEN lower(@status) IN ('completed', 'complete')
             AND destination_folder_id IS NULL
            THEN '" + EnrichmentStatusNotRequired + @"'
        ELSE enrichment_status
    END,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid
  -- Durable cancellation: a cancelled row may only be touched by a cancelled target,
  -- so late failed/completed/progress callbacks cannot resurrect it.
  AND (lower(status) NOT IN ('canceled', 'cancelled') OR lower(@status) IN ('canceled', 'cancelled'))
RETURNING progress, progress_generation;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("error", (object?)error ?? DBNull.Value);
        command.Parameters.AddWithValue("downloaded", (object?)downloaded ?? DBNull.Value);
        command.Parameters.AddWithValue(FailedParameterName, (object?)failed ?? DBNull.Value);
        command.Parameters.AddWithValue("progress", (object?)progress ?? DBNull.Value);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        double? publishedProgress = null;
        long? publishedGeneration = null;
        bool updated;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            updated = await reader.ReadAsync(cancellationToken);
            if (updated)
            {
                publishedProgress = reader.IsDBNull(0) ? null : reader.GetDouble(0);
                publishedGeneration = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            }
        }

        if (updated)
        {
            await TryCleanupStagingForTerminalStatusAsync(connection, queueUuid, status, cancellationToken);
            PublishQueueStateChanged(queueUuid, status, publishedProgress, publishedGeneration);
        }

        return updated;
    }

    /// <summary>
    ///     Updates the status only when the row is not already terminal from the caller's
    ///     perspective (completed/complete/failed). Used by cancellation bookkeeping so a
    ///     completion landing between the decision read and this write cannot be overwritten.
    ///     Returns whether the update applied.
    /// </summary>
    public async Task<bool> UpdateStatusUnlessTerminalAsync(
        string queueUuid,
        string status,
        string? error = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET status = @status,
    error = @error,
    public_api_unverified_when_queued = CASE WHEN lower(@status) IN ('completed', 'complete', 'finished', 'canceled', 'cancelled') THEN 0 ELSE public_api_unverified_when_queued END,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid
  -- A completed, failed or conclusively unavailable row may not be overwritten by a cancellation.
  AND lower(status) NOT IN ('completed', 'complete', 'failed', 'unavailable')
  -- Durable cancellation contract, mirroring UpdateStatusAsync: a canceled row may only
  -- be rewritten as canceled.
  AND (lower(status) NOT IN ('canceled', 'cancelled') OR lower(@status) IN ('canceled', 'cancelled'));";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("error", (object?)error ?? DBNull.Value);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        var updated = await command.ExecuteNonQueryAsync(cancellationToken);
        if (updated > 0)
        {
            await TryCleanupStagingForTerminalStatusAsync(connection, queueUuid, status, cancellationToken);
            PublishQueueStateChanged(queueUuid, status);
        }

        return updated > 0;
    }

    private async Task TryCleanupStagingForTerminalStatusAsync(
        SqliteConnection connection,
        string queueUuid,
        string status,
        CancellationToken cancellationToken)
    {
        if (_stagingCleanupService == null || !IsStagingCleanupTerminalStatus(status))
        {
            return;
        }

        var payloadJson = await GetPayloadJsonAsync(connection, queueUuid, cancellationToken);
        if (HasRetainedAcquiredAudio(payloadJson))
        {
            return;
        }
        var protectedPaths = await GetActivePayloadPathsExceptAsync(connection, queueUuid, cancellationToken);
        DownloadStagingCleanupResult result;
        try
        {
            result = await _stagingCleanupService.CleanupAsync(queueUuid, payloadJson, protectedPaths, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            result = DownloadStagingCleanupResult.Failed(ex.Message, 0, 0, 0);
            _logger.LogWarning(
                ex,
                "Staging cleanup failed for queue item {QueueUuid}",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(queueUuid));
        }

        await UpdateStagingCleanupStatusAsync(connection, queueUuid, result, cancellationToken);
    }

    private static bool HasRetainedAcquiredAudio(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (!TryGetBooleanProperty(root, "AudioAcquired", "audioAcquired"))
            {
                return false;
            }

            var acquiredPath = TryGetStringProperty(root, "AcquiredAudioPath", "acquiredAudioPath");
            return !string.IsNullOrWhiteSpace(acquiredPath)
                   && File.Exists(DownloadPathResolver.ResolveIoPath(acquiredPath));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetBooleanProperty(JsonElement root, params string[] names)
    {
        var value = names
            .Select(name => root.TryGetProperty(name, out var property)
                && property.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? (bool?)property.GetBoolean()
                : null)
            .FirstOrDefault(candidate => candidate.HasValue);
        return value ?? false;
    }

    private static string? TryGetStringProperty(JsonElement root, params string[] names)
    {
        return names
            .Select(name => root.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null)
            .FirstOrDefault(value => value is not null);
    }

    private static async Task<List<string>> GetActivePayloadPathsExceptAsync(
        SqliteConnection connection,
        string queueUuid,
        CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT payload
FROM download_task
WHERE queue_uuid <> @queueUuid
  AND lower(status) IN ('resolving', 'queued', 'inqueue', 'running', 'downloading', 'paused', 'retrying');";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            AddPayloadPaths(GetNullableString(reader, 0), paths);
        }

        return paths.ToList();
    }

    private static bool IsStagingCleanupTerminalStatus(string status)
    {
        var normalized = status.Trim().ToLowerInvariant();
        return normalized is StatusFailed or "error" or "canceled" or "cancelled" or "unavailable";
    }

    private static async Task UpdateStagingCleanupStatusAsync(
        SqliteConnection connection,
        string queueUuid,
        DownloadStagingCleanupResult result,
        CancellationToken cancellationToken)
    {
        const string sql = @"
UPDATE download_task
SET staging_cleanup_status = @status,
    staging_cleanup_error = @error,
    staging_cleanup_at = CURRENT_TIMESTAMP,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("status", result.Status);
        command.Parameters.AddWithValue("error", (object?)result.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task PauseQueuedAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET status = 'paused',
    updated_at = CURRENT_TIMESTAMP
WHERE lower(status) IN ('queued', 'inqueue', 'resolving', 'retrying', 'retry_waiting');";
        await ExecuteNonQueryAsync(connection, sql, cancellationToken);
        PublishQueueStateChanged(string.Empty, "paused");
    }

    /// <summary>
    /// Global resume: every paused or canceled row becomes queued again under a new progress
    /// generation. Canceled rows also regain a fresh retry budget (mirroring manual retry);
    /// paused rows keep their existing attempt count. Returns the resumed queue uuids so the
    /// caller can clear cancellation-registry marks before the processor registers the work.
    /// </summary>
    public async Task<IReadOnlyList<string>> ResumePausedAndCanceledAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET status = 'queued',
    progress = 0,
    progress_generation = COALESCE(progress_generation, 0) + 1,
    downloaded = 0,
    failed = 0,
    error = NULL,
    retry_next_at = NULL,
    retry_reason = NULL,
    retry_engine = NULL,
    retry_attempt_count = CASE
        WHEN lower(status) IN ('canceled', 'cancelled') THEN 0
        ELSE retry_attempt_count END,
    deferred_retry_cycle_started_at_utc = NULL,
    matrix_lookup_failure_count = CASE
        WHEN lower(status) IN ('canceled', 'cancelled') THEN 0
        ELSE matrix_lookup_failure_count END,
    activities_cleared_at = NULL,
    updated_at = CURRENT_TIMESTAMP
WHERE lower(status) IN ('paused', 'canceled', 'cancelled')
RETURNING queue_uuid;";
        await using var command = new SqliteCommand(sql, connection);
        var resumed = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                resumed.Add(reader.GetString(0));
            }
        }

        if (resumed.Count > 0)
        {
            PublishQueueStateChanged(string.Empty, "queued");
        }

        return resumed;
    }

    public async Task<int> RecoverInterruptedPreResolutionAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET status = 'queued',
    progress = 0,
    progress_generation = COALESCE(progress_generation, 0) + 1,
    payload = CASE
        WHEN json_valid(payload) THEN json_set(
            payload,
            '$.ResolutionStatus', 'pending',
            '$.resolutionStatus', 'pending',
            '$.ResolutionError', '',
            '$.resolutionError', ''
        )
        ELSE payload
    END,
    error = NULL,
    updated_at = CURRENT_TIMESTAMP
WHERE status = 'resolving'
   OR (status = 'queued' AND " + ResolutionStatusSql + @" = 'resolving');";
        await using var command = new SqliteCommand(sql, connection);
        var affected = await command.ExecuteNonQueryAsync(cancellationToken);
        if (affected > 0)
        {
            PublishQueueStateChanged(string.Empty, "queued");
        }

        return affected;
    }

    private void PublishQueueStateChanged(
        string queueUuid,
        string status,
        double? progress = null,
        long? progressGeneration = null)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return;
        }

        _queueWakeSignal?.Pulse();
        var handler = QueueStateChanged;
        if (handler == null)
        {
            return;
        }

        try
        {
            handler(new QueueStateChangedEvent(queueUuid ?? string.Empty, status, progress, progressGeneration));
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            // Queue state notifications are best-effort and must never impact queue persistence.
        }
    }

    public async Task<bool> TryClaimStaleRunningAsync(
        string queueUuid,
        TimeSpan age,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return false;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid
  AND status = 'running'
  AND updated_at <= datetime('now', '-' || @ageSeconds || ' seconds');";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        command.Parameters.AddWithValue("ageSeconds", Math.Max(1, (int)Math.Ceiling(age.TotalSeconds)));
        var affected = await command.ExecuteNonQueryAsync(cancellationToken);
        return affected > 0;
    }

    private async Task<DownloadQueueItem?> DequeueNextCoreAsync(
        bool newestFirst,
        Action<SqliteCommand>? bindParameters,
        string extraWhereClause,
        CancellationToken cancellationToken)
    {
        await DequeueGate.WaitAsync(cancellationToken);
        try
        {
            await EnsureSchemaAsync(cancellationToken);
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            var sql = BuildDequeueSelectSql(newestFirst, extraWhereClause);
            await using var selectCommand = new SqliteCommand(sql, connection, transaction);
            bindParameters?.Invoke(selectCommand);
            await using var reader = await selectCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            var item = ReadItem(reader);
            await UpdateDequeuedItemStatusAsync(connection, transaction, item.Id, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return item with { Status = QueueStatusRunning };
        }
        finally
        {
            DequeueGate.Release();
        }
    }

    private static async Task<bool> HasRunningPublicEngineAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<string> publicEngines,
        string placeholders,
        CancellationToken cancellationToken)
    {
        var sql = BuildHasRunningPublicEngineSql(placeholders);
        await using var command = new SqliteCommand(sql, connection, transaction);
        BindPublicEngineParameters(command, publicEngines);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is not null and not DBNull;
    }

    private static string BuildPreResolutionWindowSql(string direction)
        => $@"
SELECT id, queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id,
       spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id,
       duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status,
       status, payload, progress, downloaded, failed, error, created_at, updated_at, final_destinations_json,
       qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id, progress_generation, matrix_lookup_failure_count, deferred_retry_cycle_started_at_utc
FROM download_task
WHERE lower(status) IN ('queued', 'resolving')
ORDER BY (queue_order IS NULL), queue_order {direction}, created_at {direction}, id {direction}
LIMIT @limit;";

    private static string BuildHasRunningPublicEngineSql(string placeholders)
        => $@"
SELECT 1
FROM download_task
WHERE status = 'running'
  AND lower(engine) IN ({placeholders})
LIMIT 1;";

    // One parameterized fragment. Callers bind @engine/@payload/@status; DBNull means "use the
    // stored column", so no SQL text is ever built from values.
    private const string PublicApiDependencySql =
        @"(lower(trim(COALESCE(@engine, engine))) IN ('qobuz', 'tidal', 'amazon', 'deezer') OR EXISTS (
            SELECT 1 FROM json_each(CASE WHEN json_valid(COALESCE(@payload, payload))
                THEN COALESCE(json_extract(COALESCE(@payload, payload), '$.FallbackPlan'), json_extract(COALESCE(@payload, payload), '$.fallbackPlan'), '[]')
                ELSE '[]' END) step
            WHERE CASE WHEN json_valid(step.value)
                THEN lower(trim(COALESCE(json_extract(step.value, '$.Engine'), json_extract(step.value, '$.engine'))))
                ELSE '' END IN ('qobuz', 'tidal', 'amazon', 'deezer')))";

    private const string PublicApiRetryEligibilityAssignment =
        @"public_api_unverified_when_queued = CASE
            WHEN lower(COALESCE(COALESCE(@status, status), '')) IN ('completed', 'complete', 'finished', 'canceled', 'cancelled') THEN 0
            WHEN " + PublicApiDependencySql + @" THEN 1
            ELSE public_api_unverified_when_queued END";

    private static void BindIfMissing(SqliteCommand command, string name, object? value)
    {
        var key = name.TrimStart('@');
        if (!command.Parameters.Contains(key) && !command.Parameters.Contains(name))
        {
            command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        }
    }

    private static string BuildFailedForVerificationRetrySql(bool requireUnverifiedFlag, bool verifiedEpoch = false)
    {
        const string baseSql = @"
SELECT queue_uuid
FROM download_task
WHERE lower(status) = 'failed'
  AND lower(COALESCE(status, '')) NOT IN ('canceled', 'cancelled')";
        const string unverifiedPredicate = @"
  AND public_api_unverified_when_queued = 1";
        const string orderBy = @"
ORDER BY COALESCE(last_queued_at_utc, created_at), id;";
        var epochPredicate = verifiedEpoch
            ? @" AND COALESCE(last_public_api_retry_verification_at_utc, '') < @verifiedAt
                   AND julianday(COALESCE(last_queued_at_utc, created_at)) <= julianday(@verifiedAt)"
            : string.Empty;
        return baseSql + (requireUnverifiedFlag ? unverifiedPredicate : string.Empty) + epochPredicate + orderBy;
    }

    private static void BindPublicEngineParameters(
        SqliteCommand command,
        IReadOnlyList<string> publicEngines)
    {
        for (var index = 0; index < publicEngines.Count; index++)
        {
            command.Parameters.AddWithValue($"publicEngine{index}", publicEngines[index]);
        }
    }

    private static string BuildDequeueSelectSql(bool newestFirst, string extraWhereClause)
    {
        var orderBy = newestFirst ? "DESC" : "ASC";
        var queueOrderBy = newestFirst ? "DESC" : "ASC";
        return $@"
WITH queue_head AS (
	SELECT id, queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id,
	       spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id,
	       duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status,
	       status, payload, progress, downloaded, failed, error, created_at, updated_at, final_destinations_json,
	       qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id, progress_generation, matrix_lookup_failure_count, deferred_retry_cycle_started_at_utc
	FROM download_task
	WHERE status = 'queued'
      AND {QueuedItemReadyForDownloadSqlCondition}
      -- Rows waiting out a provider cooldown or matrix recheck stay queued with a future
      -- eligibility instant; they are skipped until it is due.
      AND (retry_next_at IS NULL OR datetime(retry_next_at) <= datetime('now'))
ORDER BY (queue_order IS NULL), retry_attempt_count ASC, queue_order {queueOrderBy}, created_at {orderBy}, id {orderBy}
LIMIT 1
)
SELECT id, queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id,
       spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id,
       duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status,
       status, payload, progress, downloaded, failed, error, created_at, updated_at, final_destinations_json,
       qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id, progress_generation, matrix_lookup_failure_count, deferred_retry_cycle_started_at_utc
FROM queue_head
WHERE 1 = 1
  {extraWhereClause};";
    }

    private static string BuildActivitiesQueueSql()
    {
        const string selectedColumns = @"
	id, queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id,
	spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id,
	duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status,
	status, payload, progress, downloaded, failed, error, created_at, updated_at, final_destinations_json,
	qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id,
	retry_attempt_count, retry_next_at, retry_reason, progress_generation, matrix_lookup_failure_count, deferred_retry_cycle_started_at_utc";

        return @"
SELECT " + selectedColumns + @"
FROM download_task
WHERE activities_cleared_at IS NULL
ORDER BY CASE WHEN queue_order IS NULL THEN id ELSE queue_order END ASC,
         created_at ASC,
         id ASC;";
    }

    private static async Task UpdateDequeuedItemStatusAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long itemId,
        CancellationToken cancellationToken)
    {
        const string updateSql = @"
UPDATE download_task
SET status = 'running',
    updated_at = CURRENT_TIMESTAMP
WHERE id = @id;";
        await using var updateCommand = new SqliteCommand(updateSql, connection, transaction);
        updateCommand.Parameters.AddWithValue("id", itemId);
        await updateCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    ///     Persists a retry plan that became empty. The compare-and-swap accepts only a retryable
    ///     lifecycle row, and an executing row is settled as failed in the same statement: leaving
    ///     it running would strand it with no executable plan. Paused, canceled and completed rows
    ///     are never rewritten.
    /// </summary>
    public async Task<bool> TryUpdateBlockedRetryPayloadAsync(
        DownloadQueueItem expected, string payloadJson, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE download_task
            SET payload = @payload,
                status = CASE
                    WHEN lower(status) IN ('running', 'downloading', 'retrying', 'resolving', 'inqueue', 'queued', 'retry_waiting')
                        THEN 'failed'
                    ELSE status
                END,
                retry_next_at = NULL,
                retry_engine = NULL,
                updated_at = CURRENT_TIMESTAMP
            WHERE queue_uuid = @queueUuid
              AND status = @status
              AND payload = @expectedPayload
              AND lower(status) IN ('failed', 'retry_waiting', 'queued', 'resolving', 'inqueue', 'running', 'downloading', 'retrying')
            RETURNING status;
            """;
        command.Parameters.AddWithValue("payload", payloadJson);
        command.Parameters.AddWithValue("queueUuid", expected.QueueUuid);
        command.Parameters.AddWithValue("status", expected.Status);
        command.Parameters.AddWithValue("expectedPayload", expected.PayloadJson ?? string.Empty);
        string? publishedStatus = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                publishedStatus = reader.IsDBNull(0) ? null : reader.GetString(0);
            }
        }

        if (publishedStatus is null)
        {
            return false;
        }

        PublishQueueStateChanged(expected.QueueUuid, publishedStatus);
        return true;
    }

    public async Task UpdatePayloadAsync(string queueUuid, string payloadJson, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        payloadJson = await MergeCurrentPrefetchStateAsync(
            connection,
            transaction,
            queueUuid,
            payloadJson,
            cancellationToken);
        var sql = @"
UPDATE download_task
SET payload = @payload,
    qobuz_track_id = CASE
        WHEN json_valid(@payload) THEN COALESCE(NULLIF(trim(COALESCE(json_extract(@payload, '$.QobuzId'), json_extract(@payload, '$.qobuzId'))), ''), qobuz_track_id)
        ELSE qobuz_track_id
    END,
    tidal_track_id = CASE
        WHEN json_valid(@payload) THEN COALESCE(NULLIF(trim(COALESCE(json_extract(@payload, '$.TidalId'), json_extract(@payload, '$.tidalId'))), ''), tidal_track_id)
        ELSE tidal_track_id
    END,
    amazon_track_id = CASE
        WHEN json_valid(@payload) THEN COALESCE(NULLIF(trim(COALESCE(json_extract(@payload, '$.AmazonId'), json_extract(@payload, '$.amazonId'))), ''), amazon_track_id)
        ELSE amazon_track_id
    END,
    " + PublicApiRetryEligibilityAssignment + @",
    updated_at = CURRENT_TIMESTAMP
-- A cancelled row keeps its payload: late retry preparation must not rewrite it.
WHERE queue_uuid = @queueUuid
  AND lower(status) NOT IN ('canceled', 'cancelled');";
        await using var command = new SqliteCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(PayloadParameterName, payloadJson);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        BindIfMissing(command, EngineParameterName, DBNull.Value);
        BindIfMissing(command, PayloadDependencyParameterName, DBNull.Value);
        BindIfMissing(command, StatusParameterName, DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<string> MergeCurrentPrefetchStateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string queueUuid,
        string incomingPayloadJson,
        CancellationToken cancellationToken)
    {
        const string selectSql = "SELECT payload FROM download_task WHERE queue_uuid = @queueUuid LIMIT 1;";
        await using var selectCommand = new SqliteCommand(selectSql, connection, transaction);
        selectCommand.Parameters.AddWithValue("queueUuid", queueUuid);
        var currentPayloadJson = await selectCommand.ExecuteScalarAsync(cancellationToken) as string;
        if (string.IsNullOrWhiteSpace(currentPayloadJson))
        {
            return incomingPayloadJson;
        }

        try
        {
            var current = JsonNode.Parse(currentPayloadJson) as JsonObject;
            var incoming = JsonNode.Parse(incomingPayloadJson) as JsonObject;
            if (current == null || incoming == null)
            {
                return incomingPayloadJson;
            }

            PreserveNonEmptyProperty(current, incoming, "ArtworkStatus");
            PreserveNonEmptyProperty(current, incoming, "ArtworkError");
            PreserveNonEmptyPropertyUnlessSpecified(current, incoming, "PrefetchArtworkStatus");
            PreserveCanonicalLyricsArtifacts(current, incoming);
            MergeFileArrays(current, incoming);
            return incoming.ToJsonString();
        }
        catch (JsonException)
        {
            return incomingPayloadJson;
        }
    }

    private static void PreserveCanonicalLyricsArtifacts(JsonObject current, JsonObject incoming)
    {
        var currentState = current[LyricsArtifactsKey] ?? current[LyricsArtifactsLegacyKey];
        var incomingState = incoming[LyricsArtifactsKey] ?? incoming[LyricsArtifactsLegacyKey];
        if (currentState == null)
        {
            return;
        }

        var currentRevision = (currentState as JsonObject)?["revision"]?.GetValue<long?>() ?? 0;
        var incomingRevision = (incomingState as JsonObject)?["revision"]?.GetValue<long?>() ?? -1;
        if (incomingState == null || incomingRevision < currentRevision)
        {
            incoming.Remove(LyricsArtifactsLegacyKey);
            incoming[LyricsArtifactsKey] = currentState.DeepClone();
        }
    }

    public async Task<bool> UpdateLyricsArtifactsAsync(
        string queueUuid,
        LyricsArtifactState state,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var stateJson = JsonSerializer.Serialize(state);
        const string sql = @"
UPDATE download_task
SET payload = CASE
        WHEN json_valid(payload) THEN json_set(
            json_remove(payload,
                '$.LyricsArtifacts',
                '$.PrefetchLyricsStatus',
                '$.PrefetchLyricsType',
                '$.prefetchLyricsStatus',
                '$.prefetchLyricsType'),
            '$.lyricsArtifacts', json(@state))
        ELSE payload
    END,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid
  AND (
      json_extract(payload, '$.lyricsArtifacts.revision') IS NULL
      OR CAST(json_extract(payload, '$.lyricsArtifacts.revision') AS INTEGER) <= @revision
  );";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        command.Parameters.AddWithValue("state", stateJson);
        command.Parameters.AddWithValue("revision", state.Revision);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<LyricsArtifactState?> GetLyricsArtifactsAsync(
        string queueUuid,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var payloadJson = await GetPayloadJsonAsync(connection, queueUuid, cancellationToken);
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }
        try
        {
            var payload = JsonNode.Parse(payloadJson) as JsonObject;
            return (payload?[LyricsArtifactsKey] ?? payload?[LyricsArtifactsLegacyKey])
                ?.Deserialize<LyricsArtifactState>();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void PreserveNonEmptyProperty(JsonObject current, JsonObject incoming, string propertyName)
    {
        if (current[propertyName] is not JsonNode currentValue
            || string.IsNullOrWhiteSpace(currentValue.ToString()))
        {
            return;
        }

        incoming[propertyName] = currentValue.DeepClone();
    }

    private static void PreserveNonEmptyPropertyUnlessSpecified(
        JsonObject current,
        JsonObject incoming,
        string propertyName)
    {
        if (incoming.ContainsKey(propertyName))
        {
            return;
        }

        PreserveNonEmptyProperty(current, incoming, propertyName);
    }

    private static void MergeFileArrays(JsonObject current, JsonObject incoming)
    {
        if (current[FilesProperty] is not JsonArray currentFiles || currentFiles.Count == 0)
        {
            return;
        }

        var merged = incoming[FilesProperty] is JsonArray incomingFiles
            ? (JsonArray)incomingFiles.DeepClone()
            : new JsonArray();
        var serialized = new HashSet<string>(
            merged.Where(node => node != null).Select(node => node!.ToJsonString()),
            StringComparer.Ordinal);
        foreach (var file in currentFiles)
        {
            if (file == null || !serialized.Add(file.ToJsonString()))
            {
                continue;
            }

            merged.Add(file.DeepClone());
        }

        incoming[FilesProperty] = merged;
    }

    public async Task UpdatePrefetchFilesAndArtworkAsync(
        string queueUuid,
        string filesJson,
        string artworkStatus,
        string? artworkError,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET payload = CASE
        WHEN json_valid(payload) THEN json_set(
            payload,
            '$.files', json(@files),
            '$.ArtworkStatus', @artworkStatus,
            '$.ArtworkError', @artworkError)
        ELSE payload
    END,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        command.Parameters.AddWithValue("files", filesJson);
        command.Parameters.AddWithValue("artworkStatus", artworkStatus);
        command.Parameters.AddWithValue("artworkError", (object?)artworkError ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateArtworkPrefetchProgressAsync(
        string queueUuid,
        string artworkStatus,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET payload = CASE
        WHEN json_valid(payload) THEN json_set(
            payload,
            '$.PrefetchArtworkStatus', @artworkStatus)
        ELSE payload
    END,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        command.Parameters.AddWithValue("artworkStatus", artworkStatus);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdatePayloadAndEngineAsync(
        string queueUuid,
        string engine,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        payloadJson = await MergeCurrentPrefetchStateAsync(
            connection,
            transaction,
            queueUuid,
            payloadJson,
            cancellationToken);
        var sql = @"
UPDATE download_task
SET engine = @engine,
    payload = @payload,
    qobuz_track_id = CASE
        WHEN json_valid(@payload) THEN COALESCE(NULLIF(trim(COALESCE(json_extract(@payload, '$.QobuzId'), json_extract(@payload, '$.qobuzId'))), ''), qobuz_track_id)
        ELSE qobuz_track_id
    END,
    tidal_track_id = CASE
        WHEN json_valid(@payload) THEN COALESCE(NULLIF(trim(COALESCE(json_extract(@payload, '$.TidalId'), json_extract(@payload, '$.tidalId'))), ''), tidal_track_id)
        ELSE tidal_track_id
    END,
    amazon_track_id = CASE
        WHEN json_valid(@payload) THEN COALESCE(NULLIF(trim(COALESCE(json_extract(@payload, '$.AmazonId'), json_extract(@payload, '$.amazonId'))), ''), amazon_track_id)
        ELSE amazon_track_id
    END,
    " + PublicApiRetryEligibilityAssignment + @",
    updated_at = CURRENT_TIMESTAMP
-- A cancelled row keeps its engine/payload: late retry preparation must not rewrite it.
WHERE queue_uuid = @queueUuid
  AND lower(status) NOT IN ('canceled', 'cancelled');";
        await using var command = new SqliteCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("engine", engine);
        command.Parameters.AddWithValue(PayloadParameterName, payloadJson);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        BindIfMissing(command, EngineParameterName, DBNull.Value);
        BindIfMissing(command, PayloadDependencyParameterName, DBNull.Value);
        BindIfMissing(command, StatusParameterName, DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<bool> TryUpdateQueuedPayloadIfCurrentAsync(
        string queueUuid,
        string? expectedPayloadJson,
        string payloadJson,
        string? engine = null,
        string? status = null,
        string? error = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        payloadJson = await MergeCurrentPrefetchStateAsync(
            connection,
            transaction,
            queueUuid,
            payloadJson,
            cancellationToken);
        var sql = @"
UPDATE download_task
SET payload = @payload,
    engine = COALESCE(@engine, engine),
    status = COALESCE(@status, status),
    error = CASE
        WHEN @status = '" + StatusFailed + @"' THEN COALESCE(@error, error)
        WHEN @status = 'queued' THEN NULL
        ELSE error
    END,
    " + PublicApiRetryEligibilityAssignment + @",
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid
  AND status IN ('queued', 'resolving', 'running')
  AND ((payload IS NULL AND @expectedPayload IS NULL) OR payload = @expectedPayload);";
        await using var command = new SqliteCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(PayloadParameterName, payloadJson);
        command.Parameters.AddWithValue("engine", (object?)engine ?? DBNull.Value);
        command.Parameters.AddWithValue("status", (object?)status ?? DBNull.Value);
        command.Parameters.AddWithValue("error", (object?)error ?? DBNull.Value);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        command.Parameters.AddWithValue("expectedPayload", (object?)expectedPayloadJson ?? DBNull.Value);
        BindIfMissing(command, EngineParameterName, DBNull.Value);
        BindIfMissing(command, PayloadDependencyParameterName, DBNull.Value);
        BindIfMissing(command, StatusParameterName, DBNull.Value);
        var updated = await command.ExecuteNonQueryAsync(cancellationToken) > 0;
        await transaction.CommitAsync(cancellationToken);
        if (updated && !string.IsNullOrWhiteSpace(status))
        {
            PublishQueueStateChanged(queueUuid, status);
        }

        return updated;
    }

    public async Task<bool> TryUpdateQueuedIdentityIfCurrentAsync(
        DownloadQueueItem item,
        string? expectedPayloadJson,
        string? status = null,
        string? error = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var mergedPayloadJson = await MergeCurrentPrefetchStateAsync(
            connection,
            transaction,
            item.QueueUuid,
            item.PayloadJson ?? "{}",
            cancellationToken);
        var sql = @"
UPDATE download_task
SET payload = @payload,
    engine = @engine,
    artist_name = @artistName,
    track_title = @trackTitle,
    isrc = COALESCE(NULLIF(@isrc, ''), isrc),
    deezer_track_id = COALESCE(NULLIF(@deezerTrackId, ''), deezer_track_id),
    deezer_album_id = COALESCE(NULLIF(@deezerAlbumId, ''), deezer_album_id),
    deezer_artist_id = COALESCE(NULLIF(@deezerArtistId, ''), deezer_artist_id),
    spotify_track_id = COALESCE(NULLIF(@spotifyTrackId, ''), spotify_track_id),
    spotify_album_id = COALESCE(NULLIF(@spotifyAlbumId, ''), spotify_album_id),
    spotify_artist_id = COALESCE(NULLIF(@spotifyArtistId, ''), spotify_artist_id),
    apple_track_id = COALESCE(NULLIF(@appleTrackId, ''), apple_track_id),
    apple_album_id = COALESCE(NULLIF(@appleAlbumId, ''), apple_album_id),
    apple_artist_id = COALESCE(NULLIF(@appleArtistId, ''), apple_artist_id),
    qobuz_track_id = COALESCE(NULLIF(@qobuzTrackId, ''), qobuz_track_id),
    qobuz_album_id = COALESCE(NULLIF(@qobuzAlbumId, ''), qobuz_album_id),
    qobuz_artist_id = COALESCE(NULLIF(@qobuzArtistId, ''), qobuz_artist_id),
    tidal_track_id = COALESCE(NULLIF(@tidalTrackId, ''), tidal_track_id),
    tidal_album_id = COALESCE(NULLIF(@tidalAlbumId, ''), tidal_album_id),
    tidal_artist_id = COALESCE(NULLIF(@tidalArtistId, ''), tidal_artist_id),
    amazon_track_id = COALESCE(NULLIF(@amazonTrackId, ''), amazon_track_id),
    amazon_album_id = COALESCE(NULLIF(@amazonAlbumId, ''), amazon_album_id),
    amazon_artist_id = COALESCE(NULLIF(@amazonArtistId, ''), amazon_artist_id),
    duration_ms = COALESCE(@durationMs, duration_ms),
    destination_folder_id = @destinationFolderId,
    quality_rank = COALESCE(@qualityRank, quality_rank),
    content_type = COALESCE(NULLIF(@contentType, ''), content_type),
    status = COALESCE(@status, status),
    error = CASE
        WHEN @status = '" + StatusFailed + @"' THEN COALESCE(@error, error)
        WHEN @status = 'queued' THEN NULL
        ELSE error
    END,
    " + PublicApiRetryEligibilityAssignment + @",
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid
  AND status IN ('queued', 'resolving')
  AND ((payload IS NULL AND @expectedPayload IS NULL) OR payload = @expectedPayload);";
        await using var command = new SqliteCommand(sql, connection, transaction);
        BindCurrentIdentityParameters(command, item, mergedPayloadJson);
        command.Parameters.AddWithValue(StatusParameterName, (object?)status ?? DBNull.Value);
        command.Parameters.AddWithValue("@error", (object?)error ?? DBNull.Value);
        command.Parameters.AddWithValue("@expectedPayload", (object?)expectedPayloadJson ?? DBNull.Value);
        BindIfMissing(command, EngineParameterName, DBNull.Value);
        BindIfMissing(command, PayloadDependencyParameterName, DBNull.Value);
        BindIfMissing(command, StatusParameterName, DBNull.Value);
        var updated = await command.ExecuteNonQueryAsync(cancellationToken) > 0;
        await transaction.CommitAsync(cancellationToken);
        if (updated && !string.IsNullOrWhiteSpace(status))
        {
            PublishQueueStateChanged(item.QueueUuid, status);
        }

        return updated;
    }

    /// <summary>Rows that must never be changed by a late preparation result.</summary>
    private static readonly HashSet<string> PreparationTerminalStatuses =
        new(StringComparer.OrdinalIgnoreCase) { "canceled", "cancelled", "completed", "complete", "failed", "unavailable" };

    /// <summary>
    /// Merges one validated matrix preparation result into the latest payload of a queue row.
    /// </summary>
    /// <remarks>
    /// The merge is identity-only and happens inside a transaction against the row's newest
    /// payload: platform IDs, ISRC, Tidal quality facts, typed matrix outcomes, the preparation
    /// stage and its instant. Existing IDs are never overwritten (case is preserved), and status,
    /// selected engine, progress, paths, acquisition history and artwork ownership are left to
    /// their own writers. A canceled or terminal consumer, or a payload whose recording revision
    /// no longer matches <paramref name="expectedRecordingRevision"/>, is rejected untouched.
    /// </remarks>
    /// <returns>Whether the merge applied.</returns>
    /// <summary>
    /// Atomically claims this generation's alternate-release search slot on the row: the
    /// claim is checked and written in one transaction, so two concurrent consumers cannot
    /// both dispatch a seed search. A terminal or canceled row is never claimed.
    /// </summary>
    public async Task<bool> TryClaimFallbackSeedReservationAsync(
        string queueUuid,
        int generation,
        CancellationToken cancellationToken = default)
        => await TryUpdateFallbackSeedReservationAsync(
            queueUuid,
            payload => QueuePreResolutionPayload.TryMarkFallbackSeedReservation(
                payload, generation, DateTimeOffset.UtcNow),
            cancellationToken);

    /// <summary>
    /// Releases this generation's claim after an operational search failure, so a later
    /// permitted attempt within the same generation can search again.
    /// </summary>
    public async Task<bool> ReleaseFallbackSeedReservationAsync(
        string queueUuid,
        int generation,
        CancellationToken cancellationToken = default)
        => await TryUpdateFallbackSeedReservationAsync(
            queueUuid,
            payload => QueuePreResolutionPayload.ClearFallbackSeedReservation(payload, generation),
            cancellationToken);

    private async Task<bool> TryUpdateFallbackSeedReservationAsync(
        string queueUuid,
        Func<JsonObject, bool> update,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(queueUuid) || update is null)
        {
            return false;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        string? currentPayloadJson;
        string? status;
        await using (var select = new SqliteCommand(
            "SELECT payload, status FROM download_task WHERE queue_uuid = @queueUuid;", connection, transaction))
        {
            select.Parameters.AddWithValue("queueUuid", queueUuid);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            currentPayloadJson = reader.IsDBNull(0) ? null : reader.GetString(0);
            status = reader.IsDBNull(1) ? null : reader.GetString(1);
        }

        if (status is not null && PreparationTerminalStatuses.Contains(status))
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        var payload = QueuePreResolutionPayload.ParseOrEmpty(currentPayloadJson);
        if (!update(payload))
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        await using var command = new SqliteCommand(
            "UPDATE download_task SET payload = @payload, updated_at = CURRENT_TIMESTAMP WHERE queue_uuid = @queueUuid;",
            connection, transaction);
        command.Parameters.AddWithValue("payload", payload.ToJsonString());
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        var updated = await command.ExecuteNonQueryAsync(cancellationToken) > 0;
        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<bool> MergeMatrixPreparationAsync(
        string queueUuid,
        string expectedRecordingRevision,
        MatrixPreparationProgress progress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid)
            || string.IsNullOrWhiteSpace(expectedRecordingRevision)
            || progress is null)
        {
            return false;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        string? currentPayloadJson;
        string? status;
        await using (var select = new SqliteCommand(
            "SELECT payload, status FROM download_task WHERE queue_uuid = @queueUuid;", connection, transaction))
        {
            select.Parameters.AddWithValue("queueUuid", queueUuid);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            currentPayloadJson = reader.IsDBNull(0) ? null : reader.GetString(0);
            status = reader.IsDBNull(1) ? null : reader.GetString(1);
        }

        if (status is not null && PreparationTerminalStatuses.Contains(status))
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        var payload = QueuePreResolutionPayload.ParseOrEmpty(currentPayloadJson);
        var storedRevision = QueuePreResolutionPayload.ReadRecordingRevision(payload);
        if (string.IsNullOrWhiteSpace(storedRevision))
        {
            // Legacy row: the caller's revision must describe the identity this row holds now.
            storedRevision = QueuePreResolutionPayload.DeriveRecordingRevision(payload);
        }

        if (!string.Equals(storedRevision, expectedRecordingRevision.Trim(), StringComparison.Ordinal))
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        QueuePreResolutionPayload.ApplyMatrixPreparation(payload, progress, DateTimeOffset.UtcNow);
        payload["RecordingRevision"] = storedRevision;
        payload["recordingRevision"] = storedRevision;
        var mergedPayloadJson = payload.ToJsonString();

        const string sql = @"
UPDATE download_task
SET payload = @payload,
    isrc = COALESCE(NULLIF(@isrc, ''), isrc),
    deezer_track_id = COALESCE(NULLIF(@deezerTrackId, ''), deezer_track_id),
    deezer_album_id = COALESCE(NULLIF(@deezerAlbumId, ''), deezer_album_id),
    spotify_track_id = COALESCE(NULLIF(@spotifyTrackId, ''), spotify_track_id),
    apple_track_id = COALESCE(NULLIF(@appleTrackId, ''), apple_track_id),
    apple_album_id = COALESCE(NULLIF(@appleAlbumId, ''), apple_album_id),
    qobuz_track_id = COALESCE(NULLIF(@qobuzTrackId, ''), qobuz_track_id),
    tidal_track_id = COALESCE(NULLIF(@tidalTrackId, ''), tidal_track_id),
    amazon_track_id = COALESCE(NULLIF(@amazonTrackId, ''), amazon_track_id),
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid;";
        // Bind the identity the merged payload actually holds, not the incoming values: an
        // existing ID wins the merge, and the columns must never disagree with the payload.
        // Both key spellings are honored because legacy rows may carry only the camel form.
        static object PayloadIdentity(JsonObject source, string pascalKey, string camelKey)
        {
            var value = source[pascalKey]?.ToString() ?? source[camelKey]?.ToString();
            return string.IsNullOrWhiteSpace(value) ? DBNull.Value : value;
        }

        await using var command = new SqliteCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("payload", mergedPayloadJson);
        command.Parameters.AddWithValue("isrc", PayloadIdentity(payload, "Isrc", "isrc"));
        command.Parameters.AddWithValue("deezerTrackId", PayloadIdentity(payload, "DeezerId", "deezerId"));
        command.Parameters.AddWithValue("deezerAlbumId", PayloadIdentity(payload, "DeezerAlbumId", "deezerAlbumId"));
        command.Parameters.AddWithValue("spotifyTrackId", PayloadIdentity(payload, "SpotifyId", "spotifyId"));
        command.Parameters.AddWithValue("appleTrackId", PayloadIdentity(payload, "AppleId", "appleId"));
        command.Parameters.AddWithValue("appleAlbumId", PayloadIdentity(payload, "AppleAlbumId", "appleAlbumId"));
        command.Parameters.AddWithValue("qobuzTrackId", PayloadIdentity(payload, "QobuzId", "qobuzId"));
        command.Parameters.AddWithValue("tidalTrackId", PayloadIdentity(payload, "TidalId", "tidalId"));
        command.Parameters.AddWithValue("amazonTrackId", PayloadIdentity(payload, "AmazonId", "amazonId"));
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        var updated = await command.ExecuteNonQueryAsync(cancellationToken) > 0;
        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    private static void BindCurrentIdentityParameters(
        SqliteCommand command,
        DownloadQueueItem item,
        string? payloadJson = null)
    {
        BindQueueIdentityParameters(command, item, "@");
        command.Parameters.AddWithValue(PayloadDependencyParameterName, (object?)payloadJson ?? (object?)item.PayloadJson ?? DBNull.Value);
    }

    public async Task UpdateFinalDestinationsAsync(
        string queueUuid,
        string? finalDestinationsJson,
        string? payloadJson = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var currentPayloadJson = await GetPayloadJsonAsync(connection, queueUuid, cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var effectivePayloadJson = string.IsNullOrWhiteSpace(payloadJson)
            ? currentPayloadJson
            : await MergeCurrentPrefetchStateAsync(connection, transaction, queueUuid, payloadJson, cancellationToken);
        effectivePayloadJson = RebaseLyricsArtifacts(effectivePayloadJson, finalDestinationsJson);
        var sql = @"
UPDATE download_task
SET final_destinations_json = @finalDestinationsJson,
    payload = COALESCE(@payload, payload),
    " + PublicApiRetryEligibilityAssignment + @",
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid;";
        await using var command = new SqliteCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        command.Parameters.AddWithValue("finalDestinationsJson", (object?)finalDestinationsJson ?? DBNull.Value);
        command.Parameters.AddWithValue(PayloadParameterName, (object?)effectivePayloadJson ?? DBNull.Value);
        BindIfMissing(command, EngineParameterName, DBNull.Value);
        BindIfMissing(command, PayloadDependencyParameterName, DBNull.Value);
        BindIfMissing(command, StatusParameterName, DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static string? RebaseLyricsArtifacts(string? payloadJson, string? finalDestinationsJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson) || string.IsNullOrWhiteSpace(finalDestinationsJson))
        {
            return payloadJson;
        }
        try
        {
            var payload = JsonNode.Parse(payloadJson) as JsonObject;
            var artifactsNode = payload?[LyricsArtifactsKey] ?? payload?[LyricsArtifactsLegacyKey];
            var state = artifactsNode?.Deserialize<LyricsArtifactState>();
            var destinations = JsonSerializer.Deserialize<Dictionary<string, string>>(finalDestinationsJson);
            if (payload == null
                || state == null
                || !state.HasLyricsArtifacts()
                || destinations == null
                || destinations.Count == 0)
            {
                return payloadJson;
            }

            var rebasedFiles = new Dictionary<string, string>(state.FilesByFormat, StringComparer.OrdinalIgnoreCase);
            foreach (var format in new[] { "ttml", "lrc", "txt" })
            {
                rebasedFiles.TryGetValue(format, out var source);
                var destination = ResolveFinalLyricsDestination(destinations, format, source);
                if (!string.IsNullOrWhiteSpace(destination))
                {
                    rebasedFiles[format] = destination;
                }
            }

            var stateBeforeRebase = JsonSerializer.Serialize(state);
            state.ApplyDownloadedFiles(rebasedFiles);
            if (string.Equals(stateBeforeRebase, JsonSerializer.Serialize(state), StringComparison.Ordinal))
            {
                return payloadJson;
            }

            payload.Remove(LyricsArtifactsLegacyKey);
            payload[LyricsArtifactsKey] = JsonSerializer.SerializeToNode(state);
            return payload.ToJsonString();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return payloadJson;
        }
    }

    private static string? ResolveFinalLyricsDestination(
        Dictionary<string, string> destinations,
        string format,
        string? source)
    {
        if (!string.IsNullOrWhiteSpace(source)
            && destinations.TryGetValue(source, out var mapped)
            && IsLyricsFormatPath(mapped, format))
        {
            return mapped;
        }

        return destinations
            .Where(pair => IsLyricsFormatPath(pair.Value, format))
            .Select(pair => pair.Value)
            .FirstOrDefault();
    }

    private static bool IsLyricsFormatPath(string? path, string format)
        => !string.IsNullOrWhiteSpace(path)
           && string.Equals(Path.GetExtension(path), "." + format, StringComparison.OrdinalIgnoreCase);

    public async Task MarkMovePendingAsync(string queueUuid, CancellationToken cancellationToken = default)
    {
        await UpdateMoveStatusAsync(queueUuid, MoveStatusPending, cancellationToken);
    }

    public async Task MarkMoveRunningAsync(string queueUuid, CancellationToken cancellationToken = default)
    {
        await UpdateMoveStatusAsync(queueUuid, MoveStatusRunning, cancellationToken);
    }

    /// <summary>
    /// Records that files moved and final destinations were persisted. This is an
    /// intermediate state, not completion: orchestration finalization replaces it
    /// with <see cref="MarkMoveVerifiedAsync"/> only after ingestion verification.
    /// </summary>
    public async Task MarkMoveSucceededAsync(string queueUuid, CancellationToken cancellationToken = default)
    {
        await UpdateMoveStatusAsync(queueUuid, MoveStatusMoved, cancellationToken);
    }

    /// <summary>
    /// Terminal move state: set by orchestration finalization only after the moved
    /// files are verified present in the library database. This is the durable
    /// evidence that distinguishes fully finalized rows from rows interrupted
    /// after movement (which remain in the intermediate "moved" state).
    /// </summary>
    public async Task MarkMoveVerifiedAsync(string queueUuid, CancellationToken cancellationToken = default)
    {
        await UpdateMoveStatusAsync(queueUuid, MoveStatusVerified, cancellationToken);
    }

    public async Task MarkMoveBlockedAsync(string queueUuid, CancellationToken cancellationToken = default)
    {
        await UpdateMoveStatusAsync(queueUuid, MoveStatusBlocked, cancellationToken);
    }

    public async Task MarkMoveFailedAsync(string queueUuid, CancellationToken cancellationToken = default)
    {
        await UpdateMoveStatusAsync(queueUuid, MoveStatusFailed, cancellationToken);
    }

    public async Task MarkMoveNotRequiredAsync(string queueUuid, CancellationToken cancellationToken = default)
    {
        await UpdateMoveStatusAsync(queueUuid, MoveStatusNotRequired, cancellationToken);
    }

    public async Task SetEnrichmentStatusAsync(
        string queueUuid,
        string enrichmentStatus,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await UpdateEnrichmentStatusAsync(connection, queueUuid, enrichmentStatus, cancellationToken);
    }

    public async Task SetEnrichmentStatusAsync(
        IReadOnlyCollection<string> queueUuids,
        string enrichmentStatus,
        CancellationToken cancellationToken = default)
    {
        if (queueUuids.Count == 0)
        {
            return;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        foreach (var queueUuid in queueUuids)
        {
            if (string.IsNullOrWhiteSpace(queueUuid))
            {
                continue;
            }

            await UpdateEnrichmentStatusAsync(connection, queueUuid, enrichmentStatus, cancellationToken, transaction);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<Dictionary<string, string?>> GetEnrichmentStatusesAsync(
        IReadOnlyCollection<string> queueUuids,
        CancellationToken cancellationToken = default)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (queueUuids.Count == 0)
        {
            return map;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var normalized = queueUuids
            .Where(queueUuid => !string.IsNullOrWhiteSpace(queueUuid))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (normalized.Count == 0)
        {
            return map;
        }

        const string sql = @"
	SELECT queue_uuid, enrichment_status
	FROM download_task
	WHERE queue_uuid = @queueUuid;";
        await using var command = new SqliteCommand(sql, connection);
        var queueUuidParameter = command.Parameters.Add("queueUuid", SqliteType.Text);
        foreach (var normalizedQueueUuid in normalized)
        {
            queueUuidParameter.Value = normalizedQueueUuid;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                continue;
            }

            var queueUuid = GetNullableString(reader, 0);
            if (string.IsNullOrWhiteSpace(queueUuid))
            {
                continue;
            }

            map[queueUuid] = GetNullableString(reader, 1);
        }

        return map;
    }

    private async Task UpdateMoveStatusAsync(string queueUuid, string moveStatus, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET move_status = @moveStatus,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        command.Parameters.AddWithValue("moveStatus", moveStatus);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateEnrichmentStatusAsync(
        SqliteConnection connection,
        string queueUuid,
        string enrichmentStatus,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        const string sql = @"
UPDATE download_task
SET enrichment_status = @enrichmentStatus,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid;";
        await using var command = new SqliteCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        command.Parameters.AddWithValue("enrichmentStatus", NormalizeEnrichmentStatus(enrichmentStatus));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateEngineAsync(string queueUuid, string engine, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var sql = @"
UPDATE download_task
SET engine = @engine,
    " + PublicApiRetryEligibilityAssignment + @",
    updated_at = CURRENT_TIMESTAMP
-- A cancelled row keeps its engine: late retry preparation must not rewrite it.
WHERE queue_uuid = @queueUuid
  AND lower(status) NOT IN ('canceled', 'cancelled');";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("engine", engine);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        BindIfMissing(command, EngineParameterName, DBNull.Value);
        BindIfMissing(command, PayloadDependencyParameterName, DBNull.Value);
        BindIfMissing(command, StatusParameterName, DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ClearRetryArtifactsAsync(string queueUuid, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET final_destinations_json = NULL,
    lyrics_status = NULL,
    staging_cleanup_status = NULL,
    staging_cleanup_error = NULL,
    staging_cleanup_at = NULL,
    activities_cleared_at = NULL,
    move_status = CASE
        WHEN destination_folder_id IS NOT NULL THEN '" + MoveStatusPending + @"'
        ELSE NULL
    END,
    enrichment_status = CASE
        WHEN destination_folder_id IS NOT NULL THEN '" + EnrichmentStatusPending + @"'
        ELSE '" + EnrichmentStatusNotRequired + @"'
    END,
    updated_at = CURRENT_TIMESTAMP
-- A cancelled row keeps its download artifacts until a manual requeue accepts it.
WHERE queue_uuid = @queueUuid
  AND lower(status) NOT IN ('canceled', 'cancelled');";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateQueueMetadataAsync(
        string queueUuid,
        int? qualityRank,
        string? contentType,
        long? destinationFolderId,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        string sql = @$"
	UPDATE download_task
	SET quality_rank = @qualityRank,
	    content_type = COALESCE(@contentType, content_type),
	    destination_folder_id = @destinationFolderId,
	    move_status = CASE
	        WHEN @destinationFolderId IS NOT NULL AND {CompletedQueueStatusSqlCondition} THEN '{MoveStatusPending}'
	        WHEN @destinationFolderId IS NULL AND {CompletedQueueStatusSqlCondition} THEN '{MoveStatusNotRequired}'
	        ELSE move_status
	    END,
	    enrichment_status = CASE
	        WHEN @destinationFolderId IS NOT NULL AND {CompletedQueueStatusSqlCondition} THEN '{EnrichmentStatusPending}'
	        WHEN @destinationFolderId IS NULL AND {CompletedQueueStatusSqlCondition} THEN '{EnrichmentStatusNotRequired}'
	        ELSE enrichment_status
	    END,
	    updated_at = CURRENT_TIMESTAMP
	WHERE queue_uuid = @queueUuid;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("qualityRank", (object?)qualityRank ?? DBNull.Value);
        command.Parameters.AddWithValue("contentType", NormalizeId(contentType) ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("destinationFolderId", (object?)destinationFolderId ?? DBNull.Value);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateQueueIdentityAsync(
        DownloadQueueItem item,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        string sql = @$"
	UPDATE download_task
	SET engine = @engine,
    {PublicApiRetryEligibilityAssignment},
    artist_name = @artistName,
    track_title = @trackTitle,
    isrc = @isrc,
    deezer_track_id = @deezerTrackId,
    deezer_album_id = @deezerAlbumId,
    deezer_artist_id = @deezerArtistId,
    spotify_track_id = @spotifyTrackId,
    spotify_album_id = @spotifyAlbumId,
    spotify_artist_id = @spotifyArtistId,
    apple_track_id = @appleTrackId,
    apple_album_id = @appleAlbumId,
    apple_artist_id = @appleArtistId,
    qobuz_track_id = @qobuzTrackId,
    qobuz_album_id = @qobuzAlbumId,
    qobuz_artist_id = @qobuzArtistId,
    tidal_track_id = @tidalTrackId,
    tidal_album_id = @tidalAlbumId,
    tidal_artist_id = @tidalArtistId,
    amazon_track_id = @amazonTrackId,
    amazon_album_id = @amazonAlbumId,
    amazon_artist_id = @amazonArtistId,
    duration_ms = @durationMs,
    destination_folder_id = @destinationFolderId,
    quality_rank = @qualityRank,
    content_type = @contentType,
    payload = @payload,
    final_destinations_json = NULL,
    staging_cleanup_status = NULL,
	    staging_cleanup_error = NULL,
	    staging_cleanup_at = NULL,
	    activities_cleared_at = NULL,
	    move_status = CASE
	        WHEN @destinationFolderId IS NOT NULL AND {CompletedQueueStatusSqlCondition} THEN '{MoveStatusPending}'
	        WHEN @destinationFolderId IS NULL AND {CompletedQueueStatusSqlCondition} THEN '{MoveStatusNotRequired}'
	        ELSE move_status
	    END,
	    enrichment_status = CASE
	        WHEN @destinationFolderId IS NOT NULL AND {CompletedQueueStatusSqlCondition} THEN '{EnrichmentStatusPending}'
	        WHEN @destinationFolderId IS NULL AND {CompletedQueueStatusSqlCondition} THEN '{EnrichmentStatusNotRequired}'
	        ELSE enrichment_status
	    END,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid;";
        await using var command = new SqliteCommand(sql, connection);
        BindCommonParameters(command, item);
        BindIfMissing(command, EngineParameterName, DBNull.Value);
        BindIfMissing(command, PayloadDependencyParameterName, DBNull.Value);
        BindIfMissing(command, StatusParameterName, DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> DeleteByStatusAsync(string status, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"DELETE FROM download_task WHERE status = @status;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("status", status);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> DeleteByStatusAsync(string engine, string status, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"DELETE FROM download_task WHERE status = @status AND engine = @engine;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("engine", engine);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> MarkActivitiesClearedByStatusAsync(string status, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await CleanupTerminalRowsByStatusAsync(connection, status, cancellationToken);
        const string sql = @"
UPDATE download_task
SET activities_cleared_at = CURRENT_TIMESTAMP,
    updated_at = CURRENT_TIMESTAMP
WHERE lower(status) = lower(@status)
  AND activities_cleared_at IS NULL;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("status", status);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> MarkActivitiesClearedByStatusesAsync(
        IReadOnlyCollection<string> statuses,
        CancellationToken cancellationToken = default)
    {
        if (statuses.Count == 0)
        {
            return 0;
        }

        var total = 0;
        foreach (var status in statuses)
        {
            total += await MarkActivitiesClearedByStatusAsync(status, cancellationToken);
        }

        return total;
    }

    public async Task<int> MarkActivitiesClearedByUuidAsync(string queueUuid, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await CleanupTerminalRowByUuidAsync(connection, queueUuid, cancellationToken);
        const string sql = @"
UPDATE download_task
SET activities_cleared_at = CURRENT_TIMESTAMP,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid
  AND activities_cleared_at IS NULL;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> MarkTerminalActivitiesClearedAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await CleanupAllTerminalFailureRowsAsync(connection, cancellationToken);
        const string activeStatuses = "'resolving', 'queued', 'inqueue', 'running', 'downloading', 'paused', 'retrying'";
        const string sql = @"
UPDATE download_task
SET activities_cleared_at = CURRENT_TIMESTAMP,
    updated_at = CURRENT_TIMESTAMP
WHERE lower(status) NOT IN (" + activeStatuses + @")
  AND activities_cleared_at IS NULL;";
        await using var command = new SqliteCommand(sql, connection);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> DeleteClearableByStatusAsync(string status, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await CleanupTerminalRowsByStatusAsync(connection, status, cancellationToken);
        const string sql = @"
DELETE FROM download_task
WHERE lower(status) = lower(@status)
  AND (
    destination_folder_id IS NULL
    OR move_status = '" + MoveStatusVerified + @"'
    OR move_status = '" + MoveStatusNotRequired + @"'
    OR (lower(status) IN ('failed', 'error', 'canceled', 'cancelled', 'unavailable') AND staging_cleanup_status IN ('completed', 'skipped'))
  );";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("status", status);
        var deleted = await command.ExecuteNonQueryAsync(cancellationToken);
        await CleanupOrphanSidecarDirectoriesAsync(connection, cancellationToken);
        return deleted;
    }

    public async Task<int> DeleteClearableByStatusesAsync(
        IReadOnlyCollection<string> statuses,
        CancellationToken cancellationToken = default)
    {
        if (statuses.Count == 0)
        {
            return 0;
        }

        var total = 0;
        foreach (var status in statuses)
        {
            total += await DeleteClearableByStatusAsync(status, cancellationToken);
        }

        return total;
    }

    /// <summary>
    /// Really clears one status: staging cleanup runs first (for terminal failure
    /// statuses), then every row in the status is deleted outright — including rows
    /// whose destination move has not verified yet. Bulk Clear must not merely hide
    /// such rows behind <c>activities_cleared_at</c> while keeping them in the table.
    /// </summary>
    public async Task<int> DeleteStatusForClearAsync(string status, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await CleanupTerminalRowsByStatusAsync(connection, status, cancellationToken);
        const string sql = @"DELETE FROM download_task WHERE lower(status) = lower(@status);";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("status", status);
        var deleted = await command.ExecuteNonQueryAsync(cancellationToken);
        await CleanupOrphanSidecarDirectoriesAsync(connection, cancellationToken);
        return deleted;
    }

    public async Task<int> DeleteStatusesForClearAsync(
        IReadOnlyCollection<string> statuses,
        CancellationToken cancellationToken = default)
    {
        if (statuses.Count == 0)
        {
            return 0;
        }

        var total = 0;
        foreach (var status in statuses)
        {
            total += await DeleteStatusForClearAsync(status, cancellationToken);
        }

        return total;
    }

    /// <summary>
    /// Really clears every terminal row (ClearAll): staging cleanup for terminal
    /// failures runs first, then all non-active rows are deleted outright, including
    /// destination rows whose move has not verified yet. Active rows are preserved.
    /// </summary>
    public async Task<int> DeleteAllTerminalAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await CleanupAllTerminalFailureRowsAsync(connection, cancellationToken);
        const string activeStatuses = "'resolving', 'queued', 'inqueue', 'running', 'downloading', 'paused', 'retrying'";
        const string sql = @"
DELETE FROM download_task
WHERE lower(status) NOT IN (" + activeStatuses + @");";
        await using var command = new SqliteCommand(sql, connection);
        var deleted = await command.ExecuteNonQueryAsync(cancellationToken);
        await CleanupOrphanSidecarDirectoriesAsync(connection, cancellationToken);
        return deleted;
    }

    public async Task<int> DeleteByUuidAsync(string queueUuid, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"DELETE FROM download_task WHERE queue_uuid = @queueUuid;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> DeleteClearableByUuidAsync(string queueUuid, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await CleanupTerminalRowByUuidAsync(connection, queueUuid, cancellationToken);
        const string sql = @"
DELETE FROM download_task
WHERE queue_uuid = @queueUuid
  AND (
    destination_folder_id IS NULL
    OR move_status = '" + MoveStatusVerified + @"'
    OR move_status = '" + MoveStatusNotRequired + @"'
    OR (lower(status) IN ('failed', 'error', 'canceled', 'cancelled', 'unavailable') AND staging_cleanup_status IN ('completed', 'skipped'))
  );";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        var deleted = await command.ExecuteNonQueryAsync(cancellationToken);
        await CleanupOrphanSidecarDirectoriesAsync(connection, cancellationToken);
        return deleted;
    }

    public async Task<int> DeleteAllAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"DELETE FROM download_task;";
        await using var command = new SqliteCommand(sql, connection);
        var deleted = await command.ExecuteNonQueryAsync(cancellationToken);
        await CleanupOrphanSidecarDirectoriesAsync(connection, cancellationToken);
        return deleted;
    }

    public async Task<int> DeleteClearableAllAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await CleanupAllTerminalFailureRowsAsync(connection, cancellationToken);
        const string activeStatuses = "'resolving', 'queued', 'inqueue', 'running', 'downloading', 'paused', 'retrying'";
        const string sql = @"
DELETE FROM download_task
WHERE lower(status) NOT IN (" + activeStatuses + @")
  AND (
    destination_folder_id IS NULL
    OR move_status = '" + MoveStatusVerified + @"'
    OR move_status = '" + MoveStatusNotRequired + @"'
    OR (lower(status) IN ('failed', 'error', 'canceled', 'cancelled', 'unavailable') AND staging_cleanup_status IN ('completed', 'skipped'))
  );";
        await using var command = new SqliteCommand(sql, connection);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task CleanupTerminalRowsByStatusAsync(
        SqliteConnection connection,
        string status,
        CancellationToken cancellationToken)
    {
        if (_stagingCleanupService == null || !IsStagingCleanupTerminalStatus(status))
        {
            return;
        }

        const string sql = @"
SELECT queue_uuid
FROM download_task
WHERE lower(status) = lower(@status);";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("status", status);
        await CleanupSelectedTerminalRowsAsync(connection, command, cancellationToken);
    }

    private async Task CleanupTerminalRowByUuidAsync(
        SqliteConnection connection,
        string queueUuid,
        CancellationToken cancellationToken)
    {
        if (_stagingCleanupService == null || string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        const string sql = @"
SELECT queue_uuid
FROM download_task
WHERE queue_uuid = @queueUuid
  AND lower(status) IN ('failed', 'error', 'canceled', 'cancelled', 'unavailable');";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        await CleanupSelectedTerminalRowsAsync(connection, command, cancellationToken);
    }

    private async Task CleanupAllTerminalFailureRowsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        if (_stagingCleanupService == null)
        {
            return;
        }

        const string sql = @"
SELECT queue_uuid
FROM download_task
WHERE lower(status) IN ('failed', 'error', 'canceled', 'cancelled', 'unavailable');";
        await using var command = new SqliteCommand(sql, connection);
        await CleanupSelectedTerminalRowsAsync(connection, command, cancellationToken);
    }

    private async Task CleanupSelectedTerminalRowsAsync(
        SqliteConnection connection,
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var queueUuids = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var queueUuid = GetNullableString(reader, 0);
                if (!string.IsNullOrWhiteSpace(queueUuid))
                {
                    queueUuids.Add(queueUuid);
                }
            }
        }

        foreach (var queueUuid in queueUuids.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await TryCleanupStagingForTerminalStatusAsync(connection, queueUuid, StatusFailed, cancellationToken);
        }
    }

    private async Task CleanupOrphanSidecarDirectoriesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        if (_stagingCleanupService == null)
        {
            return;
        }

        var protectedPaths = await GetActivePayloadPathsExceptAsync(connection, string.Empty, cancellationToken);
        try
        {
            await _stagingCleanupService.CleanupOrphanSidecarDirectoriesAsync(protectedPaths, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Orphan staging sidecar cleanup failed.");
        }
    }

    public async Task<int> DeleteByEngineAsync(string engine, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"DELETE FROM download_task WHERE engine = @engine;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("engine", engine);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> ExistsAsync(string queueUuid, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"SELECT EXISTS(SELECT 1 FROM download_task WHERE queue_uuid = @queueUuid);";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is not null && result != DBNull.Value && Convert.ToInt32(result) == 1;
    }

    public async Task<bool> ExistsByMetadataAsync(string artistName, string trackTitle, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT EXISTS(
    SELECT 1
    FROM download_task
    WHERE lower(artist_name) = lower(@artistName)
      AND lower(track_title) = lower(@trackTitle)
);";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("artistName", artistName);
        command.Parameters.AddWithValue("trackTitle", trackTitle);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is not null && result != DBNull.Value && Convert.ToInt32(result) == 1;
    }

    public async Task<bool> ExistsByMetadataAsync(string engine, string artistName, string trackTitle, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT EXISTS(
    SELECT 1
    FROM download_task
    WHERE lower(engine) = lower(@engine)
      AND lower(artist_name) = lower(@artistName)
      AND lower(track_title) = lower(@trackTitle)
);";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("engine", engine);
        command.Parameters.AddWithValue("artistName", artistName);
        command.Parameters.AddWithValue("trackTitle", trackTitle);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is not null && result != DBNull.Value && Convert.ToInt32(result) == 1;
    }

    public async Task<bool> ExistsDuplicateAsync(
        DuplicateLookupRequest request,
        CancellationToken cancellationToken = default)
        => await GetDuplicateAsync(request, cancellationToken) != null;

    public async Task<DownloadQueueItem?> GetDuplicateAsync(
        DuplicateLookupRequest request,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        // Queue dedupe must remain track-granular; album/artist IDs are intentionally excluded
        // so different tracks from the same release can be queued independently.
        const string sql = @"
		SELECT id, queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id,
		       spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id,
		       duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status,
		       status, payload, progress, downloaded, failed, error, created_at, updated_at, final_destinations_json,
		       qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id, progress_generation, matrix_lookup_failure_count, deferred_retry_cycle_started_at_utc
	FROM download_task
WHERE (
        (
            @isrc IS NOT NULL
            AND @isrc <> ''
            AND (
                upper(isrc) = upper(@isrc)
                OR (
                    json_valid(payload)
                    AND (
                        upper(json_extract(payload, '$.Isrc')) = upper(@isrc)
                        OR upper(json_extract(payload, '$.isrc')) = upper(@isrc)
                    )
                )
            )
        )
        OR (
            @deezerTrackId IS NOT NULL
            AND @deezerTrackId <> ''
            AND (
                lower(deezer_track_id) = lower(@deezerTrackId)
                OR (
                    json_valid(payload)
                    AND (
                        lower(json_extract(payload, '$.DeezerId')) = lower(@deezerTrackId)
                        OR lower(json_extract(payload, '$.deezerId')) = lower(@deezerTrackId)
                    )
                )
            )
        )
        OR (
            @spotifyTrackId IS NOT NULL
            AND @spotifyTrackId <> ''
            AND (
                lower(spotify_track_id) = lower(@spotifyTrackId)
                OR (
                    json_valid(payload)
                    AND (
                        lower(json_extract(payload, '$.SpotifyId')) = lower(@spotifyTrackId)
                        OR lower(json_extract(payload, '$.spotifyId')) = lower(@spotifyTrackId)
                    )
                )
            )
        )
        OR (
            @appleTrackId IS NOT NULL
            AND @appleTrackId <> ''
            AND (
                lower(apple_track_id) = lower(@appleTrackId)
                OR (
                    json_valid(payload)
                    AND (
                        lower(json_extract(payload, '$.AppleId')) = lower(@appleTrackId)
                        OR lower(json_extract(payload, '$.appleId')) = lower(@appleTrackId)
                    )
                )
            )
        )
        OR (
            @qobuzTrackId IS NOT NULL
            AND @qobuzTrackId <> ''
            AND (
                lower(qobuz_track_id) = lower(@qobuzTrackId)
                OR (
                    json_valid(payload)
                    AND (
                        lower(json_extract(payload, '$.QobuzId')) = lower(@qobuzTrackId)
                        OR lower(json_extract(payload, '$.qobuzId')) = lower(@qobuzTrackId)
                    )
                )
            )
        )
        OR (
            @tidalTrackId IS NOT NULL
            AND @tidalTrackId <> ''
            AND (
                lower(tidal_track_id) = lower(@tidalTrackId)
                OR (
                    json_valid(payload)
                    AND (
                        lower(json_extract(payload, '$.TidalId')) = lower(@tidalTrackId)
                        OR lower(json_extract(payload, '$.tidalId')) = lower(@tidalTrackId)
                    )
                )
            )
        )
        OR (
            @amazonTrackId IS NOT NULL
            AND @amazonTrackId <> ''
            AND (
                lower(amazon_track_id) = lower(@amazonTrackId)
                OR (
                    json_valid(payload)
                    AND (
                        lower(json_extract(payload, '$.AmazonId')) = lower(@amazonTrackId)
                        OR lower(json_extract(payload, '$.amazonId')) = lower(@amazonTrackId)
                    )
                )
            )
        )
        OR (
            lower(track_title) = lower(@trackTitle)
        )
    )
    AND (
        (@destinationFolderId IS NULL AND destination_folder_id IS NULL)
        OR destination_folder_id = @destinationFolderId
    )
    AND (
        @contentType IS NULL
        OR lower(content_type) = lower(@contentType)
        OR (
            lower(@contentType) = '" + StereoContentType + @"'
            AND NULLIF(trim(COALESCE(content_type, '')), '') IS NULL
        )
    )
ORDER BY
    CASE
        WHEN lower(status) IN ('queued', 'inqueue', 'running', 'downloading', 'paused', 'retrying') THEN 0
        WHEN lower(status) IN ('failed', 'canceled', 'cancelled') THEN 1
        WHEN lower(status) IN ('completed', 'complete') THEN 2
        ELSE 3
    END,
    updated_at DESC;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("isrc", NormalizeIsrc(request.Isrc) ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("deezerTrackId", NormalizeId(request.DeezerTrackId) ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("spotifyTrackId", NormalizeId(request.SpotifyTrackId) ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("appleTrackId", NormalizeId(request.AppleTrackId) ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("qobuzTrackId", EngineLinkParser.NormalizeNumericTrackId(request.QobuzTrackId) ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("tidalTrackId", EngineLinkParser.NormalizeNumericTrackId(request.TidalTrackId) ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("amazonTrackId", EngineLinkParser.NormalizeAmazonTrackId(request.AmazonTrackId) ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("artistName", request.ArtistName);
        command.Parameters.AddWithValue("artistPrimaryName", NormalizeId(request.ArtistPrimaryName) ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("trackTitle", request.TrackTitle);
        command.Parameters.AddWithValue("durationMs", (object?)request.DurationMs ?? DBNull.Value);
        command.Parameters.AddWithValue("destinationFolderId", (object?)request.DestinationFolderId ?? DBNull.Value);
        command.Parameters.AddWithValue("contentType", NormalizeId(request.ContentType) ?? (object)DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var item = ReadItem(reader);
            if (!MatchesDuplicateRequest(request, item))
            {
                continue;
            }

            return item;
        }

        return null;
    }

    private static bool MatchesDuplicateRequest(DuplicateLookupRequest request, DownloadQueueItem item)
    {
        return HasStrongIdentityMatch(request, item)
            || HasPayloadStrongIdentityMatch(request, item)
            || HasMetadataMatch(request, item);
    }

    private static bool HasStrongIdentityMatch(DuplicateLookupRequest request, DownloadQueueItem item)
    {
        return EqualsNormalizedIsrc(request.Isrc, item.Isrc)
            || EqualsNormalizedId(request.DeezerTrackId, item.DeezerTrackId)
            || EqualsNormalizedId(request.SpotifyTrackId, item.SpotifyTrackId)
            || EqualsNormalizedId(request.AppleTrackId, item.AppleTrackId)
            || EqualsNormalizedId(request.QobuzTrackId, item.QobuzTrackId)
            || EqualsNormalizedId(request.TidalTrackId, item.TidalTrackId)
            || EqualsNormalizedId(request.AmazonTrackId, item.AmazonTrackId);
    }

    private static bool HasPayloadStrongIdentityMatch(DuplicateLookupRequest request, DownloadQueueItem item)
    {
        if (string.IsNullOrWhiteSpace(item.PayloadJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(item.PayloadJson);
            var root = document.RootElement;
            return EqualsNormalizedIsrc(request.Isrc, ReadPayloadString(root, "Isrc", "isrc"))
                || EqualsNormalizedId(request.DeezerTrackId, ReadPayloadString(root, "DeezerId", "deezerId"))
                || EqualsNormalizedId(request.SpotifyTrackId, ReadPayloadString(root, "SpotifyId", "spotifyId"))
                || EqualsNormalizedId(request.AppleTrackId, ReadPayloadString(root, "AppleId", "appleId"))
                || EqualsNormalizedId(request.QobuzTrackId, ReadPayloadString(root, "QobuzId", "qobuzId"))
                || EqualsNormalizedId(request.TidalTrackId, ReadPayloadString(root, "TidalId", "tidalId"))
                || EqualsNormalizedId(request.AmazonTrackId, ReadPayloadString(root, "AmazonId", "amazonId"));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadPayloadString(JsonElement root, string pascalName, string camelName)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (root.TryGetProperty(pascalName, out var pascalValue) && pascalValue.ValueKind == JsonValueKind.String)
        {
            return pascalValue.GetString();
        }

        return root.TryGetProperty(camelName, out var camelValue) && camelValue.ValueKind == JsonValueKind.String
            ? camelValue.GetString()
            : null;
    }

    private static bool HasMetadataMatch(DuplicateLookupRequest request, DownloadQueueItem item)
    {
        if (!TrackTitleMatcher.TitlesMatch(request.TrackTitle, item.TrackTitle))
        {
            return false;
        }

        var artistMatches = TrackTitleMatcher.ArtistsMatch(request.ArtistName, item.ArtistName)
            || (!string.IsNullOrWhiteSpace(request.ArtistPrimaryName)
                && TrackTitleMatcher.ArtistsMatch(request.ArtistPrimaryName, item.ArtistName));
        if (!artistMatches)
        {
            return false;
        }

        return !request.DurationMs.HasValue
            || request.DurationMs.Value <= 0
            || !item.DurationMs.HasValue
            || Math.Abs(item.DurationMs.Value - request.DurationMs.Value) <= 2000;
    }

    private static bool EqualsNormalizedIsrc(string? left, string? right)
    {
        var normalizedLeft = NormalizeIsrc(left);
        var normalizedRight = NormalizeIsrc(right);
        return normalizedLeft is not null
            && normalizedRight is not null
            && string.Equals(normalizedLeft, normalizedRight, StringComparison.Ordinal);
    }

    private static bool EqualsNormalizedId(string? left, string? right)
    {
        var normalizedLeft = NormalizeId(left);
        var normalizedRight = NormalizeId(right);
        return normalizedLeft is not null
            && normalizedRight is not null
            && string.Equals(normalizedLeft, normalizedRight, StringComparison.Ordinal);
    }

    public async Task<DownloadQueueItem?> GetByMetadataAsync(
        MetadataLookupRequest request,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
	SELECT id, queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id,
	       spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id,
	       duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status,
	       status, payload, progress, downloaded, failed, error, created_at, updated_at, final_destinations_json,
	       qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id, progress_generation, matrix_lookup_failure_count, deferred_retry_cycle_started_at_utc
	FROM download_task
WHERE (
        lower(artist_name) = lower(@artistName)
        OR (
            @artistPrimaryName IS NOT NULL
            AND @artistPrimaryName <> ''
            AND lower(artist_name) = lower(@artistPrimaryName)
        )
      )
  AND lower(track_title) = lower(@trackTitle)
  AND (
        (@destinationFolderId IS NULL AND destination_folder_id IS NULL)
        OR destination_folder_id = @destinationFolderId
      )
  AND (
        @contentType IS NULL
        OR lower(content_type) = lower(@contentType)
        OR (
            lower(@contentType) = '" + StereoContentType + @"'
            AND NULLIF(trim(COALESCE(content_type, '')), '') IS NULL
        )
      )
ORDER BY updated_at DESC
LIMIT 1;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("artistName", request.ArtistName);
        command.Parameters.AddWithValue("artistPrimaryName", NormalizeId(request.ArtistPrimaryName) ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("trackTitle", request.TrackTitle);
        command.Parameters.AddWithValue("destinationFolderId", (object?)request.DestinationFolderId ?? DBNull.Value);
        command.Parameters.AddWithValue("contentType", NormalizeId(request.ContentType) ?? (object)DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadItem(reader);
    }

    public async Task<DownloadQueueItem?> GetByMetadataAsync(
        string engine,
        string artistName,
        string trackTitle,
        string? contentType,
        long? destinationFolderId = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
	SELECT id, queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id,
	       spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id,
	       duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status,
	       status, payload, progress, downloaded, failed, error, created_at, updated_at, final_destinations_json,
	       qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id, progress_generation, matrix_lookup_failure_count, deferred_retry_cycle_started_at_utc
	FROM download_task
WHERE lower(engine) = lower(@engine)
  AND lower(artist_name) = lower(@artistName)
  AND lower(track_title) = lower(@trackTitle)
  AND (
        (@destinationFolderId IS NULL AND destination_folder_id IS NULL)
        OR destination_folder_id = @destinationFolderId
      )
  AND (
        @contentType IS NULL
        OR lower(content_type) = lower(@contentType)
        OR (
            lower(@contentType) = '" + StereoContentType + @"'
            AND NULLIF(trim(COALESCE(content_type, '')), '') IS NULL
        )
      )
ORDER BY updated_at DESC
LIMIT 1;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("engine", engine);
        command.Parameters.AddWithValue("artistName", artistName);
        command.Parameters.AddWithValue("trackTitle", trackTitle);
        command.Parameters.AddWithValue("destinationFolderId", (object?)destinationFolderId ?? DBNull.Value);
        command.Parameters.AddWithValue("contentType", NormalizeId(contentType) ?? (object)DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadItem(reader);
    }

    public async Task<DownloadQueueItem?> GetByDeezerTrackIdAsync(
        string engine,
        string deezerTrackId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(deezerTrackId))
        {
            return null;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
	SELECT id, queue_uuid, engine, artist_name, track_title, isrc, deezer_track_id, deezer_album_id, deezer_artist_id,
	       spotify_track_id, spotify_album_id, spotify_artist_id, apple_track_id, apple_album_id, apple_artist_id,
	       duration_ms, destination_folder_id, quality_rank, queue_order, content_type, move_status, enrichment_status,
	       status, payload, progress, downloaded, failed, error, created_at, updated_at, final_destinations_json,
	       qobuz_track_id, qobuz_album_id, qobuz_artist_id, tidal_track_id, tidal_album_id, tidal_artist_id, amazon_track_id, amazon_album_id, amazon_artist_id, progress_generation, matrix_lookup_failure_count, deferred_retry_cycle_started_at_utc
	FROM download_task
WHERE lower(engine) = lower(@engine)
  AND lower(deezer_track_id) = lower(@deezerTrackId)
ORDER BY updated_at DESC
LIMIT 1;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("engine", engine);
        command.Parameters.AddWithValue("deezerTrackId", deezerTrackId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadItem(reader);
    }

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaEnsured) return;
        await _schemaGate.WaitAsync(cancellationToken);
        try
        {
            if (_schemaEnsured) return;
            await EnsureSchemaCoreAsync(cancellationToken);
            _schemaEnsured = true;
        }
        finally { _schemaGate.Release(); }
    }

    private async Task EnsureSchemaCoreAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
CREATE TABLE IF NOT EXISTS " + DownloadTaskTable + @" (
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
    qobuz_track_id TEXT,
    qobuz_album_id TEXT,
    qobuz_artist_id TEXT,
    tidal_track_id TEXT,
    tidal_album_id TEXT,
    tidal_artist_id TEXT,
    amazon_track_id TEXT,
    amazon_album_id TEXT,
    amazon_artist_id TEXT,
    duration_ms INTEGER,
    destination_folder_id INTEGER,
    move_status TEXT,
    enrichment_status TEXT,
    quality_rank INTEGER,
    queue_order INTEGER,
    content_type TEXT,
    lyrics_status TEXT,
    file_extension TEXT,
    bitrate_kbps INTEGER,
    status TEXT NOT NULL DEFAULT 'queued',
    payload TEXT,
    final_destinations_json TEXT,
    staging_cleanup_status TEXT,
    staging_cleanup_error TEXT,
    staging_cleanup_at TEXT,
    activities_cleared_at TEXT,
    progress REAL,
    progress_generation INTEGER NOT NULL DEFAULT 0,
    downloaded INTEGER,
    failed INTEGER,
    error TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);";
        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "isrc", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "deezer_track_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "deezer_album_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "deezer_artist_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "spotify_track_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "spotify_album_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "spotify_artist_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "apple_track_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "apple_album_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "apple_artist_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "qobuz_track_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "qobuz_album_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "qobuz_artist_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "tidal_track_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "tidal_album_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "tidal_artist_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "amazon_track_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "amazon_album_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "amazon_artist_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "lyrics_status", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "file_extension", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "bitrate_kbps", "INTEGER", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "destination_folder_id", "INTEGER", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "move_status", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "enrichment_status", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "queue_order", "INTEGER", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "content_type", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "final_destinations_json", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "staging_cleanup_status", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "staging_cleanup_error", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "staging_cleanup_at", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "activities_cleared_at", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "retry_attempt_count", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "retry_next_at", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "retry_reason", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "retry_engine", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "matrix_lookup_failure_count", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "deferred_retry_cycle_started_at_utc", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "progress_generation", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "public_api_unverified_when_queued", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(connection, DownloadTaskTable, "last_public_api_retry_verification_at_utc", "TEXT", cancellationToken);
        // Backfill existing public-dependent failures/active work, including rows inserted by
        // the old unstamped main enqueue path. Completed and user-cancelled rows stay excluded.
        await using (var recoveryMigration = new SqliteCommand(@"
UPDATE download_task SET public_api_unverified_when_queued = 1
WHERE lower(status) NOT IN ('completed', 'complete', 'finished', 'canceled', 'cancelled')
 AND " + PublicApiDependencySql + ";", connection))
        {
            BindIfMissing(recoveryMigration, EngineParameterName, DBNull.Value);
            BindIfMissing(recoveryMigration, PayloadDependencyParameterName, DBNull.Value);
            BindIfMissing(recoveryMigration, StatusParameterName, DBNull.Value);
            await recoveryMigration.ExecuteNonQueryAsync(cancellationToken);
        }
        await EnsureColumnAsync(connection, DownloadTaskTable, "last_queued_at_utc", "TEXT", cancellationToken);
        await EnsureIndexesAsync(connection, cancellationToken);
        await NormalizeLegacyPlaceholderIdsAsync(connection, cancellationToken);
        await NormalizeLegacyAtmosContentTypesAsync(connection, cancellationToken);
        await NormalizeLegacyEnrichmentStatusesAsync(connection, cancellationToken);
        await NormalizeCompletedFinalizationStatusesAsync(connection, cancellationToken);
        await BackfillMissingIdentityFromPayloadAsync(connection, cancellationToken);
        await NormalizeLegacyExecutionPlansAsync(connection, cancellationToken);
        await MigrateLegacyLyricsArtifactsAsync(connection, cancellationToken);

    }

    private static async Task MigrateLegacyLyricsArtifactsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        const string selectSql = @"
SELECT id, payload, lyrics_status
FROM download_task
WHERE json_valid(payload)
  AND json_extract(payload, '$.lyricsArtifacts') IS NULL;";
        var rows = new List<(long Id, string Payload, string? LyricsStatus)>();
        await using (var select = new SqliteCommand(selectSql, connection))
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add((reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
        }

        foreach (var row in rows)
        {
            var payload = JsonNode.Parse(row.Payload) as JsonObject;
            if (payload == null)
            {
                continue;
            }

            var resolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddLegacyLyricsFormats(row.LyricsStatus, resolved);
            AddLegacyLyricsFormats(payload["PrefetchLyricsType"]?.ToString(), resolved);
            AddLegacyLyricsFormats(payload["prefetchLyricsType"]?.ToString(), resolved);
            var downloaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var filesByFormat = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            CollectLegacyLyricsFiles(payload["files"] ?? payload[FilesProperty], downloaded, filesByFormat);
            resolved.UnionWith(downloaded);
            if (resolved.Contains("ttml") || resolved.Contains("lrc"))
            {
                resolved.Remove("txt");
                downloaded.Remove("txt");
                filesByFormat.Remove("txt");
            }

            string lyricsStatus;
            if (downloaded.Count > 0)
            {
                lyricsStatus = QueueStatusCompleted;
            }
            else
            {
                lyricsStatus = resolved.Count > 0 ? "resolved" : "unavailable";
            }

            var state = new LyricsArtifactState
            {
                Revision = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Status = lyricsStatus,
                ResolvedFormats = resolved.ToList(),
                DownloadedFormats = downloaded.ToList(),
                FilesByFormat = filesByFormat
            };
            payload.Remove("PrefetchLyricsStatus");
            payload.Remove("PrefetchLyricsType");
            payload.Remove("prefetchLyricsStatus");
            payload.Remove("prefetchLyricsType");
            payload.Remove("LyricsStatus");
            payload.Remove("lyricsStatus");
            payload.Remove("lyrics_status");
            payload[LyricsArtifactsKey] = JsonSerializer.SerializeToNode(state);

            await using var update = new SqliteCommand(
                "UPDATE download_task SET payload = @payload WHERE id = @id;",
                connection);
            update.Parameters.AddWithValue("payload", payload.ToJsonString());
            update.Parameters.AddWithValue("id", row.Id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var clearLegacyStatus = new SqliteCommand(
            "UPDATE download_task SET lyrics_status = NULL WHERE lyrics_status IS NOT NULL;",
            connection);
        await clearLegacyStatus.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddLegacyLyricsFormats(string? raw, HashSet<string> formats)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }
        foreach (var normalized in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(token => token.Trim().ToLowerInvariant()))
        {
            if (normalized is "time-synced" or "timesynced" or "ttml" or "syllable-lyrics") formats.Add("ttml");
            else if (normalized is "synced" or "lrc" or "lyrics") formats.Add("lrc");
            else if (normalized is "unsynced" or "txt" or "unsynced-lyrics") formats.Add("txt");
            else if (normalized is "both" or "richlyrics" or "rich-lyrics")
            {
                formats.Add("lrc");
                formats.Add("txt");
                formats.Add("ttml");
            }
        }
    }

    private static void CollectLegacyLyricsFiles(
        JsonNode? filesNode,
        HashSet<string> downloaded,
        Dictionary<string, string> filesByFormat)
    {
        if (filesNode is not JsonArray files)
        {
            return;
        }
        foreach (var (path, format) in files.Select(file =>
                 {
                     var path = file is JsonObject obj
                         ? (obj["path"] ?? obj["Path"])?.ToString()
                         : file?.ToString();
                     var format = Path.GetExtension(path ?? string.Empty).ToLowerInvariant() switch
                     {
                         ".ttml" => "ttml",
                         ".lrc" => "lrc",
                         ".txt" => "txt",
                         _ => string.Empty
                     };
                     return (path, format);
                 }).Where(entry => !string.IsNullOrEmpty(entry.format)))
        {
            downloaded.Add(format);
            filesByFormat[format] = path!;
        }
    }

    private static async Task NormalizeLegacyExecutionPlansAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        const string selectSql = @"
SELECT queue_uuid, payload
FROM download_task
WHERE payload IS NOT NULL AND trim(payload) <> '';";
        var updates = new List<(string QueueUuid, string Payload)>();
        await using (var select = new SqliteCommand(selectSql, connection))
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var queueUuid = reader.GetString(0);
                var raw = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (TryBuildNormalizedLegacyExecutionPlan(raw, out var normalizedPayload))
                {
                    updates.Add((queueUuid, normalizedPayload));
                }
            }
        }

        const string updateSql = "UPDATE download_task SET payload = @payload WHERE queue_uuid = @queueUuid;";
        foreach (var update in updates)
        {
            await using var command = new SqliteCommand(updateSql, connection);
            command.Parameters.AddWithValue("payload", update.Payload);
            command.Parameters.AddWithValue("queueUuid", update.QueueUuid);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static bool TryBuildNormalizedLegacyExecutionPlan(string? raw, out string normalizedPayload)
    {
        normalizedPayload = string.Empty;
        JsonObject? payload;
        try
        {
            payload = JsonNode.Parse(raw ?? string.Empty) as JsonObject;
        }
        catch (JsonException)
        {
            return false;
        }

        if (payload == null)
        {
            return false;
        }

        var changed = false;
        var plan = DownloadExecutionPlan.Read(payload);
        var legacySources = payload["AutoSources"] as JsonArray
            ?? payload["autoSources"] as JsonArray;
        if (plan.Count == 0 && legacySources != null)
        {
            var encoded = legacySources
                .Select(static node => node?.ToString())
                .OfType<string>()
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .ToList();
            plan = DownloadExecutionPlan.FromEncodedSources(encoded);
            if (plan.Count > 0)
            {
                payload["FallbackPlan"] = JsonSerializer.SerializeToNode(plan);
                payload["fallbackPlan"] = JsonSerializer.SerializeToNode(plan);
                changed = true;
            }
        }

        changed |= payload.Remove("AutoSources");
        changed |= payload.Remove("autoSources");
        changed |= payload.Remove("FallbackQueuedExternally");
        changed |= payload.Remove("fallbackQueuedExternally");
        if (!changed)
        {
            return false;
        }

        normalizedPayload = payload.ToJsonString();
        return true;
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var builder = new SqliteConnectionStringBuilder(_connectionString);
        if (!string.IsNullOrWhiteSpace(builder.DataSource))
        {
            var directory = Path.GetDirectoryName(builder.DataSource);
            if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }

        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await ConfigureConnectionAsync(connection, cancellationToken);
        return connection;
    }

    private static async Task BackfillMissingIdentityFromPayloadAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = UpdateDownloadTaskSqlPrefix + @"
SET isrc = CASE
        WHEN NULLIF(trim(COALESCE(isrc, '')), '') IS NULL THEN upper(NULLIF(trim(COALESCE(json_extract(payload, '$.Isrc'), json_extract(payload, '$.isrc'), '')), ''))
        ELSE isrc
    END,
    deezer_track_id = CASE
        WHEN NULLIF(trim(COALESCE(deezer_track_id, '')), '') IS NULL THEN lower(NULLIF(trim(COALESCE(json_extract(payload, '$.DeezerId'), json_extract(payload, '$.deezerId'), '')), ''))
        ELSE deezer_track_id
    END,
    spotify_track_id = CASE
        WHEN NULLIF(trim(COALESCE(spotify_track_id, '')), '') IS NULL THEN lower(NULLIF(trim(COALESCE(json_extract(payload, '$.SpotifyId'), json_extract(payload, '$.spotifyId'), '')), ''))
        ELSE spotify_track_id
    END,
    apple_track_id = CASE
        WHEN NULLIF(trim(COALESCE(apple_track_id, '')), '') IS NULL THEN lower(NULLIF(trim(COALESCE(json_extract(payload, '$.AppleId'), json_extract(payload, '$.appleId'), '')), ''))
        ELSE apple_track_id
    END,
    qobuz_track_id = CASE
        WHEN NULLIF(trim(COALESCE(qobuz_track_id, '')), '') IS NULL THEN lower(NULLIF(trim(COALESCE(json_extract(payload, '$.QobuzId'), json_extract(payload, '$.qobuzId'), '')), ''))
        ELSE qobuz_track_id
    END,
    tidal_track_id = CASE
        WHEN NULLIF(trim(COALESCE(tidal_track_id, '')), '') IS NULL THEN lower(NULLIF(trim(COALESCE(json_extract(payload, '$.TidalId'), json_extract(payload, '$.tidalId'), '')), ''))
        ELSE tidal_track_id
    END,
    amazon_track_id = CASE
        WHEN NULLIF(trim(COALESCE(amazon_track_id, '')), '') IS NULL THEN lower(NULLIF(trim(COALESCE(json_extract(payload, '$.AmazonId'), json_extract(payload, '$.amazonId'), '')), ''))
        ELSE amazon_track_id
    END,
    duration_ms = CASE
        WHEN duration_ms IS NULL AND COALESCE(json_extract(payload, '$.DurationMs'), json_extract(payload, '$.durationMs'), 0) > 0
            THEN CAST(COALESCE(json_extract(payload, '$.DurationMs'), json_extract(payload, '$.durationMs')) AS INTEGER)
        WHEN duration_ms IS NULL AND COALESCE(json_extract(payload, '$.DurationSeconds'), json_extract(payload, '$.durationSeconds'), 0) > 0
            THEN CAST(COALESCE(json_extract(payload, '$.DurationSeconds'), json_extract(payload, '$.durationSeconds')) AS INTEGER) * 1000
        ELSE duration_ms
    END,
    destination_folder_id = CASE
        WHEN destination_folder_id IS NULL AND COALESCE(json_extract(payload, '$.DestinationFolderId'), json_extract(payload, '$.destinationFolderId'), 0) > 0
            THEN CAST(COALESCE(json_extract(payload, '$.DestinationFolderId'), json_extract(payload, '$.destinationFolderId')) AS INTEGER)
        ELSE destination_folder_id
    END,
    content_type = CASE
        WHEN NULLIF(trim(COALESCE(content_type, '')), '') IS NULL THEN lower(NULLIF(trim(COALESCE(json_extract(payload, '$.ContentType'), json_extract(payload, '$.contentType'), '')), ''))
        ELSE content_type
    END
WHERE json_valid(payload)
  AND (
        NULLIF(trim(COALESCE(isrc, '')), '') IS NULL
        OR NULLIF(trim(COALESCE(deezer_track_id, '')), '') IS NULL
        OR NULLIF(trim(COALESCE(spotify_track_id, '')), '') IS NULL
        OR NULLIF(trim(COALESCE(apple_track_id, '')), '') IS NULL
        OR NULLIF(trim(COALESCE(qobuz_track_id, '')), '') IS NULL
        OR NULLIF(trim(COALESCE(tidal_track_id, '')), '') IS NULL
        OR NULLIF(trim(COALESCE(amazon_track_id, '')), '') IS NULL
        OR duration_ms IS NULL
        OR destination_folder_id IS NULL
        OR NULLIF(trim(COALESCE(content_type, '')), '') IS NULL
      );";
        await ExecuteNonQueryAsync(connection, sql, cancellationToken);
    }

    private static async Task ConfigureConnectionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        const string pragmas = @"
PRAGMA journal_mode=WAL;
PRAGMA synchronous=NORMAL;
PRAGMA busy_timeout=5000;";
        await using var command = new SqliteCommand(pragmas, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureIndexesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        const string sql = @"
CREATE INDEX IF NOT EXISTS idx_download_task_status ON " + DownloadTaskTable + @" (status);
CREATE INDEX IF NOT EXISTS idx_download_task_created_at ON " + DownloadTaskTable + @" (created_at);
CREATE INDEX IF NOT EXISTS idx_download_task_isrc ON " + DownloadTaskTable + @" (isrc);
CREATE INDEX IF NOT EXISTS idx_download_task_deezer_track ON " + DownloadTaskTable + @" (deezer_track_id);
CREATE INDEX IF NOT EXISTS idx_download_task_deezer_album ON " + DownloadTaskTable + @" (deezer_album_id);
CREATE INDEX IF NOT EXISTS idx_download_task_deezer_artist ON " + DownloadTaskTable + @" (deezer_artist_id);
CREATE INDEX IF NOT EXISTS idx_download_task_spotify_track ON " + DownloadTaskTable + @" (spotify_track_id);
CREATE INDEX IF NOT EXISTS idx_download_task_spotify_album ON " + DownloadTaskTable + @" (spotify_album_id);
CREATE INDEX IF NOT EXISTS idx_download_task_spotify_artist ON " + DownloadTaskTable + @" (spotify_artist_id);
CREATE INDEX IF NOT EXISTS idx_download_task_apple_track ON " + DownloadTaskTable + @" (apple_track_id);
CREATE INDEX IF NOT EXISTS idx_download_task_apple_album ON " + DownloadTaskTable + @" (apple_album_id);
CREATE INDEX IF NOT EXISTS idx_download_task_apple_artist ON " + DownloadTaskTable + @" (apple_artist_id);
CREATE INDEX IF NOT EXISTS idx_download_task_qobuz_track ON " + DownloadTaskTable + @" (qobuz_track_id);
CREATE INDEX IF NOT EXISTS idx_download_task_tidal_track ON " + DownloadTaskTable + @" (tidal_track_id);
CREATE INDEX IF NOT EXISTS idx_download_task_amazon_track ON " + DownloadTaskTable + @" (amazon_track_id);
CREATE INDEX IF NOT EXISTS idx_download_task_destination_folder ON " + DownloadTaskTable + @" (destination_folder_id);
CREATE INDEX IF NOT EXISTS idx_download_task_artist_title_duration ON " + DownloadTaskTable + @" (artist_name, track_title, duration_ms);
CREATE INDEX IF NOT EXISTS idx_download_task_public_api_retry ON " + DownloadTaskTable + @" (status, public_api_unverified_when_queued);
CREATE UNIQUE INDEX IF NOT EXISTS idx_download_task_queue_uuid ON " + DownloadTaskTable + @" (queue_uuid);";
        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task NormalizeLegacyAtmosContentTypesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = UpdateDownloadTaskSqlPrefix + @"
SET content_type = 'atmos',
    updated_at = CURRENT_TIMESTAMP
WHERE lower(COALESCE(engine, '')) = 'apple'
  AND lower(COALESCE(content_type, '')) = 'stereo'
  AND (
        lower(COALESCE(json_extract(payload, '$.QualityBucket'), '')) = 'atmos'
        OR lower(COALESCE(json_extract(payload, '$.qualityBucket'), '')) = 'atmos'
        OR lower(COALESCE(json_extract(payload, '$.Quality'), '')) LIKE '%atmos%'
        OR lower(COALESCE(json_extract(payload, '$.quality'), '')) LIKE '%atmos%'
      );";

        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task NormalizeLegacyPlaceholderIdsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = UpdateDownloadTaskSqlPrefix + @"
SET deezer_track_id = NULL
WHERE lower(trim(COALESCE(deezer_track_id, ''))) IN ('0', '-', 'unknown', 'n/a', 'none', 'null', 'nil');

UPDATE " + DownloadTaskTable + @"
SET deezer_album_id = NULL
WHERE lower(trim(COALESCE(deezer_album_id, ''))) IN ('0', '-', 'unknown', 'n/a', 'none', 'null', 'nil');

UPDATE " + DownloadTaskTable + @"
SET deezer_artist_id = NULL
WHERE lower(trim(COALESCE(deezer_artist_id, ''))) IN ('0', '-', 'unknown', 'n/a', 'none', 'null', 'nil');

UPDATE " + DownloadTaskTable + @"
SET spotify_track_id = NULL
WHERE lower(trim(COALESCE(spotify_track_id, ''))) IN ('0', '-', 'unknown', 'n/a', 'none', 'null', 'nil');

UPDATE " + DownloadTaskTable + @"
SET spotify_album_id = NULL
WHERE lower(trim(COALESCE(spotify_album_id, ''))) IN ('0', '-', 'unknown', 'n/a', 'none', 'null', 'nil');

UPDATE " + DownloadTaskTable + @"
SET spotify_artist_id = NULL
WHERE lower(trim(COALESCE(spotify_artist_id, ''))) IN ('0', '-', 'unknown', 'n/a', 'none', 'null', 'nil');

UPDATE " + DownloadTaskTable + @"
SET apple_track_id = NULL
WHERE lower(trim(COALESCE(apple_track_id, ''))) IN ('0', '-', 'unknown', 'n/a', 'none', 'null', 'nil');

UPDATE " + DownloadTaskTable + @"
SET apple_album_id = NULL
WHERE lower(trim(COALESCE(apple_album_id, ''))) IN ('0', '-', 'unknown', 'n/a', 'none', 'null', 'nil');

UPDATE " + DownloadTaskTable + @"
SET apple_artist_id = NULL
WHERE lower(trim(COALESCE(apple_artist_id, ''))) IN ('0', '-', 'unknown', 'n/a', 'none', 'null', 'nil');";

        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task NormalizeLegacyEnrichmentStatusesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = @"
UPDATE download_task
SET enrichment_status = CASE
        WHEN lower(status) IN ('completed', 'complete') AND destination_folder_id IS NOT NULL THEN '" + EnrichmentStatusPending + @"'
        WHEN lower(status) IN ('completed', 'complete') AND destination_folder_id IS NULL THEN '" + EnrichmentStatusNotRequired + @"'
        WHEN destination_folder_id IS NULL THEN '" + EnrichmentStatusNotRequired + @"'
        ELSE '" + EnrichmentStatusPending + @"'
    END
WHERE enrichment_status IS NULL OR trim(enrichment_status) = '';

UPDATE download_task
SET enrichment_status = '" + EnrichmentStatusCanceled + @"'
WHERE lower(trim(COALESCE(enrichment_status, ''))) = 'cancelled';";
        await using var command = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Identity-only destination maps on terminal-looking rows are reopened as
    // pending work. Rows orchestration marked "verified" (only after ingestion
    // verification) are exempt by omission from the reset list below; rows the
    // move service marked "moved" before verification are reopened even when
    // enrichment completed, because completed enrichment does not prove the
    // files were ever ingested.
    private static async Task NormalizeCompletedFinalizationStatusesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = @"
UPDATE download_task
SET move_status = '" + MoveStatusPending + @"',
    enrichment_status = '" + EnrichmentStatusPending + @"',
    updated_at = CURRENT_TIMESTAMP
WHERE lower(status) IN ('completed', 'complete')
  AND destination_folder_id IS NOT NULL
  AND lower(COALESCE(move_status, '')) IN ('" + MoveStatusMoved + @"', '" + MoveStatusNotRequired + @"', '" + MoveStatusFailed + @"')
  AND json_valid(final_destinations_json)
  AND EXISTS (SELECT 1 FROM json_each(final_destinations_json))
  AND NOT EXISTS (
      SELECT 1
      FROM json_each(final_destinations_json)
      WHERE lower(trim(key)) <> lower(trim(CAST(value AS TEXT)))
  );

UPDATE download_task
SET move_status = CASE
        WHEN destination_folder_id IS NULL THEN '" + MoveStatusNotRequired + @"'
        ELSE '" + MoveStatusPending + @"'
    END
WHERE lower(status) IN ('completed', 'complete')
  AND (move_status IS NULL OR trim(move_status) = '');

UPDATE download_task
SET move_status = '" + MoveStatusNotRequired + @"',
    enrichment_status = CASE
        WHEN lower(COALESCE(enrichment_status, '')) IN ('" + EnrichmentStatusCompleted + @"', '" + EnrichmentStatusNotRequired + @"') THEN enrichment_status
        ELSE '" + EnrichmentStatusNotRequired + @"'
    END
WHERE lower(status) NOT IN ('completed', 'complete')
  AND lower(COALESCE(move_status, '')) IN ('" + MoveStatusPending + @"', '" + MoveStatusRunning + @"');";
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

    private static async Task<string?> GetPayloadJsonAsync(
        SqliteConnection connection,
        string queueUuid,
        CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT payload
FROM download_task
WHERE queue_uuid = @queueUuid
LIMIT 1;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? null : Convert.ToString(result, CultureInfo.InvariantCulture);
    }

    private static void AddFinalDestinationPaths(string? finalDestinationsJson, ISet<string> target)
    {
        if (string.IsNullOrWhiteSpace(finalDestinationsJson))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(finalDestinationsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var property in document.RootElement.EnumerateObject()
                         .Where(static property => property.Value.ValueKind == JsonValueKind.String))
            {
                AddPath(property.Value.GetString(), target);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Ignore malformed JSON payloads and continue with best effort.
        }
    }

    private static void AddPayloadPaths(string? payloadJson, ISet<string> target)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            AddPayloadPathProperty(document.RootElement, "FilePath", target);
            AddPayloadPathProperty(document.RootElement, "filePath", target);

            AddPayloadFilePathsProperty(document.RootElement, FilesProperty, target);
            AddPayloadFilePathsProperty(document.RootElement, FilesPropertyLower, target);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Ignore malformed JSON payloads and continue with best effort.
        }
    }

    private static void AddPayloadPathProperty(JsonElement root, string propertyName, ISet<string> target)
    {
        if (!root.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return;
        }

        AddPath(value.GetString(), target);
    }

    private static void AddPayloadFilePathsProperty(JsonElement root, string propertyName, ISet<string> target)
    {
        if (!root.TryGetProperty(propertyName, out var files) || files.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var file in files.EnumerateArray())
        {
            if (file.ValueKind == JsonValueKind.String)
            {
                AddPath(file.GetString(), target);
                continue;
            }

            if (file.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            AddPayloadPathProperty(file, "path", target);
            AddPayloadPathProperty(file, "Path", target);
            AddPayloadPathProperty(file, "filename", target);
            AddPayloadPathProperty(file, "Filename", target);
        }
    }

    public static bool HasExistingMaterializedFile(DownloadQueueItem item)
        => GetExistingMaterializedFilePaths(item).Count > 0;

    public static IReadOnlyList<string> GetExistingMaterializedFilePaths(DownloadQueueItem item)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddFinalDestinationPaths(item.FinalDestinationsJson, paths);
        AddPayloadPaths(item.PayloadJson, paths);
        return paths.Where(PathExists).ToList();
    }

    private static bool PathExists(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var ioPath = DownloadPathResolver.ResolveIoPath(path);
        return !string.IsNullOrWhiteSpace(ioPath) && File.Exists(ioPath);
    }

    private static void AddPath(string? raw, ISet<string> target)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var normalized = DownloadPathResolver.NormalizeDisplayPath(raw);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        target.Add(normalized);
    }

    private static void BindCommonParameters(SqliteCommand command, DownloadQueueItem item)
    {
        BindQueueIdentityParameters(command, item, string.Empty);
        command.Parameters.AddWithValue("queueOrder", (object?)item.QueueOrder ?? DBNull.Value);
        command.Parameters.AddWithValue("moveStatus", ResolveInitialMoveStatus(item));
        command.Parameters.AddWithValue("enrichmentStatus", ResolveInitialEnrichmentStatus(item));
        command.Parameters.AddWithValue("status", item.Status);
        command.Parameters.AddWithValue(PayloadParameterName, (object?)item.PayloadJson ?? DBNull.Value);
        command.Parameters.AddWithValue("progress", (object?)item.Progress ?? DBNull.Value);
        command.Parameters.AddWithValue("downloaded", (object?)item.Downloaded ?? DBNull.Value);
        command.Parameters.AddWithValue(FailedParameterName, (object?)item.Failed ?? DBNull.Value);
        command.Parameters.AddWithValue("error", (object?)item.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("publicApiUnverifiedWhenQueued", item.PublicApiUnverifiedWhenQueued ? 1 : 0);
        command.Parameters.AddWithValue(
            "lastQueuedAtUtc",
            (object?)FormatTimestampForStorage(item.LastQueuedAtUtc ?? DateTimeOffset.UtcNow) ?? DBNull.Value);
        command.Parameters.AddWithValue("progressGeneration", Math.Max(0L, item.ProgressGeneration));
    }

    private static void BindQueueIdentityParameters(SqliteCommand command, DownloadQueueItem item, string prefix)
    {
        command.Parameters.AddWithValue(prefix + "queueUuid", item.QueueUuid);
        command.Parameters.AddWithValue(prefix + "engine", item.Engine);
        command.Parameters.AddWithValue(prefix + "artistName", item.ArtistName);
        command.Parameters.AddWithValue(prefix + "trackTitle", item.TrackTitle);
        command.Parameters.AddWithValue(prefix + "isrc", (object?)NormalizeIsrc(item.Isrc) ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "deezerTrackId", (object?)NormalizeId(item.DeezerTrackId) ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "deezerAlbumId", (object?)NormalizeId(item.DeezerAlbumId) ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "deezerArtistId", (object?)NormalizeId(item.DeezerArtistId) ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "spotifyTrackId", (object?)NormalizeSpotifyId(item.SpotifyTrackId) ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "spotifyAlbumId", (object?)NormalizeSpotifyId(item.SpotifyAlbumId) ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "spotifyArtistId", (object?)NormalizeSpotifyId(item.SpotifyArtistId) ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "appleTrackId", (object?)NormalizeId(item.AppleTrackId) ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "appleAlbumId", (object?)NormalizeId(item.AppleAlbumId) ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "appleArtistId", (object?)NormalizeId(item.AppleArtistId) ?? DBNull.Value);
        var qobuzTrackId = EngineLinkParser.NormalizeNumericTrackId(item.QobuzTrackId)
            ?? EngineLinkParser.NormalizeNumericTrackId(
                ResolvePayloadIdentity(item.PayloadJson, "QobuzId", "qobuzId", "QobuzTrackId", "qobuzTrackId"));
        command.Parameters.AddWithValue(prefix + "qobuzTrackId", (object?)qobuzTrackId ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "qobuzAlbumId", (object?)(NormalizeId(item.QobuzAlbumId) ?? ResolvePayloadIdentity(item.PayloadJson, "QobuzAlbumId", "qobuzAlbumId")) ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "qobuzArtistId", (object?)(NormalizeId(item.QobuzArtistId) ?? ResolvePayloadIdentity(item.PayloadJson, "QobuzArtistId", "qobuzArtistId")) ?? DBNull.Value);
        var tidalTrackId = EngineLinkParser.NormalizeNumericTrackId(item.TidalTrackId)
            ?? EngineLinkParser.NormalizeNumericTrackId(
                ResolvePayloadIdentity(item.PayloadJson, "TidalId", "tidalId", "TidalTrackId", "tidalTrackId"));
        command.Parameters.AddWithValue(prefix + "tidalTrackId", (object?)tidalTrackId ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "tidalAlbumId", (object?)(NormalizeId(item.TidalAlbumId) ?? ResolvePayloadIdentity(item.PayloadJson, "TidalAlbumId", "tidalAlbumId")) ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "tidalArtistId", (object?)(NormalizeId(item.TidalArtistId) ?? ResolvePayloadIdentity(item.PayloadJson, "TidalArtistId", "tidalArtistId")) ?? DBNull.Value);
        var amazonTrackId = EngineLinkParser.NormalizeAmazonTrackId(item.AmazonTrackId)
            ?? EngineLinkParser.NormalizeAmazonTrackId(
                ResolvePayloadIdentity(item.PayloadJson, "AmazonId", "amazonId", "AmazonTrackId", "amazonTrackId"));
        command.Parameters.AddWithValue(prefix + "amazonTrackId", (object?)amazonTrackId ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "amazonAlbumId", (object?)(NormalizeId(item.AmazonAlbumId) ?? ResolvePayloadIdentity(item.PayloadJson, "AmazonAlbumId", "amazonAlbumId")) ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "amazonArtistId", (object?)(NormalizeId(item.AmazonArtistId) ?? ResolvePayloadIdentity(item.PayloadJson, "AmazonArtistId", "amazonArtistId")) ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "durationMs", (object?)item.DurationMs ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "destinationFolderId", (object?)item.DestinationFolderId ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "qualityRank", (object?)item.QualityRank ?? DBNull.Value);
        command.Parameters.AddWithValue(prefix + "contentType", (object?)NormalizeId(item.ContentType) ?? DBNull.Value);
    }

    private static string? ResolvePayloadIdentity(string? payloadJson, params string[] keys)
    {
        var payload = QueuePreResolutionPayload.ParseOrEmpty(payloadJson);
        return keys
            .Select(key => NormalizeId(payload[key]?.ToString()))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }

    private static async Task<int> GetNextQueueOrderAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        const string sql = @"
SELECT COALESCE(MAX(queue_order), 0) + 1
FROM " + DownloadTaskTable + @";";
        await using var command = new SqliteCommand(sql, connection, transaction);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? 1 : Convert.ToInt32(result);
    }

    private static async Task<int> GetExistingQueueOrderAsync(
        SqliteConnection connection,
        string queueUuid,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        const string sql = @"
SELECT queue_order
FROM download_task
WHERE queue_uuid = @queueUuid
LIMIT 1;";
        await using var command = new SqliteCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull
            ? await GetNextQueueOrderAsync(connection, cancellationToken, transaction)
            : Convert.ToInt32(result);
    }

    private static async Task<int> GetFrontQueueOrderAsync(
        SqliteConnection connection,
        bool newestFirst,
        CancellationToken cancellationToken)
    {
        if (newestFirst)
        {
            return await GetNextQueueOrderAsync(connection, cancellationToken);
        }

        const string sql = @"
SELECT COALESCE(MIN(queue_order), 0) - 1
FROM " + DownloadTaskTable + @"
WHERE queue_order IS NOT NULL;";
        await using var command = new SqliteCommand(sql, connection);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? 0 : Convert.ToInt32(result);
    }

    private static DownloadQueueItem ReadItem(SqliteDataReader reader)
    {
        var payloadJson = GetNullableString(reader, 23);
        var identityPayload = QueuePreResolutionPayload.ParseOrEmpty(payloadJson);
        var createdAt = ParseTimestampOrUtcNow(GetNullableString(reader, 28));
        var updatedAt = ParseTimestampOrUtcNow(GetNullableString(reader, 29));
        var item = new DownloadQueueItem(
            reader.GetInt64(0),
            GetNullableString(reader, 1) ?? string.Empty,
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            GetNullableString(reader, 5),
            GetNullableString(reader, 6),
            GetNullableString(reader, 7),
            GetNullableString(reader, 8),
            RestoreSpotifySeedCase(GetNullableString(reader, 9),
                identityPayload["SpotifyId"]?.ToString() ?? identityPayload["spotifyId"]?.ToString()
                ?? identityPayload["SpotifyTrackId"]?.ToString() ?? identityPayload["spotifyTrackId"]?.ToString()),
            RestoreSpotifySeedCase(GetNullableString(reader, 10),
                identityPayload["SpotifyAlbumId"]?.ToString() ?? identityPayload["spotifyAlbumId"]?.ToString()),
            RestoreSpotifySeedCase(GetNullableString(reader, 11),
                identityPayload["SpotifyArtistId"]?.ToString() ?? identityPayload["spotifyArtistId"]?.ToString()),
            GetNullableString(reader, 12),
            GetNullableString(reader, 13),
            GetNullableString(reader, 14),
            GetNullableInt32(reader, 15),
            GetNullableInt64(reader, 16),
            GetNullableInt32(reader, 17),
            GetNullableInt32(reader, 18),
            GetNullableString(reader, 19),
            GetNullableString(reader, 20),
            GetNullableString(reader, 21),
            reader.GetString(22),
            payloadJson,
            GetNullableDouble(reader, 24),
            GetNullableInt32(reader, 25),
            GetNullableInt32(reader, 26),
            GetNullableString(reader, 27),
            createdAt,
            updatedAt,
            GetNullableString(reader, 30)
        );

        var withIdentities = reader.FieldCount < 40
            ? item
            : item with
            {
                QobuzTrackId = GetNullableString(reader, 31),
                QobuzAlbumId = GetNullableString(reader, 32),
                QobuzArtistId = GetNullableString(reader, 33),
                TidalTrackId = GetNullableString(reader, 34),
                TidalAlbumId = GetNullableString(reader, 35),
                TidalArtistId = GetNullableString(reader, 36),
                AmazonTrackId = EngineLinkParser.NormalizeAmazonTrackId(GetNullableString(reader, 37)),
                AmazonAlbumId = GetNullableString(reader, 38),
                AmazonArtistId = GetNullableString(reader, 39)
            };

        var withRetry = reader.FieldCount < 43
            ? withIdentities
            : withIdentities with
            {
                RetryAttemptCount = Math.Max(0, GetNullableInt32(reader, 40) ?? 0),
                RetryNextAtUtc = ParseTimestampOrNull(GetNullableString(reader, 41)),
                RetryReason = GetNullableString(reader, 42)
            };

        // progress_generation is followed by the matrix/deferred columns on newer SELECT
        // shapes: index 43/44/45 on the 46-field shapes (retry fields at 40-42) and
        // index 40/41/42 on the 43-field shapes. Older shapes stop at progress_generation.
        var progressGeneration = reader.FieldCount >= 44
            ? Math.Max(0L, GetNullableInt64(reader, 43) ?? 0L)
            : reader.FieldCount >= 41
                ? Math.Max(0L, GetNullableInt64(reader, 40) ?? 0L)
                : 0L;
        var withProgress = withRetry with { ProgressGeneration = progressGeneration };
        if (reader.FieldCount >= 46)
        {
            return withProgress with
            {
                MatrixLookupFailureCount = Math.Max(0, GetNullableInt32(reader, 44) ?? 0),
                DeferredRetryCycleStartedAtUtc = ParseTimestampOrNull(GetNullableString(reader, 45))
            };
        }

        return reader.FieldCount == 43
            ? withProgress with
            {
                MatrixLookupFailureCount = Math.Max(0, GetNullableInt32(reader, 41) ?? 0),
                DeferredRetryCycleStartedAtUtc = ParseTimestampOrNull(GetNullableString(reader, 42))
            }
            : withProgress;
    }

    private static string? GetNullableString(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static int? GetNullableInt32(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

    private static long? GetNullableInt64(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static double? GetNullableDouble(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);

    private static DateTimeOffset? ParseTimestampOrNull(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces,
            out var parsed)
            ? parsed
            : null;
    }

    private static DateTimeOffset ParseTimestampOrUtcNow(string? raw)
        => ParseTimestampOrNull(raw) ?? DateTimeOffset.UtcNow;

    /// <summary>
    /// Writes the verification record onto an existing row. Used when the queueing decision can only
    /// be made after the row exists, and when re-stamping an item that is being released.
    /// </summary>
    public async Task MarkPublicApiUnverifiedWhenQueuedAsync(
        string queueUuid,
        bool unverified,
        DateTimeOffset? queuedAtUtc,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET public_api_unverified_when_queued = @unverified,
    last_queued_at_utc = @queuedAtUtc,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("unverified", unverified ? 1 : 0);
        command.Parameters.AddWithValue("queuedAtUtc", (object?)FormatTimestampForStorage(queuedAtUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Returns the queue uuids of failed items eligible for verification-driven retry.
    /// When <paramref name="requireUnverifiedFlag"/> is false (the initial run) every failed item is
    /// returned. Cancelled items are excluded in both modes: a user cancellation is final.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetFailedForVerificationRetryAsync(
        bool requireUnverifiedFlag,
        DateTimeOffset? verifiedAtUtc = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var sql = BuildFailedForVerificationRetrySql(requireUnverifiedFlag, verifiedAtUtc.HasValue);
        await using var command = new SqliteCommand(sql, connection);
        if (verifiedAtUtc.HasValue) command.Parameters.AddWithValue("verifiedAt", FormatTimestampForStorage(verifiedAtUtc)!);
        var results = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var uuid = GetNullableString(reader, 0);
            if (!string.IsNullOrWhiteSpace(uuid))
            {
                results.Add(uuid);
            }
        }

        return results;
    }

    public Task<IReadOnlyList<string>> GetFailedForVerificationRetryAsync(
        bool requireUnverifiedFlag,
        CancellationToken cancellationToken)
        => GetFailedForVerificationRetryAsync(requireUnverifiedFlag, verifiedAtUtc: null, cancellationToken);

    private const string RetryArtifactClearAssignments = @",
    final_destinations_json = NULL,
    lyrics_status = NULL,
    staging_cleanup_status = NULL,
    staging_cleanup_error = NULL,
    staging_cleanup_at = NULL";

    /// <summary>
    /// Atomically accepts one verification-authorized retry. The verified epoch is consumed by
    /// the same conditional UPDATE that requeues the row, so a crash after the transition cannot
    /// replay it. The released row re-enters with a fresh pass budget and KEEPS its queued
    /// position: the worker's pass ordering (lowest attempt count first) decides when it runs,
    /// never a position change.
    /// </summary>
    public async Task<bool> TryRequeueVerifiedRetryAsync(
        DownloadQueueItem observed,
        string? preparedPayloadJson,
        string? preparedEngine,
        int maxRetries,
        DateTimeOffset verifiedEpochUtc,
        CancellationToken cancellationToken = default)
    {
        if (observed is null
            || string.IsNullOrWhiteSpace(observed.QueueUuid)
            || observed.UpdatedAt == default
            || !string.Equals(observed.Status, "failed", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            string? currentStatus;
            int currentCount;
            DateTimeOffset currentUpdatedAt;
            string? currentEpoch;
            await using (var read = new SqliteCommand(
                @"SELECT status, retry_attempt_count, updated_at, last_public_api_retry_verification_at_utc
                  FROM download_task WHERE queue_uuid = @queueUuid LIMIT 1;", connection, transaction))
            {
                read.Parameters.AddWithValue("queueUuid", observed.QueueUuid);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) return false;
                currentStatus = GetNullableString(reader, 0);
                currentCount = Math.Max(0, GetNullableInt32(reader, 1) ?? 0);
                currentUpdatedAt = ParseTimestampOrUtcNow(GetNullableString(reader, 2));
                currentEpoch = GetNullableString(reader, 3);
            }

            if (!string.Equals(currentStatus, observed.Status, StringComparison.OrdinalIgnoreCase)
                || currentCount != observed.RetryAttemptCount
                || currentUpdatedAt != observed.UpdatedAt
                || (!string.IsNullOrWhiteSpace(currentEpoch)
                    && ParseTimestampOrNull(currentEpoch) >= verifiedEpochUtc))
            {
                return false;
            }

            var queueOrder = await GetExistingQueueOrderAsync(connection, observed.QueueUuid, cancellationToken, transaction);
            const string sql = UpdateDownloadTaskSqlPrefix + RequeueUpdateSetClause + RetryArtifactClearAssignments + @",
    retry_attempt_count = 0,
    matrix_lookup_failure_count = 0,
    deferred_retry_cycle_started_at_utc = NULL,
    last_public_api_retry_verification_at_utc = @verifiedAt
WHERE queue_uuid = @queueUuid
  AND lower(status) = 'failed'
  AND lower(status) NOT IN ('canceled', 'cancelled', 'completed', 'complete')
  AND COALESCE(last_public_api_retry_verification_at_utc, '') < @verifiedAt
  AND julianday(COALESCE(last_queued_at_utc, created_at)) <= julianday(@verifiedAt)
  AND COALESCE(payload, '') = COALESCE(@observedPayload, '')
  AND COALESCE(engine, '') = COALESCE(@observedEngine, '')
  AND retry_attempt_count = @observedCount
  AND datetime(updated_at) = datetime(@observedUpdatedAt);";
            await using var command = new SqliteCommand(sql, connection, transaction);
            BindRequeueUpdate(command, observed.QueueUuid, queueOrder, originManual: false, preparedPayloadJson, preparedEngine);
            command.Parameters.AddWithValue("verifiedAt", FormatTimestampForStorage(verifiedEpochUtc)!);
            command.Parameters.AddWithValue("observedStatus", observed.Status.ToLowerInvariant());
            command.Parameters.AddWithValue("observedCount", observed.RetryAttemptCount);
            command.Parameters.AddWithValue("observedPayload", string.IsNullOrWhiteSpace(observed.PayloadJson) ? DBNull.Value : observed.PayloadJson);
            command.Parameters.AddWithValue("observedEngine", observed.Engine ?? string.Empty);
            command.Parameters.AddWithValue("observedUpdatedAt", FormatTimestampForStorage(observed.UpdatedAt)!);
            var affected = await command.ExecuteNonQueryAsync(cancellationToken);
            if (affected == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            await transaction.CommitAsync(cancellationToken);
            PublishQueueStateChanged(observed.QueueUuid, "queued");
            return true;
        }
        catch
        {
            try { await transaction.RollbackAsync(CancellationToken.None); }
            catch { /* A failed rollback must not mask the original failure. */ }
            throw;
        }
    }

    /// <summary>
    /// Clears recovery eligibility. Requeueing alone must not clear this flag; a new attempt
    /// may fail again and require a later verification.
    /// </summary>
    public async Task ClearPublicApiRetryFlagAsync(
        string queueUuid,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
UPDATE download_task
SET public_api_unverified_when_queued = 0,
    updated_at = CURRENT_TIMESTAMP
WHERE queue_uuid = @queueUuid;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Same storage format the retry scheduler writes with in SQL, so timestamp comparisons in
    /// SQLite (<c>datetime(...)</c> against <c>datetime('now')</c>) stay consistent between columns.
    /// </summary>
    private static string? FormatTimestampForStorage(DateTimeOffset? value)
        => value?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads just the verification-retry record for one item. Deliberately a separate read instead
    /// of an addition to the shared SELECT projection, which is duplicated across many queries.
    /// </summary>
    public async Task<(bool UnverifiedWhenQueued, DateTimeOffset? QueuedAtUtc)?> GetPublicApiRetryStampAsync(
        string queueUuid,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(queueUuid))
        {
            return null;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string sql = @"
SELECT public_api_unverified_when_queued, last_queued_at_utc
FROM download_task
WHERE queue_uuid = @queueUuid
LIMIT 1;";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("queueUuid", queueUuid);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var unverified = !reader.IsDBNull(0) && reader.GetInt32(0) != 0;
        DateTimeOffset? queuedAt = reader.IsDBNull(1)
            ? null
            : ParseTimestampOrUtcNow(reader.GetString(1));
        return (unverified, queuedAt);
    }

    private static string? NormalizeIsrc(string? isrc)
    {
        var trimmed = isrc?.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed.ToUpperInvariant();
    }

    private static string? RestoreSpotifySeedCase(string? column, string? payloadId)
    {
        var stored = NormalizeSpotifyId(column);
        var original = NormalizeSpotifyId(payloadId);
        // Earlier writers lowercased these columns. Recover casing only when the saved
        // payload corroborates that exact legacy transformation; never replace a different ID.
        return original is not null
               && (stored is null || string.Equals(stored, original.ToLowerInvariant(), StringComparison.Ordinal))
            ? original
            : stored;
    }

    private static string? NormalizeSpotifyId(string? value)
        // Spotify identifiers are case-sensitive. Reuse placeholder filtering without
        // storing its lowercased comparison value as the identity.
        => NormalizeId(value) is null ? null : value!.Trim();

    private static string? NormalizeId(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        var normalized = trimmed.ToLowerInvariant();
        return normalized is "0" or "-" or "unknown" or "n/a" or "none" or "null" or "nil"
            ? null
            : normalized;
    }

    private static object ResolveInitialMoveStatus(DownloadQueueItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.FinalizationStatus))
        {
            return item.FinalizationStatus.Trim();
        }

        if (item.DestinationFolderId.HasValue)
        {
            return IsCompletedStatus(item.Status) ? MoveStatusPending : DBNull.Value;
        }

        return IsCompletedStatus(item.Status) ? MoveStatusNotRequired : DBNull.Value;
    }

    private static string ResolveInitialEnrichmentStatus(DownloadQueueItem item)
    {
        var normalized = NormalizeEnrichmentStatus(item.EnrichmentStatus);
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            return normalized;
        }

        return item.DestinationFolderId.HasValue
            ? EnrichmentStatusPending
            : EnrichmentStatusNotRequired;
    }

    private static string NormalizeEnrichmentStatus(string? status)
    {
        var normalized = status?.Trim().ToLowerInvariant();
        return normalized switch
        {
            EnrichmentStatusPending => EnrichmentStatusPending,
            EnrichmentStatusRunning => EnrichmentStatusRunning,
            EnrichmentStatusCompleted => EnrichmentStatusCompleted,
            EnrichmentStatusFailed => EnrichmentStatusFailed,
            "cancelled" => EnrichmentStatusCanceled,
            EnrichmentStatusCanceled => EnrichmentStatusCanceled,
            EnrichmentStatusInterrupted => EnrichmentStatusInterrupted,
            EnrichmentStatusNotRequired => EnrichmentStatusNotRequired,
            _ => EnrichmentStatusPending
        };
    }

    private static bool IsCompletedStatus(string? status)
    {
        var normalized = status?.Trim().ToLowerInvariant();
        return normalized is QueueStatusCompleted or "complete";
    }
}

public sealed class DuplicateLookupRequest : DownloadIdentityLookupRequest
{
    public string ArtistName { get; init; } = string.Empty;
    public string? ArtistPrimaryName { get; init; }

    public static DuplicateLookupRequest FromQueueItem(DownloadQueueItem item)
    {
        using var payloadDocument = TryParsePayload(item.PayloadJson);
        var payload = payloadDocument?.RootElement;
        return new DuplicateLookupRequest
        {
            Isrc = FirstNonEmpty(item.Isrc, ReadPayloadString(payload, "Isrc", "isrc")),
            DeezerTrackId = FirstNonEmpty(item.DeezerTrackId, ReadPayloadString(payload, "DeezerId", "deezerId", "DeezerTrackId", "deezerTrackId")),
            DeezerAlbumId = FirstNonEmpty(item.DeezerAlbumId, ReadPayloadString(payload, "DeezerAlbumId", "deezerAlbumId")),
            DeezerArtistId = FirstNonEmpty(item.DeezerArtistId, ReadPayloadString(payload, "DeezerArtistId", "deezerArtistId")),
            SpotifyTrackId = FirstNonEmpty(item.SpotifyTrackId, ReadPayloadString(payload, "SpotifyId", "spotifyId", "SpotifyTrackId", "spotifyTrackId")),
            SpotifyAlbumId = FirstNonEmpty(item.SpotifyAlbumId, ReadPayloadString(payload, "SpotifyAlbumId", "spotifyAlbumId")),
            SpotifyArtistId = FirstNonEmpty(item.SpotifyArtistId, ReadPayloadString(payload, "SpotifyArtistId", "spotifyArtistId")),
            AppleTrackId = FirstNonEmpty(item.AppleTrackId, ReadPayloadString(payload, "AppleId", "appleId", "AppleTrackId", "appleTrackId")),
            AppleAlbumId = FirstNonEmpty(item.AppleAlbumId, ReadPayloadString(payload, "AppleAlbumId", "appleAlbumId")),
            AppleArtistId = FirstNonEmpty(item.AppleArtistId, ReadPayloadString(payload, "AppleArtistId", "appleArtistId")),
            QobuzTrackId = FirstNonEmpty(item.QobuzTrackId, ReadPayloadString(payload, "QobuzId", "qobuzId", "QobuzTrackId", "qobuzTrackId")),
            TidalTrackId = FirstNonEmpty(item.TidalTrackId, ReadPayloadString(payload, "TidalId", "tidalId", "TidalTrackId", "tidalTrackId")),
            AmazonTrackId = EngineLinkParser.NormalizeAmazonTrackId(item.AmazonTrackId)
                ?? EngineLinkParser.NormalizeAmazonTrackId(ReadPayloadString(payload, "AmazonId", "amazonId", "AmazonTrackId", "amazonTrackId")),
            ArtistName = item.ArtistName,
            TrackTitle = item.TrackTitle,
            DurationMs = item.DurationMs ?? ReadPayloadInt(payload, "DurationMs", "durationMs"),
            DestinationFolderId = item.DestinationFolderId ?? ReadPayloadLong(payload, "DestinationFolderId", "destinationFolderId"),
            ContentType = FirstNonEmpty(item.ContentType, ReadPayloadString(payload, "ContentType", "contentType"))
        };
    }

    private static JsonDocument? TryParsePayload(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(payloadJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadPayloadString(JsonElement? root, params string[] names)
    {
        if (root?.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return names
            .Select(name => root.Value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null)
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
    }

    private static int? ReadPayloadInt(JsonElement? root, params string[] names)
    {
        var value = ReadPayloadLong(root, names);
        return value is >= int.MinValue and <= int.MaxValue ? (int)value.Value : null;
    }

    private static long? ReadPayloadLong(JsonElement? root, params string[] names)
    {
        if (root?.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (!root.Value.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var numeric))
            {
                return numeric;
            }

            if (value.ValueKind == JsonValueKind.String
                && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();
}

public sealed class MetadataLookupRequest
{
    public required string ArtistName { get; init; }
    public required string TrackTitle { get; init; }
    public long? DestinationFolderId { get; init; }
    public string? ContentType { get; init; }
    public string? ArtistPrimaryName { get; init; }
}

public sealed record WatchlistQueueState(
    string QueueUuid,
    string Status,
    string? EnrichmentStatus,
    string? FinalizationStatus,
    DateTimeOffset UpdatedAt);

public sealed record DownloadQueueItem(
    long Id,
    string QueueUuid,
    string Engine,
    string ArtistName,
    string TrackTitle,
    string? Isrc,
    string? DeezerTrackId,
    string? DeezerAlbumId,
    string? DeezerArtistId,
    string? SpotifyTrackId,
    string? SpotifyAlbumId,
    string? SpotifyArtistId,
    string? AppleTrackId,
    string? AppleAlbumId,
    string? AppleArtistId,
    int? DurationMs,
    long? DestinationFolderId,
    int? QualityRank,
    int? QueueOrder,
    string? ContentType,
    string? FinalizationStatus,
    string? EnrichmentStatus,
    string Status,
    string? PayloadJson,
    double? Progress,
    int? Downloaded,
    int? Failed,
    string? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? FinalDestinationsJson = null)
{
    public string? QobuzTrackId { get; init; }
    public string? QobuzAlbumId { get; init; }
    public string? QobuzArtistId { get; init; }
    public string? TidalTrackId { get; init; }
    public string? TidalAlbumId { get; init; }
    public string? TidalArtistId { get; init; }
    public string? AmazonTrackId { get; init; }
    public string? AmazonAlbumId { get; init; }
    public string? AmazonArtistId { get; init; }

    /// <summary>
    /// Eligible for public-API verification recovery. The historical column name is retained for
    /// compatibility; public-dependent items are marked centrally regardless of prior verification,
    /// because an API can become unavailable later. Cleared on success or user cancellation.
    /// </summary>
    public bool PublicApiUnverifiedWhenQueued { get; init; }

    /// <summary>
    /// Original queue-admission time, used to reject verification events older than the file.
    /// Recovery attempts have a separate persisted verification timestamp.
    /// </summary>
    public DateTimeOffset? LastQueuedAtUtc { get; init; }

    /// <summary>
    /// Monotonic identity of the current execution attempt. Incremented whenever an attempt
    /// ends (retry scheduled/deferred) or a new attempt is admitted (requeue/resume), so a
    /// progress value can be matched to the attempt that produced it. Legacy rows report 0.
    /// </summary>
    public long ProgressGeneration { get; init; }

    /// <summary>Durable retry state used by the queue API; legacy rows report zero/null.</summary>
    public int RetryAttemptCount { get; init; }
    public DateTimeOffset? RetryNextAtUtc { get; init; }
    public string? RetryReason { get; init; }

    /// <summary>
    /// Consecutive catalogue/matrix executions that failed before answering. The initial
    /// execution counts as one; eight six-hour rechecks make nine. Cleared when a matrix
    /// execution finally answers.
    /// </summary>
    public int MatrixLookupFailureCount { get; init; }

    /// <summary>
    /// When the current deferred-Failed cycle began (fast-retry exhaustion). While set, the
    /// row is persisted as failed with <see cref="RetryNextAtUtc"/> as its release deadline.
    /// </summary>
    public DateTimeOffset? DeferredRetryCycleStartedAtUtc { get; init; }

    public DownloadQueueItem(
        long Id,
        string QueueUuid,
        string Engine,
        string ArtistName,
        string TrackTitle,
        string? Isrc,
        string? DeezerTrackId,
        string? DeezerAlbumId,
        string? DeezerArtistId,
        string? SpotifyTrackId,
        string? SpotifyAlbumId,
        string? SpotifyArtistId,
        string? AppleTrackId,
        string? AppleAlbumId,
        string? AppleArtistId,
        int? DurationMs,
        long? DestinationFolderId,
        int? QualityRank,
        int? QueueOrder,
        string? ContentType,
        string Status,
        string? PayloadJson,
        double? Progress,
        int? Downloaded,
        int? Failed,
        string? Error,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt)
        : this(
            Id,
            QueueUuid,
            Engine,
            ArtistName,
            TrackTitle,
            Isrc,
            DeezerTrackId,
            DeezerAlbumId,
            DeezerArtistId,
            SpotifyTrackId,
            SpotifyAlbumId,
            SpotifyArtistId,
            AppleTrackId,
            AppleAlbumId,
            AppleArtistId,
            DurationMs,
            DestinationFolderId,
            QualityRank,
            QueueOrder,
            ContentType,
            FinalizationStatus: null,
            EnrichmentStatus: null,
            Status,
            PayloadJson,
            Progress,
            Downloaded,
            Failed,
            Error,
            CreatedAt,
            UpdatedAt)
    {
    }

    public DownloadQueueItem(
        long Id,
        string QueueUuid,
        string Engine,
        string ArtistName,
        string TrackTitle,
        string? Isrc,
        string? DeezerTrackId,
        string? DeezerAlbumId,
        string? DeezerArtistId,
        string? SpotifyTrackId,
        string? SpotifyAlbumId,
        string? SpotifyArtistId,
        string? AppleTrackId,
        string? AppleAlbumId,
        string? AppleArtistId,
        int? DurationMs,
        long? DestinationFolderId,
        int? QualityRank,
        int? QueueOrder,
        string Status,
        string? PayloadJson,
        double? Progress,
        int? Downloaded,
        int? Failed,
        string? Error,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt)
        : this(
            Id,
            QueueUuid,
            Engine,
            ArtistName,
            TrackTitle,
            Isrc,
            DeezerTrackId,
            DeezerAlbumId,
            DeezerArtistId,
            SpotifyTrackId,
            SpotifyAlbumId,
            SpotifyArtistId,
            AppleTrackId,
            AppleAlbumId,
            AppleArtistId,
            DurationMs,
            DestinationFolderId,
            QualityRank,
            QueueOrder,
            ContentType: null,
            FinalizationStatus: null,
            EnrichmentStatus: null,
            Status,
            PayloadJson,
            Progress,
            Downloaded,
            Failed,
            Error,
            CreatedAt,
            UpdatedAt)
    {
    }
}
