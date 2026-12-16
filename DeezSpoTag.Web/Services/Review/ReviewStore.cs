using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;

namespace DeezSpoTag.Web.Services.Review;

/// <summary>
/// Durable persistence for files AutoTag flagged for manual review.
///
/// One row per flagged file identity: the queued snapshot (what the file claimed to be
/// when it entered enrichment), the candidate snapshot (what the provider/fingerprint
/// said it was), the destination folder the file belongs to, and where the audio lives
/// now. The audio itself is moved into the configured review folder by the caller;
/// this store only records where it went so the Review tab can find it again after a
/// restart and legacy <c>.review.txt</c> reports can be imported exactly once.
///
/// All operations are synchronous because review routing happens inside the AutoTag
/// status callback, which has no async context to give up.
/// </summary>
public sealed class ReviewStore
{
    public const string StatusRouting = "routing";
    public const string StatusPending = "pending";
    public const string StatusReturned = "returned";
    public const string StatusDisregarded = "disregarded";

    /// <summary>
    /// Terminal-unresolved: the row could not be completed safely (for example
    /// it lost its destination claim in the reservation migration). It is
    /// never executed, returned, edited, or disregarded automatically; its
    /// recorded plan is kept for manual inspection.
    /// </summary>
    public const string StatusUnresolved = "unresolved";

    private const string ReviewFolderName = "review";
    private const string DatabaseFileName = "review.db";
    private const string DeleteFolderName = "delete";

    internal static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac", ".wav", ".aiff", ".aif", ".alac", ".m4a", ".m4b", ".mp4",
        ".aac", ".mp3", ".wma", ".ogg", ".oga", ".opus", ".ape", ".wv", ".dsf", ".mka"
    };

    private static readonly TimeSpan RoutingStaleAfter = TimeSpan.FromMinutes(2);

    private readonly object _gate = new();
    private readonly string _connectionString;
    private readonly ILogger<ReviewStore> _logger;
    private readonly TimeProvider _clock;
    private bool _initialized;

    public ReviewStore(IWebHostEnvironment env, ILogger<ReviewStore> logger, TimeProvider? clock = null)
        : this(Path.Join(AppDataPaths.GetDataRoot(env), ReviewFolderName, DatabaseFileName), logger, clock)
    {
    }

    internal ReviewStore(string databasePath, ILogger<ReviewStore> logger, TimeProvider? clock = null)
    {
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath)) ?? string.Empty;
        Directory.CreateDirectory(directory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public sealed class ReviewItem
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Status { get; set; } = StatusPending;
        public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        public string? JobId { get; set; }
        public string? RunIntent { get; set; }
        public string? Reason { get; set; }
        public string? OriginalPath { get; set; }
        public string ReviewPath { get; set; } = string.Empty;
        public long? DestinationFolderId { get; set; }
        public string? ProfileId { get; set; }
        public string? ProfileName { get; set; }
        public string? ManualReleasePreference { get; set; }

        // Queued snapshot: identity the file carried before enrichment rewrote it.
        public string? SourceTitle { get; set; }
        public string? SourceArtist { get; set; }
        public string? SourceAlbum { get; set; }
        public string? SourceIsrc { get; set; }
        public double? SourceDurationSeconds { get; set; }

        // Candidate snapshot: identity the provider/fingerprint proposed instead.
        public string? CandidateTitle { get; set; }
        public string? CandidateArtist { get; set; }
        public string? CandidateAlbum { get; set; }
        public string? CandidateIsrc { get; set; }
        public double? CandidateDurationSeconds { get; set; }

        // Tracklist preview identity of the queued (source) track, captured from the
        // originating download queue item so the queued row can play the tracklist
        // preview of what was originally requested — independent of the downloaded file.
        public string? QueuedDeezerTrackId { get; set; }
        public string? QueuedPreviewUrl { get; set; }

        public string FlaggedFieldsJson { get; set; } = "[]";
        public string? LegacyReportPath { get; set; }
        public string? ReturnJobId { get; set; }
        public string? StagingPath { get; set; }
        public string? DisregardPath { get; set; }

        /// <summary>
        /// Serialized <see cref="ReviewRouting.ReviewMovePlan"/> captured before the
        /// audio bundle starts moving, so an interrupted routing can be completed
        /// (or safely resumed) from the exact recorded file list. Null on rows
        /// flagged before bundle routing existed; those reconcile audio-only.
        /// </summary>
        public string? MovePlanJson { get; set; }

        /// <summary>Persisted staging plan for Return to enrichment, recorded before files move.</summary>
        public string? ReturnPlanJson { get; set; }

        /// <summary>Persisted delete-folder plan for Disregard, recorded before files move.</summary>
        public string? DisregardPlanJson { get; set; }

        public IReadOnlyList<string> FlaggedFields
        {
            get
            {
                try
                {
                    return JsonSerializer.Deserialize<string[]>(FlaggedFieldsJson) ?? [];
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return [];
                }
            }
        }
    }

    public sealed record ReviewFileTags(
        string? Title,
        string? Artist,
        string? Album,
        string? Isrc,
        double? DurationSeconds);

    public sealed record ParsedReviewReport(
        string? JobId,
        DateTimeOffset? Timestamp,
        string? Reason,
        string? OriginalPath,
        ReviewFileTags Source,
        ReviewFileTags Candidate);

    /// <summary>
    /// Fields whose queued and candidate values both exist and disagree. Duration uses a
    /// one-second tolerance so rounding between providers does not flag every file.
    /// </summary>
    public static IReadOnlyList<string> ComputeFlaggedFields(ReviewItem item)
    {
        var flagged = new List<string>();
        if (ValuesDiffer(item.SourceTitle, item.CandidateTitle)) flagged.Add("title");
        if (ValuesDiffer(item.SourceArtist, item.CandidateArtist)) flagged.Add("artist");
        if (ValuesDiffer(item.SourceAlbum, item.CandidateAlbum)) flagged.Add("album");
        if (ValuesDiffer(item.SourceIsrc, item.CandidateIsrc)) flagged.Add("isrc");
        if (item.SourceDurationSeconds.HasValue
            && item.CandidateDurationSeconds.HasValue
            && Math.Abs(item.SourceDurationSeconds.Value - item.CandidateDurationSeconds.Value) > 1.0)
        {
            flagged.Add("duration");
        }

        return flagged;
    }

    /// <summary>
    /// The highlighted conflicting fields for display. Stored fields (source vs
    /// candidate, computed automatically at flag time) win; when none were
    /// captured — provider failure or legacy import with no candidate — they
    /// are derived automatically at read time from the queued snapshot vs the
    /// file's current tags, so a partially rewritten file still highlights
    /// exactly the fields that conflict.
    /// </summary>
    public static IReadOnlyList<string> ComputeEffectiveFlaggedFields(ReviewItem item, ReviewFileTags? current)
    {
        var flagged = item.FlaggedFields;
        if (flagged.Count > 0 || current == null)
        {
            return flagged;
        }

        var probe = new ReviewItem
        {
            SourceTitle = item.SourceTitle,
            SourceArtist = item.SourceArtist,
            SourceAlbum = item.SourceAlbum,
            SourceIsrc = item.SourceIsrc,
            SourceDurationSeconds = item.SourceDurationSeconds,
            CandidateTitle = current.Title,
            CandidateArtist = current.Artist,
            CandidateAlbum = current.Album,
            CandidateIsrc = current.Isrc,
            CandidateDurationSeconds = current.DurationSeconds
        };
        return ComputeFlaggedFields(probe);
    }

    private static bool ValuesDiffer(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left)
           && !string.IsNullOrWhiteSpace(right)
           && !string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Inserts a newly flagged file, or refreshes the still-open row for the same review
    /// path when a run replays its review status. Terminal rows (returned/disregarded)
    /// are never revived; a later flag at the same path becomes a new row.
    /// </summary>
    public ReviewItem UpsertFlagged(ReviewItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(item.ReviewPath))
        {
            throw new ArgumentException("A review item requires a review path.", nameof(item));
        }

        item.ReviewPath = Path.GetFullPath(item.ReviewPath);
        item.FlaggedFieldsJson = JsonSerializer.Serialize(ComputeFlaggedFields(item));
        var now = _clock.GetUtcNow();
        if (item.CreatedAt == default) item.CreatedAt = now;
        item.UpdatedAt = now;

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            return UpsertFlaggedCore(connection, item, transaction: null);
        }
    }

    private ReviewItem UpsertFlaggedCore(SqliteConnection connection, ReviewItem item, SqliteTransaction? transaction)
    {
        item.ReviewPath = Path.GetFullPath(item.ReviewPath);
        item.FlaggedFieldsJson = JsonSerializer.Serialize(ComputeFlaggedFields(item));
        var now = _clock.GetUtcNow();
        if (item.CreatedAt == default) item.CreatedAt = now;
        item.UpdatedAt = now;

        var existingId = QueryOpenIdForReviewPath(connection, item.ReviewPath, transaction);
        if (!string.IsNullOrWhiteSpace(existingId))
        {
            // A replayed status may carry a thinner snapshot than the first flag
            // (e.g. no source/candidate fields). Merge from the open row so a
            // replay can never erase the queued snapshot, destination, or profile
            // captured originally, and keep the original row's status/creation.
            var existing = ReadById(connection, existingId, transaction);
            if (existing != null)
            {
                item.Id = existingId;
                item.Status = existing.Status;
                item.CreatedAt = existing.CreatedAt;
                item.JobId ??= existing.JobId;
                item.RunIntent ??= existing.RunIntent;
                item.Reason ??= existing.Reason;
                item.OriginalPath ??= existing.OriginalPath;
                item.DestinationFolderId ??= existing.DestinationFolderId;
                item.ProfileId ??= existing.ProfileId;
                item.ProfileName ??= existing.ProfileName;
                item.ManualReleasePreference ??= existing.ManualReleasePreference;
                item.SourceTitle ??= existing.SourceTitle;
                item.SourceArtist ??= existing.SourceArtist;
                item.SourceAlbum ??= existing.SourceAlbum;
                item.SourceIsrc ??= existing.SourceIsrc;
                item.SourceDurationSeconds ??= existing.SourceDurationSeconds;
                item.CandidateTitle ??= existing.CandidateTitle;
                item.CandidateArtist ??= existing.CandidateArtist;
                item.CandidateAlbum ??= existing.CandidateAlbum;
                item.CandidateIsrc ??= existing.CandidateIsrc;
                item.CandidateDurationSeconds ??= existing.CandidateDurationSeconds;
                item.QueuedDeezerTrackId ??= existing.QueuedDeezerTrackId;
                item.QueuedPreviewUrl ??= existing.QueuedPreviewUrl;
                item.LegacyReportPath ??= existing.LegacyReportPath;
                item.MovePlanJson ??= existing.MovePlanJson;
                item.FlaggedFieldsJson = JsonSerializer.Serialize(ComputeFlaggedFields(item));
                item.UpdatedAt = now;
            }

            UpdateRow(connection, item, existingId, transaction);
            return ReadById(connection, existingId, transaction) ?? item;
        }

        if (string.IsNullOrWhiteSpace(item.Id))
        {
            item.Id = Guid.NewGuid().ToString("N");
        }

        InsertRow(connection, item, transaction);
        return item;
    }

    public sealed record ReviewRouteReservationResult(ReviewItem? Item, IReadOnlyList<string> Conflicts)
    {
        public bool Reserved => Item != null;

        /// <summary>
        /// The already-routing row for the same original source path, when a
        /// concurrent flag for that source won the reservation transaction.
        /// The caller must return this row instead of reserving again.
        /// </summary>
        public ReviewItem? ReplayItem { get; init; }
    }

    /// <summary>
    /// Saves the review row with its recorded move plan and claims every
    /// destination in the same SQLite transaction. A destination is
    /// unavailable when another open row already claims it or a file exists
    /// there; the caller then re-plans with a new suffix for the whole group.
    /// </summary>
    public ReviewRouteReservationResult TrySaveReviewRoute(
        ReviewItem item,
        ReviewRouting.ReviewMovePlan plan)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(plan);
        if (string.IsNullOrWhiteSpace(item.ReviewPath))
        {
            throw new ArgumentException("A review item requires a review path.", nameof(item));
        }

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var transaction = connection.BeginTransaction(System.Data.IsolationLevel.Serializable, deferred: false);

            // Stale claims (rows that are no longer open) never block anything.
            using (var prune = connection.CreateCommand())
            {
                prune.Transaction = transaction;
                prune.CommandText = """
                    DELETE FROM review_move_reservations
                    WHERE item_id NOT IN (
                        SELECT id FROM review_items WHERE status IN (@pending, @routing)
                    );
                    """;
                prune.Parameters.AddWithValue("@pending", StatusPending);
                prune.Parameters.AddWithValue("@routing", StatusRouting);
                prune.ExecuteNonQuery();
            }

            // Same-source replay, decided inside the write transaction: when
            // another row for this exact original path is already routing with
            // a recorded plan, that row owns the file. Two concurrent flags
            // for one source can therefore never reserve two destinations.
            if (!string.IsNullOrWhiteSpace(item.OriginalPath))
            {
                string sourceFull;
                try
                {
                    sourceFull = Path.GetFullPath(item.OriginalPath);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    sourceFull = item.OriginalPath;
                }

                using var replayCheck = connection.CreateCommand();
                replayCheck.Transaction = transaction;
                replayCheck.CommandText = """
                    SELECT * FROM review_items
                    WHERE status = @routing
                      AND move_plan_json IS NOT NULL
                      AND lower(original_path) = lower(@path)
                      AND id <> @id
                    ORDER BY created_utc DESC
                    LIMIT 1;
                    """;
                replayCheck.Parameters.AddWithValue("@routing", StatusRouting);
                replayCheck.Parameters.AddWithValue("@path", sourceFull);
                replayCheck.Parameters.AddWithValue("@id", item.Id ?? string.Empty);
                using var replayReader = replayCheck.ExecuteReader();
                if (replayReader.Read())
                {
                    var replayItem = ReadItem(replayReader);
                    // Roll back the prune by disposing the transaction unset.
                    return new ReviewRouteReservationResult(null, []) { ReplayItem = replayItem };
                }
            }

            var conflicts = new List<string>();
            var normalizedDestinations = new List<string>();
            foreach (var operation in plan.Operations)
            {
                var destination = Path.GetFullPath(operation.DestinationPath);
                normalizedDestinations.Add(destination);
                using var check = connection.CreateCommand();
                check.Transaction = transaction;
                check.CommandText = """
                    SELECT item_id FROM review_move_reservations
                    WHERE destination_path = @path LIMIT 1;
                    """;
                check.Parameters.AddWithValue("@path", destination);
                var claimedBy = check.ExecuteScalar() as string;
                if (!string.IsNullOrWhiteSpace(claimedBy)
                    && !string.Equals(claimedBy, item.Id, StringComparison.OrdinalIgnoreCase))
                {
                    conflicts.Add(destination);
                    continue;
                }

                if (File.Exists(destination))
                {
                    conflicts.Add(destination);
                }
            }

            if (conflicts.Count > 0)
            {
                return new ReviewRouteReservationResult(null, conflicts);
            }

            item.MovePlanJson = ReviewRouting.SerializeMovePlan(plan);
            var persisted = UpsertFlaggedCore(connection, item, transaction);

            using (var clear = connection.CreateCommand())
            {
                clear.Transaction = transaction;
                clear.CommandText = "DELETE FROM review_move_reservations WHERE item_id = @id;";
                clear.Parameters.AddWithValue("@id", persisted.Id);
                clear.ExecuteNonQuery();
            }

            try
            {
                foreach (var operation in plan.Operations)
                {
                    using var claim = connection.CreateCommand();
                    claim.Transaction = transaction;
                    claim.CommandText = """
                        INSERT INTO review_move_reservations (destination_path, item_id)
                        VALUES (@path, @id);
                        """;
                    claim.Parameters.AddWithValue("@path", Path.GetFullPath(operation.DestinationPath));
                    claim.Parameters.AddWithValue("@id", persisted.Id);
                    claim.ExecuteNonQuery();
                }

                transaction.Commit();
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 or 19)
            {
                // Lost a destination claim to a concurrent worker (or the
                // database was briefly busy): report the destinations as
                // conflicting so the caller re-plans the whole group.
                _logger.LogDebug(ex, "Review destination reservation conflicted for {ItemId}; re-planning.", persisted.Id);
                return new ReviewRouteReservationResult(null, normalizedDestinations);
            }

            return new ReviewRouteReservationResult(persisted, []);
        }
    }

    /// <summary>
    /// True when no other open row claims any destination of the recorded
    /// plan. Plans recorded before reservations existed have no claims at all
    /// and remain executable; a plan whose destinations are claimed by
    /// another row — or only partly by this row — must never be executed.
    /// </summary>
    public bool HasExclusiveClaimForPlan(string itemId, ReviewRouting.ReviewMovePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var destinations = plan.Operations
            .Select(operation => Path.GetFullPath(operation.DestinationPath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (destinations.Count == 0)
        {
            return true;
        }

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT destination_path, item_id FROM review_move_reservations"
                + " WHERE destination_path IN ("
                + string.Join(", ", destinations.Select((_, index) => $"@p{index}"))
                + ");";
            for (var i = 0; i < destinations.Count; i++)
            {
                command.Parameters.AddWithValue($"@p{i}", destinations[i]);
            }

            var ownerByDestination = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ownerByDestination[reader.GetString(0)] = reader.GetString(1);
            }

            if (ownerByDestination.Count == 0)
            {
                return true;
            }

            return ownerByDestination.Count == destinations.Count
                && ownerByDestination.Values.All(owner =>
                    string.Equals(owner, itemId, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// Atomically claims the Return intent for every item of one group: all
    /// items must still be pending and must not already belong to a different
    /// in-progress return. The stable job id doubles as group membership.
    /// </summary>
    public bool TryClaimReturnGroup(IEnumerable<string> itemIds, string jobId, out string? error, string? replaceableJobId = null)
    {
        error = null;
        var ids = itemIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (ids.Count == 0 || string.IsNullOrWhiteSpace(jobId))
        {
            error = "A return group requires items and a job id.";
            return false;
        }

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var transaction = connection.BeginTransaction(System.Data.IsolationLevel.Serializable, deferred: false);
            foreach (var id in ids)
            {
                using var select = connection.CreateCommand();
                select.Transaction = transaction;
                select.CommandText = "SELECT status, return_job_id, disregard_plan_json FROM review_items WHERE id = @id LIMIT 1;";
                select.Parameters.AddWithValue("@id", id);
                using var reader = select.ExecuteReader();
                if (!reader.Read())
                {
                    error = "Review item was not found.";
                    return false;
                }

                var status = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                var returnJobId = reader.IsDBNull(1) ? null : reader.GetString(1);
                var disregardPlanJson = reader.IsDBNull(2) ? null : reader.GetString(2);
                if (!string.Equals(status, StatusPending, StringComparison.OrdinalIgnoreCase))
                {
                    error = "Only pending review items can be returned to enrichment.";
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(disregardPlanJson))
                {
                    error = "This file is involved in being disregarded; finish that action first.";
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(returnJobId)
                    && !string.Equals(returnJobId, jobId, StringComparison.Ordinal)
                    && !string.Equals(returnJobId, replaceableJobId, StringComparison.Ordinal))
                {
                    error = "Another return is already in progress for this file.";
                    return false;
                }
            }

            var now = Format(_clock.GetUtcNow());
            foreach (var id in ids)
            {
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE review_items
                    SET return_job_id = @job, updated_utc = @now
                    WHERE id = @id;
                    """;
                update.Parameters.AddWithValue("@job", jobId);
                update.Parameters.AddWithValue("@now", now);
                update.Parameters.AddWithValue("@id", id);
                update.ExecuteNonQuery();
            }

            transaction.Commit();
            return true;
        }
    }

    /// <summary>Releases the return intent recorded for a group (used when admission fails or rolls back).</summary>
    public void ClearReturnGroupIntent(IEnumerable<string> itemIds, string? onlyJobId = null)
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var transaction = connection.BeginTransaction(System.Data.IsolationLevel.Serializable, deferred: false);
            var now = Format(_clock.GetUtcNow());
            foreach (var id in itemIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE review_items
                    SET return_job_id = NULL, updated_utc = @now
                    WHERE id = @id AND (@job IS NULL OR return_job_id = @job);
                    """;
                update.Parameters.AddWithValue("@job", (object?)onlyJobId ?? DBNull.Value);
                update.Parameters.AddWithValue("@now", now);
                update.Parameters.AddWithValue("@id", id);
                update.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    /// <summary>
    /// An in-flight (routing) row already recorded for the same original source
    /// path, used to replay a flag against its saved move plan instead of
    /// re-planning against files that already moved. Pending rows deliberately
    /// do not qualify: a new file at the same source path is a new flag.
    /// </summary>
    public ReviewItem? FindOpenPlanByOriginalPath(string originalPath)
    {
        if (string.IsNullOrWhiteSpace(originalPath)) return null;
        string normalized;
        try
        {
            normalized = Path.GetFullPath(originalPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT * FROM review_items
                WHERE status = @routing
                  AND move_plan_json IS NOT NULL
                  AND lower(original_path) = lower(@path)
                ORDER BY created_utc DESC
                LIMIT 1;
                """;
            command.Parameters.AddWithValue("@pending", StatusPending);
            command.Parameters.AddWithValue("@routing", StatusRouting);
            command.Parameters.AddWithValue("@path", normalized);
            using var reader = command.ExecuteReader();
            return reader.Read() ? ReadItem(reader) : null;
        }
    }

    public ReviewItem? GetById(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            return ReadById(connection, id.Trim());
        }
    }

    /// <summary>Pending (and not-yet-reconciled routing) items, oldest first.</summary>
    public IReadOnlyList<ReviewItem> ListPending()
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            var items = new List<ReviewItem>();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT * FROM review_items
                WHERE status IN (@pending, @routing)
                ORDER BY created_utc ASC, id ASC;
                """;
            command.Parameters.AddWithValue("@pending", StatusPending);
            command.Parameters.AddWithValue("@routing", StatusRouting);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                items.Add(ReadItem(reader));
            }

            return items;
        }
    }

    public bool MarkPending(string id)
        => UpdateStatus(id, StatusRouting, StatusPending);

    public bool UpdateStatus(string id, string fromStatus, string toStatus)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE review_items SET status = @to, updated_utc = @now
                WHERE id = @id AND status = @from;
                """;
            command.Parameters.AddWithValue("@to", toStatus);
            command.Parameters.AddWithValue("@from", fromStatus);
            command.Parameters.AddWithValue("@now", Format(_clock.GetUtcNow()));
            command.Parameters.AddWithValue("@id", id.Trim());
            return command.ExecuteNonQuery() == 1;
        }
    }

    public void SetStagingPath(string id, string? stagingPath)
    {
        if (string.IsNullOrWhiteSpace(id)) return;

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE review_items SET staging_path = @staging, updated_utc = @now WHERE id = @id;
                """;
            command.Parameters.AddWithValue("@staging", (object?)stagingPath ?? DBNull.Value);
            command.Parameters.AddWithValue("@now", Format(_clock.GetUtcNow()));
            command.Parameters.AddWithValue("@id", id.Trim());
            command.ExecuteNonQuery();
        }
    }

    public void UpdateReviewPath(string id, string reviewPath)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(reviewPath)) return;

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE review_items SET review_path = @path, updated_utc = @now WHERE id = @id;
                """;
            command.Parameters.AddWithValue("@path", Path.GetFullPath(reviewPath));
            command.Parameters.AddWithValue("@now", Format(_clock.GetUtcNow()));
            command.Parameters.AddWithValue("@id", id.Trim());
            command.ExecuteNonQuery();
        }
    }

    public void UpdateDestinationFolderId(string id, long destinationFolderId)
    {
        if (string.IsNullOrWhiteSpace(id) || destinationFolderId <= 0) return;

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE review_items
                SET destination_folder_id = @folderId, updated_utc = @now
                WHERE id = @id AND destination_folder_id IS NULL;
                """;
            command.Parameters.AddWithValue("@folderId", destinationFolderId);
            command.Parameters.AddWithValue("@now", Format(_clock.GetUtcNow()));
            command.Parameters.AddWithValue("@id", id.Trim());
            command.ExecuteNonQuery();
        }
    }

    public void UpdateProfile(string id, string? profileId, string? profileName)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        if (string.IsNullOrWhiteSpace(profileId) && string.IsNullOrWhiteSpace(profileName)) return;

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE review_items
                SET profile_id = COALESCE(profile_id, @profileId),
                    profile_name = COALESCE(profile_name, @profileName),
                    updated_utc = @now
                WHERE id = @id;
                """;
            command.Parameters.AddWithValue("@profileId", (object?)profileId ?? DBNull.Value);
            command.Parameters.AddWithValue("@profileName", (object?)profileName ?? DBNull.Value);
            command.Parameters.AddWithValue("@now", Format(_clock.GetUtcNow()));
            command.Parameters.AddWithValue("@id", id.Trim());
            command.ExecuteNonQuery();
        }
    }

    /// <summary>Fills the queued-preview identity once, when it is not already known.</summary>
    public void UpdateQueuedPreview(string id, string? deezerTrackId, string? previewUrl)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        if (string.IsNullOrWhiteSpace(deezerTrackId) && string.IsNullOrWhiteSpace(previewUrl)) return;

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE review_items
                SET queued_deezer_track_id = COALESCE(queued_deezer_track_id, @deezerTrackId),
                    queued_preview_url = COALESCE(queued_preview_url, @previewUrl),
                    updated_utc = @now
                WHERE id = @id;
                """;
            command.Parameters.AddWithValue("@deezerTrackId", (object?)deezerTrackId ?? DBNull.Value);
            command.Parameters.AddWithValue("@previewUrl", (object?)previewUrl ?? DBNull.Value);
            command.Parameters.AddWithValue("@now", Format(_clock.GetUtcNow()));
            command.Parameters.AddWithValue("@id", id.Trim());
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Fills still-empty source (queued) snapshot fields and recomputes the
    /// highlighted conflicting fields from source vs candidate. Used to repair
    /// rows that were flagged/backfilled before their source snapshot existed.
    /// </summary>
    public bool UpdateSourceSnapshot(
        string id,
        string? title,
        string? artist,
        string? album,
        string? isrc,
        double? durationSeconds)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;

        var existing = GetById(id.Trim());
        if (existing == null) return false;

        var merged = new ReviewItem
        {
            SourceTitle = string.IsNullOrWhiteSpace(existing.SourceTitle) ? title : existing.SourceTitle,
            SourceArtist = string.IsNullOrWhiteSpace(existing.SourceArtist) ? artist : existing.SourceArtist,
            SourceAlbum = string.IsNullOrWhiteSpace(existing.SourceAlbum) ? album : existing.SourceAlbum,
            SourceIsrc = string.IsNullOrWhiteSpace(existing.SourceIsrc) ? isrc : existing.SourceIsrc,
            SourceDurationSeconds = existing.SourceDurationSeconds ?? durationSeconds,
            CandidateTitle = existing.CandidateTitle,
            CandidateArtist = existing.CandidateArtist,
            CandidateAlbum = existing.CandidateAlbum,
            CandidateIsrc = existing.CandidateIsrc,
            CandidateDurationSeconds = existing.CandidateDurationSeconds
        };
        var flaggedJson = JsonSerializer.Serialize(ComputeFlaggedFields(merged));

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE review_items
                SET source_title = @title,
                    source_artist = @artist,
                    source_album = @album,
                    source_isrc = @isrc,
                    source_duration_seconds = @durationSeconds,
                    flagged_fields_json = @flagged,
                    updated_utc = @now
                WHERE id = @id;
                """;
            command.Parameters.AddWithValue("@title", (object?)merged.SourceTitle ?? DBNull.Value);
            command.Parameters.AddWithValue("@artist", (object?)merged.SourceArtist ?? DBNull.Value);
            command.Parameters.AddWithValue("@album", (object?)merged.SourceAlbum ?? DBNull.Value);
            command.Parameters.AddWithValue("@isrc", (object?)merged.SourceIsrc ?? DBNull.Value);
            command.Parameters.AddWithValue("@durationSeconds", (object?)merged.SourceDurationSeconds ?? DBNull.Value);
            command.Parameters.AddWithValue("@flagged", flaggedJson);
            command.Parameters.AddWithValue("@now", Format(_clock.GetUtcNow()));
            command.Parameters.AddWithValue("@id", id.Trim());
            command.ExecuteNonQuery();
        }

        return true;
    }

    public void MarkReturned(string id, string? returnJobId, string? stagingPath)
    {
        if (string.IsNullOrWhiteSpace(id)) return;

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var transaction = connection.BeginTransaction();
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE review_items
                    SET status = @returned,
                        return_job_id = @jobId,
                        staging_path = @staging,
                        updated_utc = @now
                    WHERE id = @id;
                    """;
                command.Parameters.AddWithValue("@returned", StatusReturned);
                command.Parameters.AddWithValue("@jobId", (object?)returnJobId ?? DBNull.Value);
                command.Parameters.AddWithValue("@staging", (object?)stagingPath ?? DBNull.Value);
                command.Parameters.AddWithValue("@now", Format(_clock.GetUtcNow()));
                command.Parameters.AddWithValue("@id", id.Trim());
                command.ExecuteNonQuery();
            }

            ReleaseMoveReservations(connection, transaction, id.Trim());
            transaction.Commit();
        }
    }

    public void MarkDisregarded(string id, string? disregardPath)
    {
        if (string.IsNullOrWhiteSpace(id)) return;

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var transaction = connection.BeginTransaction();
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE review_items
                    SET status = @disregarded,
                        disregard_path = @path,
                        disregard_plan_json = NULL,
                        updated_utc = @now
                    WHERE id = @id;
                    """;
                command.Parameters.AddWithValue("@disregarded", StatusDisregarded);
                command.Parameters.AddWithValue("@path", (object?)disregardPath ?? DBNull.Value);
                command.Parameters.AddWithValue("@now", Format(_clock.GetUtcNow()));
                command.Parameters.AddWithValue("@id", id.Trim());
                command.ExecuteNonQuery();
            }

            ReleaseMoveReservations(connection, transaction, id.Trim());
            transaction.Commit();
        }
    }

    private static void ReleaseMoveReservations(SqliteConnection connection, SqliteTransaction transaction, string itemId)
    {
        using var delete = connection.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM review_move_reservations WHERE item_id = @id;";
        delete.Parameters.AddWithValue("@id", itemId);
        delete.ExecuteNonQuery();
    }

    /// <summary>Persists the return staging plan (and staging path) before files move.</summary>
    public void SetReturnPlan(string id, string? returnPlanJson, string? stagingPath)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE review_items
                SET return_plan_json = @plan,
                    staging_path = @staging,
                    updated_utc = @now
                WHERE id = @id;
                """;
            command.Parameters.AddWithValue("@plan", (object?)returnPlanJson ?? DBNull.Value);
            command.Parameters.AddWithValue("@staging", (object?)stagingPath ?? DBNull.Value);
            command.Parameters.AddWithValue("@now", Format(_clock.GetUtcNow()));
            command.Parameters.AddWithValue("@id", id.Trim());
            command.ExecuteNonQuery();
        }
    }

    /// <summary>Records the enrichment job id a return is about to admit, before admission.</summary>
    public void SetReturnJobIntent(string id, string? jobId)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE review_items
                SET return_job_id = @jobId,
                    updated_utc = @now
                WHERE id = @id;
                """;
            command.Parameters.AddWithValue("@jobId", (object?)jobId ?? DBNull.Value);
            command.Parameters.AddWithValue("@now", Format(_clock.GetUtcNow()));
            command.Parameters.AddWithValue("@id", id.Trim());
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Atomically claims a pending row for Disregard by recording its plan:
    /// only a pending row with no return intent, no return plan, and no
    /// different disregard plan already recorded can be claimed. A competing
    /// Return claim (or a competing Disregard) therefore loses cleanly
    /// instead of producing a row with two half-applied actions.
    /// Returns false when the claim was not taken; nothing was written.
    /// </summary>
    public bool TrySetDisregardPlan(string id, string planJson)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(planJson)) return false;
        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE review_items
                SET disregard_plan_json = @plan,
                    updated_utc = @now
                WHERE id = @id
                  AND status = @pending
                  AND return_job_id IS NULL
                  AND return_plan_json IS NULL
                  AND (disregard_plan_json IS NULL OR disregard_plan_json = @plan);
                """;
            command.Parameters.AddWithValue("@plan", planJson);
            command.Parameters.AddWithValue("@now", Format(_clock.GetUtcNow()));
            command.Parameters.AddWithValue("@id", id.Trim());
            command.Parameters.AddWithValue("@pending", StatusPending);
            return command.ExecuteNonQuery() == 1;
        }
    }

    /// <summary>Persists the disregard plan before files move into the delete folder.</summary>
    public void SetDisregardPlan(string id, string? planJson)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE review_items
                SET disregard_plan_json = @plan,
                    updated_utc = @now
                WHERE id = @id;
                """;
            command.Parameters.AddWithValue("@plan", (object?)planJson ?? DBNull.Value);
            command.Parameters.AddWithValue("@now", Format(_clock.GetUtcNow()));
            command.Parameters.AddWithValue("@id", id.Trim());
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Completes routing interrupted by a crash. Only rows untouched for a few minutes
    /// are reconciled, so a live routing in flight is never raced: a routing row whose
    /// audio already reached the review folder becomes pending, one whose audio is still
    /// at the original path is moved there, and a pending row whose audio was staged for
    /// a return that never started is moved back.
    /// </summary>
    public int ReconcileRouting()
    {
        var now = _clock.GetUtcNow();
        var cutoff = now - RoutingStaleAfter;
        var changed = 0;

        foreach (var item in ListPending())
        {
            try
            {
                if (string.Equals(item.Status, StatusRouting, StringComparison.OrdinalIgnoreCase))
                {
                    // A routing row is stale once the flag itself is old, regardless of
                    // when a later upsert refreshed its updated timestamp.
                    if (item.CreatedAt > cutoff && item.UpdatedAt > cutoff)
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(item.MovePlanJson))
                    {
                        // Bundle routing: finish exactly the recorded move/copy list.
                        // Already-moved files read as done; anything still missing
                        // keeps the row in routing state instead of stranding sidecars.
                        // A plan whose destinations are claimed by another row is
                        // never executed; a plan that already completed before a
                        // crash (marker gone) settles via PlanCompleted.
                        var recordedPlan = ReviewRouting.DeserializeMovePlan(item.MovePlanJson);
                        if (recordedPlan != null && !HasExclusiveClaimForPlan(item.Id, recordedPlan))
                        {
                            _logger.LogWarning(
                                "Review routing reconciliation for {ReviewItemId} is blocked: its planned destinations are claimed by another row; leaving every file untouched.",
                                item.Id);
                        }
                        else if (recordedPlan != null
                                 && (ReviewRouting.ExecuteMovePlan(recordedPlan, _logger)
                                     || ReviewRouting.PlanCompleted(recordedPlan, _logger)))
                        {
                            ReviewRouting.ClearPublicationMarkers(recordedPlan, _logger);
                            if (MarkPending(item.Id))
                            {
                                changed++;
                            }
                        }
                        else if (recordedPlan == null
                                 && ReviewRouting.ExecuteMovePlan(item, _logger)
                                 && MarkPending(item.Id))
                        {
                            changed++;
                        }
                    }
                    else if (File.Exists(item.ReviewPath))
                    {
                        if (MarkPending(item.Id)) changed++;
                    }
                    else if (!string.IsNullOrWhiteSpace(item.OriginalPath) && File.Exists(item.OriginalPath))
                    {
                        var destination = ReviewFileOperations.MoveFile(item.OriginalPath, item.ReviewPath);
                        ReviewFileOperations.MoveTrackSidecars(item.OriginalPath, destination);
                        if (!string.Equals(destination, item.ReviewPath, StringComparison.OrdinalIgnoreCase))
                        {
                            UpdateReviewPath(item.Id, destination);
                        }

                        if (MarkPending(item.Id)) changed++;
                    }
                }
                else if (string.IsNullOrWhiteSpace(item.ReturnPlanJson)
                         && string.IsNullOrWhiteSpace(item.ReturnJobId)
                         && !string.IsNullOrWhiteSpace(item.StagingPath)
                         && item.UpdatedAt <= cutoff
                         && File.Exists(item.StagingPath)
                         && !File.Exists(item.ReviewPath))
                {
                    // Legacy staging rows without a durable Return plan keep the
                    // old rollback behaviour. Rows with a recorded Return plan
                    // are owned by Return recovery: before admission they resume
                    // or roll back through that plan, and after admission their
                    // files are never pulled out from under the job.
                    var destination = ReviewFileOperations.MoveFile(item.StagingPath, item.ReviewPath);
                    ReviewFileOperations.MoveTrackSidecars(item.StagingPath, destination);
                    if (!string.Equals(destination, item.ReviewPath, StringComparison.OrdinalIgnoreCase))
                    {
                        UpdateReviewPath(item.Id, destination);
                    }

                    SetStagingPath(item.Id, null);
                    changed++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Review routing reconciliation failed for {Path}", item.ReviewPath);
            }
        }

        return changed;
    }

    /// <summary>
    /// Imports audio already sitting in the review folder: files with a legacy
    /// <c>.review.txt</c> report import its Source/Candidate snapshot, files without one
    /// import their current tags as the queued snapshot with no candidate. The
    /// <c>delete</c> subfolder is never scanned. Idempotent: rows already known (any
    /// status) at a review path are left alone.
    /// </summary>
    public int ImportLegacy(string reviewRoot, Func<string, ReviewFileTags?>? readCurrentTags = null)
    {
        if (string.IsNullOrWhiteSpace(reviewRoot) || !Directory.Exists(reviewRoot))
        {
            return 0;
        }

        var rootFull = Path.GetFullPath(reviewRoot);
        var deleteRoot = Path.GetFullPath(Path.Join(rootFull, DeleteFolderName));
        var imported = 0;

        foreach (var file in Directory.EnumerateFiles(rootFull, "*", SearchOption.AllDirectories))
        {
            var fullPath = Path.GetFullPath(file);
            if (ReviewFileOperations.IsPathUnderRoot(fullPath, deleteRoot))
            {
                continue;
            }

            if (!AudioExtensions.Contains(Path.GetExtension(fullPath)))
            {
                continue;
            }

            if (HasAnyRowForReviewPath(fullPath))
            {
                continue;
            }

            var reportPath = Path.ChangeExtension(fullPath, ".review.txt");
            ReviewItem item;
            if (File.Exists(reportPath))
            {
                var parsed = ParseReviewReport(File.ReadAllText(reportPath));
                item = new ReviewItem
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Status = StatusPending,
                    CreatedAt = parsed.Timestamp ?? File.GetCreationTimeUtc(fullPath),
                    JobId = parsed.JobId,
                    Reason = parsed.Reason,
                    OriginalPath = parsed.OriginalPath,
                    ReviewPath = fullPath,
                    SourceTitle = parsed.Source.Title,
                    SourceArtist = parsed.Source.Artist,
                    SourceAlbum = parsed.Source.Album,
                    SourceIsrc = parsed.Source.Isrc,
                    SourceDurationSeconds = parsed.Source.DurationSeconds,
                    CandidateTitle = parsed.Candidate.Title,
                    CandidateArtist = parsed.Candidate.Artist,
                    CandidateAlbum = parsed.Candidate.Album,
                    CandidateIsrc = parsed.Candidate.Isrc,
                    CandidateDurationSeconds = parsed.Candidate.DurationSeconds,
                    LegacyReportPath = reportPath
                };
            }
            else
            {
                var tags = readCurrentTags?.Invoke(fullPath);
                item = new ReviewItem
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Status = StatusPending,
                    CreatedAt = File.GetCreationTimeUtc(fullPath),
                    Reason = "Flagged for review (no review report on file).",
                    OriginalPath = null,
                    ReviewPath = fullPath,
                    SourceTitle = tags?.Title,
                    SourceArtist = tags?.Artist,
                    SourceAlbum = tags?.Album,
                    SourceIsrc = tags?.Isrc,
                    SourceDurationSeconds = tags?.DurationSeconds
                };
            }

            UpsertFlaggedForImport(item);
            imported++;
        }

        return imported;
    }

    private void UpsertFlaggedForImport(ReviewItem item)
    {
        // Import rows are brand new by construction (HasAnyRowForReviewPath was false);
        // reuse the normal path so flagged-field computation lives in exactly one place.
        UpsertFlagged(item);
    }

    /// <summary>
    /// Destinations already reserved by other routing rows' recorded move
    /// plans, so a new flag cannot plan onto a destination another in-flight
    /// bundle is about to fill. Rows whose original path matches
    /// <paramref name="excludeOriginalPath"/> are skipped: a replayed flag for
    /// the same source must not reserve against itself.
    /// </summary>
    public IReadOnlyList<string> GetRoutingReservedDestinations(string? excludeOriginalPath)
    {
        var reserved = new List<string>();
        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT i.original_path, r.destination_path
                FROM review_move_reservations r
                JOIN review_items i ON i.id = r.item_id
                WHERE i.status IN (@pending, @routing);
                """;
            command.Parameters.AddWithValue("@pending", StatusPending);
            command.Parameters.AddWithValue("@routing", StatusRouting);
            using var reader = command.ExecuteReader();
            var rows = new List<(string? OriginalPath, string DestinationPath)>();
            while (reader.Read())
            {
                rows.Add((reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetString(1)));
            }

            string? excludeFull = null;
            try
            {
                excludeFull = string.IsNullOrWhiteSpace(excludeOriginalPath) ? null : Path.GetFullPath(excludeOriginalPath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                excludeFull = excludeOriginalPath;
            }

            foreach (var (originalPath, destinationPath) in rows)
            {
                if (excludeFull != null && !string.IsNullOrWhiteSpace(originalPath))
                {
                    try
                    {
                        if (string.Equals(Path.GetFullPath(originalPath), excludeFull, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                    }
                }

                reserved.Add(destinationPath);
            }
        }

        return reserved;
    }

    private bool HasAnyRowForReviewPath(string reviewPath)
    {
        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM review_items WHERE review_path = @path LIMIT 1;";
            command.Parameters.AddWithValue("@path", Path.GetFullPath(reviewPath));
            return command.ExecuteScalar() != null;
        }
    }

    /// <summary>Parses the legacy text report written by older builds.</summary>
    public static ParsedReviewReport ParseReviewReport(string text)
    {
        string? jobId = null;
        DateTimeOffset? timestamp = null;
        string? reason = null;
        string? originalPath = null;
        var section = "header";
        string? srcTitle = null, srcArtist = null, srcAlbum = null, srcIsrc = null;
        double? srcDuration = null;
        string? candTitle = null, candArtist = null, candAlbum = null, candIsrc = null;
        double? candDuration = null;

        foreach (var rawLine in (text ?? string.Empty).Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            if (line.Length == 0) continue;

            if (string.Equals(line, "Source", StringComparison.OrdinalIgnoreCase))
            {
                section = "source";
                continue;
            }

            if (string.Equals(line, "Shazam candidate", StringComparison.OrdinalIgnoreCase))
            {
                section = "candidate";
                continue;
            }

            var separator = line.IndexOf(':');
            if (separator < 0) continue;

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();

            if (section == "header")
            {
                switch (key)
                {
                    case "Job Id": jobId = EmptyToNull(value); break;
                    case "Timestamp":
                        timestamp = DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                            ? parsed
                            : null;
                        break;
                    case "Reason": reason = EmptyToNull(value); break;
                    case "Original path": originalPath = EmptyToNull(value); break;
                }
            }
            else if (section == "source")
            {
                switch (key)
                {
                    case "Title": srcTitle = EmptyToNull(value); break;
                    case "Artist": srcArtist = EmptyToNull(value); break;
                    case "Album": srcAlbum = EmptyToNull(value); break;
                    case "ISRC": srcIsrc = EmptyToNull(value); break;
                    case "Duration seconds": srcDuration = ParseDuration(value); break;
                }
            }
            else if (section == "candidate")
            {
                switch (key)
                {
                    case "Title": candTitle = EmptyToNull(value); break;
                    case "Artist": candArtist = EmptyToNull(value); break;
                    case "Album": candAlbum = EmptyToNull(value); break;
                    case "ISRC": candIsrc = EmptyToNull(value); break;
                    case "Duration seconds": candDuration = ParseDuration(value); break;
                }
            }
        }

        return new ParsedReviewReport(
            jobId,
            timestamp,
            reason,
            originalPath,
            new ReviewFileTags(srcTitle, srcArtist, srcAlbum, srcIsrc, srcDuration),
            new ReviewFileTags(candTitle, candArtist, candAlbum, candIsrc, candDuration));
    }

    private static string? EmptyToNull(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static double? ParseDuration(string value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout = 5000;";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void EnsureInitialized(SqliteConnection connection)
    {
        if (_initialized) return;

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA journal_mode = WAL;";
            command.ExecuteScalar();
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS review_items (
                    id TEXT NOT NULL PRIMARY KEY,
                    status TEXT NOT NULL,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL,
                    job_id TEXT,
                    run_intent TEXT,
                    reason TEXT,
                    original_path TEXT,
                    review_path TEXT NOT NULL,
                    destination_folder_id INTEGER,
                    profile_id TEXT,
                    profile_name TEXT,
                    manual_release_preference TEXT,
                    source_title TEXT,
                    source_artist TEXT,
                    source_album TEXT,
                    source_isrc TEXT,
                    source_duration_seconds REAL,
                    candidate_title TEXT,
                    candidate_artist TEXT,
                    candidate_album TEXT,
                    candidate_isrc TEXT,
                    candidate_duration_seconds REAL,
                    queued_deezer_track_id TEXT,
                    queued_preview_url TEXT,
                    flagged_fields_json TEXT NOT NULL,
                    legacy_report_path TEXT,
                    return_job_id TEXT,
                    staging_path TEXT,
                    disregard_path TEXT,
                    move_plan_json TEXT,
                    return_plan_json TEXT,
                    disregard_plan_json TEXT
                );
                CREATE TABLE IF NOT EXISTS review_move_reservations (
                    destination_path TEXT NOT NULL PRIMARY KEY,
                    item_id TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_review_items_status ON review_items(status, created_utc);
                CREATE INDEX IF NOT EXISTS ix_review_items_path ON review_items(review_path);
                CREATE INDEX IF NOT EXISTS ix_review_move_reservations_item ON review_move_reservations(item_id);
                """;
            command.ExecuteNonQuery();
        }

        // Databases created before queued-preview capture existed lack the two
        // columns; CREATE TABLE IF NOT EXISTS above does not add them.
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(review_items);";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
            {
                existingColumns.Add(reader.GetString(1));
            }
        }

        foreach (var column in new[] { "queued_deezer_track_id", "queued_preview_url", "move_plan_json", "return_plan_json", "disregard_plan_json" })
        {
            if (!existingColumns.Contains(column))
            {
                using var alter = connection.CreateCommand();
                alter.CommandText = $"ALTER TABLE review_items ADD COLUMN {column} TEXT;";
                alter.ExecuteNonQuery();
            }
        }

        MigrateMoveReservationPrimaryKey(connection);

        _initialized = true;
    }

    /// <summary>
    /// Older databases keyed claims by (destination_path, item_id), which let
    /// two rows own the same destination. Rebuild the table with uniqueness on
    /// destination_path alone; when historic rows conflict, the earliest row
    /// keeps the claim and the others are logged and left unresolved in their
    /// routing state (their files are never touched).
    /// </summary>
    private void MigrateMoveReservationPrimaryKey(SqliteConnection connection)
    {
        int CountPrimaryKeyColumns(SqliteTransaction? tx)
        {
            var columns = 0;
            using var pragma = connection.CreateCommand();
            pragma.Transaction = tx;
            pragma.CommandText = "PRAGMA table_info(review_move_reservations);";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetInt32(5) > 0)
                {
                    columns++;
                }
            }

            return columns;
        }

        if (CountPrimaryKeyColumns(null) <= 1)
        {
            return;
        }

        using var transaction = connection.BeginTransaction(System.Data.IsolationLevel.Serializable, deferred: false);
        if (CountPrimaryKeyColumns(transaction) <= 1)
        {
            // Another store instance migrated first.
            return;
        }
        using (var rename = connection.CreateCommand())
        {
            rename.Transaction = transaction;
            rename.CommandText = """
                ALTER TABLE review_move_reservations RENAME TO review_move_reservations_legacy;
                CREATE TABLE review_move_reservations (
                    destination_path TEXT NOT NULL PRIMARY KEY,
                    item_id TEXT NOT NULL
                );
                """;
            rename.ExecuteNonQuery();
        }

        var rows = new List<(string Destination, string ItemId)>();
        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                SELECT r.destination_path, r.item_id
                FROM review_move_reservations_legacy r
                LEFT JOIN review_items i ON i.id = r.item_id
                ORDER BY COALESCE(i.created_utc, ''), r.item_id;
                """;
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                rows.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loserIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (destination, itemId) in rows)
        {
            if (!claimed.Add(destination))
            {
                loserIds.Add(itemId);
                _logger.LogWarning(
                    "Review reservation migration: destination {DestinationPath} was claimed by multiple rows; item {ItemId} stays unresolved in its recorded state.",
                    destination,
                    itemId);
                continue;
            }

            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO review_move_reservations (destination_path, item_id)
                VALUES (@path, @id);
                """;
            insert.Parameters.AddWithValue("@path", destination);
            insert.Parameters.AddWithValue("@id", itemId);
            insert.ExecuteNonQuery();
        }

        using (var drop = connection.CreateCommand())
        {
            drop.Transaction = transaction;
            drop.CommandText = "DROP TABLE review_move_reservations_legacy;";
            drop.ExecuteNonQuery();
        }

        // Losing rows must never be executed against destinations another row
        // now owns: park them as unresolved (plan kept for inspection) so
        // reconciliation, Return, Disregard, and Save all leave them alone.
        foreach (var loserId in loserIds)
        {
            using var park = connection.CreateCommand();
            park.Transaction = transaction;
            park.CommandText = """
                UPDATE review_items
                SET status = @unresolved, updated_utc = @now
                WHERE id = @id AND status IN (@pending, @routing);
                """;
            park.Parameters.AddWithValue("@unresolved", StatusUnresolved);
            park.Parameters.AddWithValue("@now", Format(_clock.GetUtcNow()));
            park.Parameters.AddWithValue("@id", loserId);
            park.Parameters.AddWithValue("@pending", StatusPending);
            park.Parameters.AddWithValue("@routing", StatusRouting);
            park.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static string? QueryOpenIdForReviewPath(SqliteConnection connection, string reviewPath, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id FROM review_items
            WHERE review_path = @path AND status IN (@pending, @routing)
            ORDER BY created_utc DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("@path", reviewPath);
        command.Parameters.AddWithValue("@pending", StatusPending);
        command.Parameters.AddWithValue("@routing", StatusRouting);
        return command.ExecuteScalar() as string;
    }

    private static void InsertRow(SqliteConnection connection, ReviewItem item, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO review_items (
                id, status, created_utc, updated_utc, job_id, run_intent, reason,
                original_path, review_path, destination_folder_id, profile_id, profile_name,
                manual_release_preference, source_title, source_artist, source_album, source_isrc,
                source_duration_seconds, candidate_title, candidate_artist, candidate_album,
                candidate_isrc, candidate_duration_seconds, queued_deezer_track_id, queued_preview_url,
                flagged_fields_json, legacy_report_path,
                return_job_id, staging_path, disregard_path, move_plan_json,
                return_plan_json, disregard_plan_json)
            VALUES (
                @id, @status, @created, @updated, @jobId, @runIntent, @reason,
                @originalPath, @reviewPath, @destinationFolderId, @profileId, @profileName,
                @manualReleasePreference, @sourceTitle, @sourceArtist, @sourceAlbum, @sourceIsrc,
                @sourceDurationSeconds, @candidateTitle, @candidateArtist, @candidateAlbum,
                @candidateIsrc, @candidateDurationSeconds, @queuedDeezerTrackId, @queuedPreviewUrl,
                @flaggedFieldsJson, @legacyReportPath,
                @returnJobId, @stagingPath, @disregardPath, @movePlanJson,
                @returnPlanJson, @disregardPlanJson);
            """;
        BindItem(command, item);
        command.ExecuteNonQuery();
    }

    private static void UpdateRow(SqliteConnection connection, ReviewItem item, string existingId, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE review_items SET
                status = @status,
                updated_utc = @updated,
                job_id = COALESCE(@jobId, job_id),
                run_intent = COALESCE(@runIntent, run_intent),
                reason = @reason,
                original_path = COALESCE(@originalPath, original_path),
                destination_folder_id = COALESCE(@destinationFolderId, destination_folder_id),
                profile_id = COALESCE(@profileId, profile_id),
                profile_name = COALESCE(@profileName, profile_name),
                manual_release_preference = COALESCE(@manualReleasePreference, manual_release_preference),
                source_title = @sourceTitle,
                source_artist = @sourceArtist,
                source_album = @sourceAlbum,
                source_isrc = @sourceIsrc,
                source_duration_seconds = @sourceDurationSeconds,
                candidate_title = @candidateTitle,
                candidate_artist = @candidateArtist,
                candidate_album = @candidateAlbum,
                candidate_isrc = @candidateIsrc,
                candidate_duration_seconds = @candidateDurationSeconds,
                queued_deezer_track_id = COALESCE(@queuedDeezerTrackId, queued_deezer_track_id),
                queued_preview_url = COALESCE(@queuedPreviewUrl, queued_preview_url),
                flagged_fields_json = @flaggedFieldsJson,
                legacy_report_path = COALESCE(@legacyReportPath, legacy_report_path),
                move_plan_json = COALESCE(@movePlanJson, move_plan_json),
                return_plan_json = COALESCE(@returnPlanJson, return_plan_json),
                disregard_plan_json = COALESCE(@disregardPlanJson, disregard_plan_json)
            WHERE id = @id;
            """;
        item.Id = existingId;
        BindItem(command, item);
        command.ExecuteNonQuery();
    }

    private static void BindItem(SqliteCommand command, ReviewItem item)
    {
        command.Parameters.AddWithValue("@id", item.Id);
        command.Parameters.AddWithValue("@status", item.Status);
        command.Parameters.AddWithValue("@created", Format(item.CreatedAt));
        command.Parameters.AddWithValue("@updated", Format(item.UpdatedAt));
        command.Parameters.AddWithValue("@jobId", (object?)item.JobId ?? DBNull.Value);
        command.Parameters.AddWithValue("@runIntent", (object?)item.RunIntent ?? DBNull.Value);
        command.Parameters.AddWithValue("@reason", (object?)item.Reason ?? DBNull.Value);
        command.Parameters.AddWithValue("@originalPath", (object?)item.OriginalPath ?? DBNull.Value);
        command.Parameters.AddWithValue("@reviewPath", item.ReviewPath);
        command.Parameters.AddWithValue("@destinationFolderId", (object?)item.DestinationFolderId ?? DBNull.Value);
        command.Parameters.AddWithValue("@profileId", (object?)item.ProfileId ?? DBNull.Value);
        command.Parameters.AddWithValue("@profileName", (object?)item.ProfileName ?? DBNull.Value);
        command.Parameters.AddWithValue("@manualReleasePreference", (object?)item.ManualReleasePreference ?? DBNull.Value);
        command.Parameters.AddWithValue("@sourceTitle", (object?)item.SourceTitle ?? DBNull.Value);
        command.Parameters.AddWithValue("@sourceArtist", (object?)item.SourceArtist ?? DBNull.Value);
        command.Parameters.AddWithValue("@sourceAlbum", (object?)item.SourceAlbum ?? DBNull.Value);
        command.Parameters.AddWithValue("@sourceIsrc", (object?)item.SourceIsrc ?? DBNull.Value);
        command.Parameters.AddWithValue("@sourceDurationSeconds", (object?)item.SourceDurationSeconds ?? DBNull.Value);
        command.Parameters.AddWithValue("@candidateTitle", (object?)item.CandidateTitle ?? DBNull.Value);
        command.Parameters.AddWithValue("@candidateArtist", (object?)item.CandidateArtist ?? DBNull.Value);
        command.Parameters.AddWithValue("@candidateAlbum", (object?)item.CandidateAlbum ?? DBNull.Value);
        command.Parameters.AddWithValue("@candidateIsrc", (object?)item.CandidateIsrc ?? DBNull.Value);
        command.Parameters.AddWithValue("@candidateDurationSeconds", (object?)item.CandidateDurationSeconds ?? DBNull.Value);
        command.Parameters.AddWithValue("@queuedDeezerTrackId", (object?)item.QueuedDeezerTrackId ?? DBNull.Value);
        command.Parameters.AddWithValue("@queuedPreviewUrl", (object?)item.QueuedPreviewUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("@flaggedFieldsJson", item.FlaggedFieldsJson);
        command.Parameters.AddWithValue("@legacyReportPath", (object?)item.LegacyReportPath ?? DBNull.Value);
        command.Parameters.AddWithValue("@returnJobId", (object?)item.ReturnJobId ?? DBNull.Value);
        command.Parameters.AddWithValue("@stagingPath", (object?)item.StagingPath ?? DBNull.Value);
        command.Parameters.AddWithValue("@disregardPath", (object?)item.DisregardPath ?? DBNull.Value);
        command.Parameters.AddWithValue("@movePlanJson", (object?)item.MovePlanJson ?? DBNull.Value);
        command.Parameters.AddWithValue("@returnPlanJson", (object?)item.ReturnPlanJson ?? DBNull.Value);
        command.Parameters.AddWithValue("@disregardPlanJson", (object?)item.DisregardPlanJson ?? DBNull.Value);
    }

    private static ReviewItem? ReadById(SqliteConnection connection, string id, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT * FROM review_items WHERE id = @id LIMIT 1;";
        command.Parameters.AddWithValue("@id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadItem(reader) : null;
    }

    private static ReviewItem ReadItem(SqliteDataReader reader)
    {
        return new ReviewItem
        {
            Id = GetString(reader, "id") ?? string.Empty,
            Status = GetString(reader, "status") ?? StatusPending,
            CreatedAt = Parse(GetString(reader, "created_utc")),
            UpdatedAt = Parse(GetString(reader, "updated_utc")),
            JobId = GetString(reader, "job_id"),
            RunIntent = GetString(reader, "run_intent"),
            Reason = GetString(reader, "reason"),
            OriginalPath = GetString(reader, "original_path"),
            ReviewPath = GetString(reader, "review_path") ?? string.Empty,
            DestinationFolderId = GetInt64(reader, "destination_folder_id"),
            ProfileId = GetString(reader, "profile_id"),
            ProfileName = GetString(reader, "profile_name"),
            ManualReleasePreference = GetString(reader, "manual_release_preference"),
            SourceTitle = GetString(reader, "source_title"),
            SourceArtist = GetString(reader, "source_artist"),
            SourceAlbum = GetString(reader, "source_album"),
            SourceIsrc = GetString(reader, "source_isrc"),
            SourceDurationSeconds = GetDouble(reader, "source_duration_seconds"),
            CandidateTitle = GetString(reader, "candidate_title"),
            CandidateArtist = GetString(reader, "candidate_artist"),
            CandidateAlbum = GetString(reader, "candidate_album"),
            CandidateIsrc = GetString(reader, "candidate_isrc"),
            CandidateDurationSeconds = GetDouble(reader, "candidate_duration_seconds"),
            QueuedDeezerTrackId = GetString(reader, "queued_deezer_track_id"),
            QueuedPreviewUrl = GetString(reader, "queued_preview_url"),
            FlaggedFieldsJson = GetString(reader, "flagged_fields_json") ?? "[]",
            LegacyReportPath = GetString(reader, "legacy_report_path"),
            ReturnJobId = GetString(reader, "return_job_id"),
            StagingPath = GetString(reader, "staging_path"),
            DisregardPath = GetString(reader, "disregard_path"),
            MovePlanJson = GetString(reader, "move_plan_json"),
            ReturnPlanJson = GetString(reader, "return_plan_json"),
            DisregardPlanJson = GetString(reader, "disregard_plan_json")
        };
    }

    private static string? GetString(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static long? GetInt64(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
    }

    private static double? GetDouble(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);
    }

    private static string Format(DateTimeOffset value)
        => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;
}

/// <summary>
/// Collision-safe file moves shared by review routing, return-to-queue staging and the
/// disregard action. Moves only — this type never deletes a file, so disregarded audio
/// stays exactly where the user left it until they remove it themselves.
/// </summary>
public static class ReviewFileOperations
{
    public const string DeleteFolderName = "delete";

    public static bool IsPathUnderRoot(string path, string root)
    {
        var normalizedPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(normalizedPath, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsInDeleteFolder(string path, string reviewRoot)
    {
        var deleteRoot = Path.GetFullPath(Path.Join(reviewRoot, DeleteFolderName));
        return IsPathUnderRoot(path, deleteRoot);
    }

    public static string GetAvailablePath(string destinationPath)
    {
        if (!File.Exists(destinationPath))
        {
            return destinationPath;
        }

        var directory = Path.GetDirectoryName(destinationPath) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(destinationPath);
        var extension = Path.GetExtension(destinationPath);
        for (var i = 1; i < 1000; i++)
        {
            var candidate = Path.Join(directory, $"{name} ({i}){extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Join(directory, $"{name} ({Guid.NewGuid():N}){extension}");
    }

    /// <summary>Moves <paramref name="sourcePath"/> to <paramref name="preferredDestinationPath"/>, suffixing on collision. Returns the actual destination.</summary>
    public static string MoveFile(string sourcePath, string preferredDestinationPath)
    {
        var destination = GetAvailablePath(Path.GetFullPath(preferredDestinationPath));
        var directory = Path.GetDirectoryName(destination);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.Move(sourcePath, destination);
        return destination;
    }

    /// <summary>
    /// Moves a flagged file into <c>&lt;reviewRoot&gt;/delete</c>, preserving its path
    /// relative to the review root. The file is never deleted.
    /// </summary>
    public static string MoveToDisregardFolder(string reviewPath, string reviewRoot)
    {
        var sourceFull = Path.GetFullPath(reviewPath);
        var rootFull = Path.GetFullPath(reviewRoot);
        var deleteRoot = Path.GetFullPath(Path.Join(rootFull, DeleteFolderName));

        var relative = Path.GetRelativePath(rootFull, sourceFull);
        var destination = relative.StartsWith("..", StringComparison.Ordinal)
            ? Path.Join(deleteRoot, Path.GetFileName(sourceFull))
            : Path.GetFullPath(Path.Join(deleteRoot, relative));
        if (!IsPathUnderRoot(destination, deleteRoot))
        {
            destination = Path.Join(deleteRoot, Path.GetFileName(sourceFull));
        }

        return MoveFile(sourceFull, destination);
    }

    /// <summary>
    /// Extensions treated as owned by a single audio file when they share its stem
    /// (or its full file name) in the same directory: synced/plain lyrics, TTML,
    /// cue/log sheets, and same-stem images. Shared directory artwork such as
    /// <c>cover.jpg</c> never matches because its stem differs from the track's.
    /// </summary>
    private static readonly HashSet<string> TrackSidecarExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".lrc", ".ttml", ".txt", ".cue", ".log",
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif",
        ".srt", ".vtt", ".ass"
    };

    /// <summary>
    /// True when <paramref name="candidatePath"/> sits beside
    /// <paramref name="audioPath"/> and is unambiguously owned by that audio
    /// file. A full-filename sidecar (<c>song.flac.lrc</c>) always names its
    /// audio; a stem-only sidecar (<c>song.lrc</c>) is owned only when no
    /// other audio in the directory shares that stem (otherwise it stays put).
    /// Linked sidecars are never treated as owned.
    /// </summary>
    public static bool IsTrackSidecar(string candidatePath, string audioPath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(audioPath))
        {
            return false;
        }

        string candidateFull;
        string audioFull;
        try
        {
            candidateFull = Path.GetFullPath(candidatePath);
            audioFull = Path.GetFullPath(audioPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }

        var candidateDir = Path.GetDirectoryName(candidateFull) ?? string.Empty;
        var audioDir = Path.GetDirectoryName(audioFull) ?? string.Empty;
        if (!string.Equals(candidateDir, audioDir, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var extension = Path.GetExtension(candidateFull);
        if (ReviewStore.AudioExtensions.Contains(extension) || !TrackSidecarExtensions.Contains(extension))
        {
            return false;
        }

        try
        {
            if ((File.GetAttributes(candidateFull) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }

        var candidateName = Path.GetFileName(candidateFull);
        var audioName = Path.GetFileName(audioFull);
        if (candidateName.StartsWith(audioName + ".", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var audioStem = Path.GetFileNameWithoutExtension(audioFull);
        if (!string.Equals(
                Path.GetFileNameWithoutExtension(candidateFull),
                audioStem,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Stem-only sidecar: ambiguous when another audio file shares the stem.
        try
        {
            if (Directory.Exists(audioDir))
            {
                foreach (var file in Directory.EnumerateFiles(audioDir))
                {
                    if (!ReviewStore.AudioExtensions.Contains(Path.GetExtension(file)))
                    {
                        continue;
                    }

                    var otherFull = Path.GetFullPath(file);
                    if (string.Equals(otherFull, audioFull, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (string.Equals(
                            Path.GetFileNameWithoutExtension(otherFull),
                            audioStem,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }

        return true;
    }

    /// <summary>Existing sidecar files owned by the audio file at <paramref name="audioPath"/>, ordered by name.</summary>
    public static IReadOnlyList<string> EnumerateTrackSidecars(string audioPath)
    {
        if (string.IsNullOrWhiteSpace(audioPath))
        {
            return [];
        }

        string? directory;
        try
        {
            directory = Path.GetDirectoryName(Path.GetFullPath(audioPath));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return [];
        }

        try
        {
            return Directory.EnumerateFiles(directory)
                .Where(path => IsTrackSidecar(path, audioPath))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    /// <summary>
    /// The part of a sidecar's file name that follows the audio identity:
    /// <c>suffixed</c> rewriting is handled by callers via
    /// <c>destStem + remainder</c> (e.g. <c>song (1).lrc</c>).
    /// </summary>
    public static string GetSidecarRemainder(string sidecarPath, string audioFileName)
    {
        var name = Path.GetFileName(sidecarPath);
        if (!string.IsNullOrWhiteSpace(audioFileName)
            && name.StartsWith(audioFileName + ".", StringComparison.OrdinalIgnoreCase))
        {
            return name[audioFileName.Length..];
        }

        return Path.GetExtension(name);
    }

    /// <summary>
    /// Moves every sidecar owned by <paramref name="sourceAudioPath"/> next to
    /// <paramref name="destinationAudioPath"/>, following its final stem so the
    /// pair stays matched even when the audio needed a collision suffix. The
    /// source audio file itself does not need to still exist at its old path.
    /// Returns the actual sidecar destinations.
    /// </summary>
    public static IReadOnlyList<string> MoveTrackSidecars(string sourceAudioPath, string destinationAudioPath)
    {
        var moved = new List<string>();
        var destinationDir = Path.GetDirectoryName(Path.GetFullPath(destinationAudioPath)) ?? string.Empty;
        var destinationStem = Path.GetFileNameWithoutExtension(destinationAudioPath);
        var sourceAudioName = Path.GetFileName(sourceAudioPath);

        foreach (var sidecar in EnumerateTrackSidecars(sourceAudioPath))
        {
            var remainder = GetSidecarRemainder(sidecar, sourceAudioName);
            var destination = Path.Join(destinationDir, destinationStem + remainder);
            moved.Add(MoveFile(sidecar, destination));
        }

        return moved;
    }
}
