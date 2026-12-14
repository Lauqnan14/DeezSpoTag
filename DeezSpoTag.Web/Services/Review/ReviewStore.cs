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

            var existingId = QueryOpenIdForReviewPath(connection, item.ReviewPath);
            if (!string.IsNullOrWhiteSpace(existingId))
            {
                // A replayed status may carry a thinner snapshot than the first flag
                // (e.g. no source/candidate fields). Merge from the open row so a
                // replay can never erase the queued snapshot, destination, or profile
                // captured originally, and keep the original row's status/creation.
                var existing = ReadById(connection, existingId);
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
                    item.FlaggedFieldsJson = JsonSerializer.Serialize(ComputeFlaggedFields(item));
                    item.UpdatedAt = now;
                }

                UpdateRow(connection, item, existingId);
                return ReadById(connection, existingId) ?? item;
            }

            if (string.IsNullOrWhiteSpace(item.Id))
            {
                item.Id = Guid.NewGuid().ToString("N");
            }

            InsertRow(connection, item);
            return item;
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
            using var command = connection.CreateCommand();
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
    }

    public void MarkDisregarded(string id, string? disregardPath)
    {
        if (string.IsNullOrWhiteSpace(id)) return;

        lock (_gate)
        {
            using var connection = OpenConnection();
            EnsureInitialized(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE review_items
                SET status = @disregarded,
                    disregard_path = @path,
                    updated_utc = @now
                WHERE id = @id;
                """;
            command.Parameters.AddWithValue("@disregarded", StatusDisregarded);
            command.Parameters.AddWithValue("@path", (object?)disregardPath ?? DBNull.Value);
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

                    if (File.Exists(item.ReviewPath))
                    {
                        if (MarkPending(item.Id)) changed++;
                    }
                    else if (!string.IsNullOrWhiteSpace(item.OriginalPath) && File.Exists(item.OriginalPath))
                    {
                        var destination = ReviewFileOperations.MoveFile(item.OriginalPath, item.ReviewPath);
                        if (!string.Equals(destination, item.ReviewPath, StringComparison.OrdinalIgnoreCase))
                        {
                            UpdateReviewPath(item.Id, destination);
                        }

                        if (MarkPending(item.Id)) changed++;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(item.StagingPath)
                         && item.UpdatedAt <= cutoff
                         && File.Exists(item.StagingPath)
                         && !File.Exists(item.ReviewPath))
                {
                    var destination = ReviewFileOperations.MoveFile(item.StagingPath, item.ReviewPath);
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
                    disregard_path TEXT
                );
                CREATE INDEX IF NOT EXISTS ix_review_items_status ON review_items(status, created_utc);
                CREATE INDEX IF NOT EXISTS ix_review_items_path ON review_items(review_path);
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

        foreach (var column in new[] { "queued_deezer_track_id", "queued_preview_url" })
        {
            if (!existingColumns.Contains(column))
            {
                using var alter = connection.CreateCommand();
                alter.CommandText = $"ALTER TABLE review_items ADD COLUMN {column} TEXT;";
                alter.ExecuteNonQuery();
            }
        }

        _initialized = true;
    }

    private static string? QueryOpenIdForReviewPath(SqliteConnection connection, string reviewPath)
    {
        using var command = connection.CreateCommand();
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

    private static void InsertRow(SqliteConnection connection, ReviewItem item)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO review_items (
                id, status, created_utc, updated_utc, job_id, run_intent, reason,
                original_path, review_path, destination_folder_id, profile_id, profile_name,
                manual_release_preference, source_title, source_artist, source_album, source_isrc,
                source_duration_seconds, candidate_title, candidate_artist, candidate_album,
                candidate_isrc, candidate_duration_seconds, queued_deezer_track_id, queued_preview_url,
                flagged_fields_json, legacy_report_path,
                return_job_id, staging_path, disregard_path)
            VALUES (
                @id, @status, @created, @updated, @jobId, @runIntent, @reason,
                @originalPath, @reviewPath, @destinationFolderId, @profileId, @profileName,
                @manualReleasePreference, @sourceTitle, @sourceArtist, @sourceAlbum, @sourceIsrc,
                @sourceDurationSeconds, @candidateTitle, @candidateArtist, @candidateAlbum,
                @candidateIsrc, @candidateDurationSeconds, @queuedDeezerTrackId, @queuedPreviewUrl,
                @flaggedFieldsJson, @legacyReportPath,
                @returnJobId, @stagingPath, @disregardPath);
            """;
        BindItem(command, item);
        command.ExecuteNonQuery();
    }

    private static void UpdateRow(SqliteConnection connection, ReviewItem item, string existingId)
    {
        using var command = connection.CreateCommand();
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
                legacy_report_path = COALESCE(@legacyReportPath, legacy_report_path)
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
    }

    private static ReviewItem? ReadById(SqliteConnection connection, string id)
    {
        using var command = connection.CreateCommand();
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
            DisregardPath = GetString(reader, "disregard_path")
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
}
