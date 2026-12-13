using System.Globalization;
using System.Text.Json;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Utils;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;

namespace DeezSpoTag.Services.Genre;

public sealed class PersonalGenreStore
{
    private PersonalGenreSettings? _lastGoodSettings;

    /// <summary>
    /// Reads a recorded file snapshot for one AutoTag stage.
    /// </summary>
    public async Task<GenreSemanticSnapshot?> GetSnapshotAsync(
        string jobId, string filePath, GenreSnapshotStage stage,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand(
            "SELECT snapshot_json, read_at_utc FROM personal_genre_snapshot WHERE job_id = @job AND file_path = @path AND stage = @stage;",
            connection);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("path", filePath);
        command.Parameters.AddWithValue("stage", StageName(stage));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var observations = JsonSerializer.Deserialize<List<GenreTagObservation>>(reader.GetString(0)) ?? [];
        var readAt = ParseDateTimeOffset(reader.GetString(1)) ?? DateTimeOffset.MinValue;
        return new GenreSemanticSnapshot(observations, readAt);
    }

    public async Task SaveSnapshotAsync(
        string jobId, string filePath, GenreSnapshotStage stage, GenreSemanticSnapshot snapshot,
        long? trackId, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand("""
INSERT INTO personal_genre_snapshot (job_id, file_path, stage, snapshot_json, track_id, read_at_utc)
VALUES (@job, @path, @stage, @snapshot, @track, @readAt)
ON CONFLICT(job_id, file_path, stage) DO UPDATE SET
    snapshot_json = excluded.snapshot_json,
    track_id = excluded.track_id,
    read_at_utc = excluded.read_at_utc
WHERE personal_genre_snapshot.read_at_utc <= excluded.read_at_utc;
""", connection);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("path", filePath);
        command.Parameters.AddWithValue("stage", StageName(stage));
        command.Parameters.AddWithValue("snapshot", JsonSerializer.Serialize(snapshot.Observations));
        command.Parameters.AddWithValue("track", (object?)trackId ?? DBNull.Value);
        command.Parameters.AddWithValue("readAt", snapshot.ReadAtUtc.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static bool HasSnapshot(GenreSemanticSnapshot? snapshot, out string? error)
    {
        error = null;
        if (snapshot is not null)
        {
            return true;
        }

        error = "Genre Intelligence has no recorded file snapshot; existing metadata was preserved.";
        return false;
    }

    private static string StageName(GenreSnapshotStage stage)
        => stage.ToString().ToLowerInvariant();

    /// <summary>
    /// Reads back the resolution written by an AutoTag run.
    ///
    /// The AutoTag row holds only the resolution. The full record — including
    /// both file snapshots — is written to <c>personal_genre_track</c> by
    /// <see cref="SaveTrackResultAsync"/> whenever the track is identified, so
    /// this is the fallback for a run that tagged a file before the library
    /// knew which track it belonged to.
    /// </summary>
    public async Task<PersonalGenreTrackResult?> GetLatestAutoTagResultAsync(
        long trackId, string filePath, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand("""
SELECT job_id, resolution_json, resolved_at_utc FROM personal_genre_autotag
WHERE file_path = @path AND write_status LIKE 'written:%' AND resolution_json IS NOT NULL
ORDER BY resolved_at_utc DESC LIMIT 1;
""", connection);
        command.Parameters.AddWithValue("path", filePath);
        string jobId;
        PersonalGenreResolution resolution;
        DateTimeOffset resolvedAt;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            jobId = reader.GetString(0);
            var deserialized = JsonSerializer.Deserialize<PersonalGenreResolution>(reader.GetString(1));
            if (deserialized is null)
            {
                return null;
            }

            resolution = deserialized;
            resolvedAt = ParseDateTimeOffset(reader.GetString(2)) ?? DateTimeOffset.MinValue;
        }

        return new PersonalGenreTrackResult(
            trackId,
            resolution,
            resolvedAt,
            // Both snapshots are keyed by job, so they are read back from the
            // table the run wrote. The post-AutoTag snapshot is deliberately not
            // derived from resolution.Observations: that list also holds the
            // values carried forward from the pre-AutoTag snapshot, so it is the
            // resolver's input rather than the file's state.
            await GetSnapshotAsync(jobId, filePath, GenreSnapshotStage.PreAutoTag, cancellationToken),
            await GetSnapshotAsync(jobId, filePath, GenreSnapshotStage.PostAutoTag, cancellationToken));
    }

    public async Task SaveAutoTagResultAsync(
        string jobId, string filePath, long? trackId, PersonalGenreResolution resolution, string writeStatus,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        // An upsert, not an update: snapshots live in their own table now, so
        // nothing else creates this row. Writing the result must not silently
        // do nothing just because the lifecycle row is absent.
        await using var command = new SqliteCommand("""
INSERT INTO personal_genre_autotag
    (job_id, file_path, evidence_json, track_id, resolution_json, write_status, resolved_at_utc)
VALUES
    (@job, @path, '[]', @track, @result, @status, @utc)
ON CONFLICT(job_id, file_path) DO UPDATE SET
    track_id = excluded.track_id,
    resolution_json = excluded.resolution_json,
    write_status = excluded.write_status,
    resolved_at_utc = excluded.resolved_at_utc;
""", connection);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("path", filePath);
        command.Parameters.AddWithValue("track", (object?)trackId ?? DBNull.Value);
        command.Parameters.AddWithValue("result", JsonSerializer.Serialize(resolution));
        command.Parameters.AddWithValue("status", writeStatus);
        command.Parameters.AddWithValue("utc", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RememberAutoTagTrackIdAsync(string jobId, string filePath, long? trackId, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand("UPDATE personal_genre_autotag SET track_id = @track WHERE job_id = @job AND file_path = @path;", connection);
        command.Parameters.AddWithValue("track", (object?)trackId ?? DBNull.Value);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("path", filePath);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long?> GetAutoTagTrackIdAsync(string jobId, string filePath, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand("SELECT track_id FROM personal_genre_autotag WHERE job_id = @job AND file_path = @path;", connection);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("path", filePath);
        var id = await command.ExecuteScalarAsync(cancellationToken);
        return id is null or DBNull ? null : Convert.ToInt64(id);
    }

    /// <summary>
    /// Carries the pre-AutoTag snapshot across a file move.
    ///
    /// AutoTag may materialise a file to its template path mid-run. The snapshot
    /// was taken against the original path, so it has to travel with the file or
    /// a resumed run would lose the user's original personal tags.
    /// </summary>
    public async Task CopyAutoTagCheckpointAsync(string jobId, string originalPath, string movedPath, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (var command = new SqliteCommand("""
INSERT INTO personal_genre_snapshot (job_id, file_path, stage, snapshot_json, track_id, read_at_utc)
SELECT job_id, @moved, stage, snapshot_json, track_id, read_at_utc FROM personal_genre_snapshot
WHERE job_id = @job AND file_path = @original
ON CONFLICT(job_id, file_path, stage) DO UPDATE SET
    snapshot_json = excluded.snapshot_json,
    track_id = excluded.track_id,
    read_at_utc = excluded.read_at_utc;
""", connection, transaction))
            {
                command.Parameters.AddWithValue("job", jobId);
                command.Parameters.AddWithValue("original", originalPath);
                command.Parameters.AddWithValue("moved", movedPath);
                if (await command.ExecuteNonQueryAsync(cancellationToken) < 1)
                {
                    throw new InvalidOperationException("Genre Intelligence pre-AutoTag snapshot is missing.");
                }
            }

            await using (var command = new SqliteCommand("""
UPDATE personal_genre_autotag SET file_path = @moved
WHERE job_id = @job AND file_path = @original;
""", connection, transaction))
            {
                command.Parameters.AddWithValue("job", jobId);
                command.Parameters.AddWithValue("original", originalPath);
                command.Parameters.AddWithValue("moved", movedPath);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// Records that a file's snapshot could not be taken or used.
    ///
    /// Upserted, because the snapshot table and the run-lifecycle row are
    /// written independently and the failure may be the first thing that touches
    /// this file for the job.
    /// </summary>
    public Task MarkAutoTagSnapshotErrorAsync(string jobId, string filePath, CancellationToken cancellationToken = default)
        => MarkAutoTagSnapshotFailureAsync(jobId, filePath, "snapshot_error", cancellationToken);

    /// <summary>
    /// Records why a file's snapshot could not be taken or used, keeping the
    /// reason distinguishable after a restart. Transient database contention
    /// must never be recorded here as a blocking verdict: a lock is not a
    /// property of the file. The one exception is the explicitly retryable
    /// contention record (<c>snapshot_retryable_contention</c>), which is not a
    /// block: it durably proves the gated capture attempt made no writes, so a
    /// resumed run may safely capture the file's original tags.
    /// </summary>
    public async Task MarkAutoTagSnapshotFailureAsync(
        string jobId, string filePath, string writeStatus, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand("""
INSERT INTO personal_genre_autotag (job_id, file_path, evidence_json, write_status)
VALUES (@job, @path, '[]', @status)
ON CONFLICT(job_id, file_path) DO UPDATE SET write_status = @status
WHERE (@incomingBlocking = 1
       AND (personal_genre_autotag.write_status = 'snapshot_retryable_contention'
            OR personal_genre_autotag.write_status = @status))
   OR (@incomingBlocking = 0
       AND personal_genre_autotag.write_status = @status);
""", connection);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("path", filePath);
        command.Parameters.AddWithValue("status", writeStatus);
        // Compare-and-set by marker class: a delayed retryable-contention write
        // (e.g. an abandoned checkpoint attempt landing after a newer terminal
        // record) must never overwrite newer evidence, and a blocking verdict
        // may only replace the retryable record or itself — never a recorded
        // resolution/write outcome.
        command.Parameters.AddWithValue("incomingBlocking",
            string.Equals(writeStatus, "snapshot_retryable_contention", StringComparison.Ordinal) ? 0 : 1);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Whether a file is safe to classify.
    ///
    /// Validity is the presence of the pre-AutoTag snapshot, because that is the
    /// record of the file's own values. Checking the run-lifecycle row instead
    /// would report every first-run file as unusable, since the row is only
    /// written once a resolution exists.
    /// </summary>
    public async Task<bool> IsAutoTagSnapshotValidAsync(string jobId, string filePath, CancellationToken cancellationToken = default)
    {
        return await GetSnapshotAsync(jobId, filePath, GenreSnapshotStage.PreAutoTag, cancellationToken) is not null;
    }

    /// <summary>
    /// Whether this file was already marked unusable for the job.
    ///
    /// The marker is what makes a failure sticky. Without it, a retry would
    /// re-read a possibly half-written file and start trusting it again.
    /// </summary>
    public async Task<bool> HasSnapshotErrorMarkerAsync(string jobId, string filePath, CancellationToken cancellationToken = default)
        => await GetAutoTagSnapshotMarkerAsync(jobId, filePath, cancellationToken) is not null;

    /// <summary>
    /// The recorded snapshot-failure marker for a file, or null when the file
    /// has no such marker. The marker value keeps the failure kind
    /// distinguishable (legacy generic, unreadable source, recorded post-write
    /// state) instead of collapsing every cause into one verdict.
    /// </summary>
    public async Task<string?> GetAutoTagSnapshotMarkerAsync(string jobId, string filePath, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand(
            "SELECT write_status FROM personal_genre_autotag WHERE job_id = @job AND file_path = @path;",
            connection);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("path", filePath);
        var status = await command.ExecuteScalarAsync(cancellationToken) as string;
        return status is not null && IsSnapshotMarkerStatus(status) ? status : null;
    }

    private static bool IsSnapshotMarkerStatus(string status)
        => status is "snapshot_error" or "snapshot_unreadable" or "snapshot_post_write_unsafe" or "snapshot_retryable_contention";

    /// <summary>
    /// Whether recorded lifecycle state proves provider/Genre Intelligence
    /// writes already happened to this file in this job: a post-AutoTag
    /// snapshot of the file as a provider left it, or a resolution row that
    /// only exists once the terminal stage ran. This is per-file evidence;
    /// a run-wide resume cursor says nothing about an individual file.
    /// </summary>
    public async Task<bool> HasAutoTagPostWriteEvidenceAsync(string jobId, string filePath, CancellationToken cancellationToken = default)
    {
        if (await GetSnapshotAsync(jobId, filePath, GenreSnapshotStage.PostAutoTag, cancellationToken) is not null)
        {
            return true;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand(
            "SELECT write_status FROM personal_genre_autotag WHERE job_id = @job AND file_path = @path;",
            connection);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("path", filePath);
        var status = await command.ExecuteScalarAsync(cancellationToken) as string;
        return status is "resolved" or "write_failed"
            || status?.StartsWith("written:", StringComparison.Ordinal) == true;
    }
    private readonly string? _connectionString;
    private readonly SemaphoreSlim _schemaGate = new(1, 1);

    // Stored JSON may have been written by an older build with different casing.
    // Reading it case-insensitively keeps those preferences readable instead of
    // silently resetting them to defaults on the next save.
    private static readonly JsonSerializerOptions StoredJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// One connection and transaction shared by every write of a configuration
    /// import. Without it a failure halfway through left settings and taxa saved
    /// but decisions and preferences missing.
    /// </summary>
    public sealed class WriteScope : IAsyncDisposable
    {
        internal WriteScope(SqliteConnection connection, SqliteTransaction transaction)
        {
            Connection = connection;
            Transaction = transaction;
        }

        internal SqliteConnection Connection { get; }
        internal SqliteTransaction Transaction { get; }

        /// <summary>Called by the owner after a successful commit, so a scoped
        /// write can publish its last-good view only when it is durable.</summary>
        internal Action? OnCommitted { get; set; }

        public async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            await Transaction.CommitAsync(cancellationToken);
            OnCommitted?.Invoke();
        }

        public Task RollbackAsync(CancellationToken cancellationToken = default)
            => Transaction.RollbackAsync(cancellationToken);

        public ValueTask DisposeAsync()
            => DisposeCoreAsync();

        private async ValueTask DisposeCoreAsync()
        {
            await Transaction.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    /// <summary>Starts an atomic write scope for a configuration import.</summary>
    public async Task<WriteScope> BeginWriteScopeAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        var connection = await OpenAsync(cancellationToken);
        var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        return new WriteScope(connection, transaction);
    }
    private volatile bool _schemaReady;

    public PersonalGenreStore(IConfiguration configuration)
    {
        var rawConnection = Environment.GetEnvironmentVariable("LIBRARY_DB")
            ?? configuration.GetConnectionString("Library");
        _connectionString = SqliteConnectionStringResolver.Resolve(rawConnection, "deezspotag.db");
    }

    public Task<PersonalGenreSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
        => GetSettingsAsync(cancellationToken, null);

    /// <summary>
    /// Reads settings and their revision in one query, so a concurrent save cannot
    /// pair old contents with a newer token (or the other way round).
    /// </summary>
    public async Task<(PersonalGenreSettings Settings, string? Revision)> GetSettingsWithRevisionAsync(
        CancellationToken cancellationToken = default,
        WriteScope? scope = null)
    {
        var (settings, revision) = await ReadSettingsAsync(cancellationToken, scope);
        return (settings, revision);
    }

    /// <summary>
    /// Checks the graph that the transaction is about to publish. Reads and the
    /// resulting catalog share the scope, so an uncommitted cycle is rejected
    /// before it can make every later read fail.
    /// </summary>
    public async Task EnsureEffectiveGraphIsSafeAsync(
        WriteScope scope,
        IReadOnlyList<PersonalGenreTermEdit>? edits,
        CancellationToken cancellationToken = default)
    {
        var custom = await GetCustomTaxaAsync(cancellationToken, scope);
        try
        {
            _ = new PersonalGenreCatalog(custom, edits);
        }
        catch (InvalidOperationException ex)
        {
            throw new ArgumentException(ex.Message, nameof(edits));
        }
    }

    /// <summary>
    /// The timestamp of the settings row, used as a revision token by the API so a
    /// stale tab cannot overwrite edits made elsewhere.
    /// </summary>
    public async Task<string?> GetSettingsRevisionAsync(
        CancellationToken cancellationToken = default,
        WriteScope? scope = null)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        await using var command = new SqliteCommand(
            "SELECT updated_at_utc FROM personal_genre_settings WHERE id = 1;",
            connection,
            scope?.Transaction);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null || value == DBNull.Value ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    public async Task<PersonalGenreSettings> GetSettingsAsync(CancellationToken cancellationToken, WriteScope? scope)
    {
        var (settings, _) = await ReadSettingsAsync(cancellationToken, scope);
        return settings;
    }

    private async Task<(PersonalGenreSettings Settings, string? Revision)> ReadSettingsAsync(
        CancellationToken cancellationToken,
        WriteScope? scope)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        const string sql = """
SELECT enabled, max_genres, preserve_unmapped_tags, include_parent_genres,
       normalize_genre_tags, genre_tag_alias_rules_json, genre_tag_block_list_json,
       vocabulary_edits_json, controlled_vocabulary_json, updated_at_utc,
       composite_separators_json
FROM personal_genre_settings
WHERE id = 1;
""";
        await using var command = new SqliteCommand(sql, connection, scope?.Transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return (new PersonalGenreSettings(), null);
        }

        var revision = reader.IsDBNull(9) ? null : reader.GetString(9);
        var aliasJson = reader.GetString(5);
        var blockJson = reader.IsDBNull(6) ? null : reader.GetString(6);
        var editsJson = reader.IsDBNull(7) ? null : reader.GetString(7);
        var vocabularyJson = reader.IsDBNull(8) ? null : reader.GetString(8);
        var separatorsJson = reader.IsDBNull(10) ? null : reader.GetString(10);

        var issues = new List<string>();
        var aliasesReadable = IsValidStoredJson(aliasJson, "alias rules");
        var blockReadable = blockJson is null || IsValidStoredJson(blockJson, "block list");
        var editsReadable = IsValidStoredJson(editsJson, "vocabulary edits");
        var vocabularyReadable = IsValidStoredJson(vocabularyJson, "controlled vocabulary");
        var separatorsReadable = separatorsJson is null || IsValidStoredJson(separatorsJson, "composite separators");
        if (!aliasesReadable) issues.Add("alias rules");
        if (!blockReadable) issues.Add("block list");
        if (!editsReadable) issues.Add("vocabulary edits");
        if (!vocabularyReadable) issues.Add("controlled vocabulary");
        if (!separatorsReadable) issues.Add("composite separators");

        var edits = editsReadable ? ParseVocabularyEdits(editsJson) : null;
        // Recover column by column. A stale cached document must not override
        // readable values another host has since written (for example a block
        // list); only unreadable columns fall back to the last good value.
        if (issues.Count > 0 && _lastGoodSettings is not null)
        {
            var fallback = _lastGoodSettings;
            var recovered = new PersonalGenreSettings(
                reader.GetInt32(0) != 0,
                Math.Clamp(reader.GetInt32(1), 1, 10),
                reader.GetInt32(2) != 0,
                reader.GetInt32(3) != 0,
                reader.GetInt32(4) != 0,
                aliasesReadable ? ParseAliasRules(aliasJson) : fallback.GenreTagAliasRules,
                !blockReadable ? fallback.GenreTagBlockList
                    : blockJson is null ? null : ParseStringList(blockJson),
                TermEdits: editsReadable ? edits?.TermEdits : fallback.TermEdits,
                SpellingConventions: editsReadable ? edits?.SpellingConventions : fallback.SpellingConventions,
                ControlledVocabulary: vocabularyReadable
                    ? ParseControlledVocabulary(vocabularyJson)
                    : fallback.ControlledVocabulary,
                AdvancedCompositeNormalization: editsReadable
                    ? edits?.AdvancedCompositeNormalization ?? false
                    : fallback.AdvancedCompositeNormalization,
                SplitRules: editsReadable ? edits?.SplitRules : fallback.SplitRules,
                Consolidations: editsReadable ? edits?.Consolidations : fallback.Consolidations,
                CompositeSeparators: separatorsReadable
                    ? separatorsJson is null ? null : ParseStringList(separatorsJson)
                    : fallback.CompositeSeparators)
            {
                DataIssues = issues,
                DataIssuesRecoveredFromLastGood = true
            };
            return (recovered, revision);
        }

        // On a cold start there is no last-good document. Null means "never
        // configured", which gets the shipped defaults. Returning an empty list
        // here would present unreadable data as an intentional unblock-all.
        var loaded = new PersonalGenreSettings(
            reader.GetInt32(0) != 0,
            Math.Clamp(reader.GetInt32(1), 1, 10),
            reader.GetInt32(2) != 0,
            reader.GetInt32(3) != 0,
            reader.GetInt32(4) != 0,
            aliasesReadable ? ParseAliasRules(aliasJson) : null,
            // An absent or unreadable column means the user never configured a
            // block list, which is different from an explicitly empty one.
            !blockReadable ? null : blockJson is null ? null : ParseStringList(blockJson),
            TermEdits: edits?.TermEdits,
            SpellingConventions: edits?.SpellingConventions,
            ControlledVocabulary: vocabularyReadable ? ParseControlledVocabulary(vocabularyJson) : null,
            AdvancedCompositeNormalization: edits?.AdvancedCompositeNormalization ?? false,
            SplitRules: edits?.SplitRules,
            Consolidations: edits?.Consolidations,
            CompositeSeparators: separatorsReadable && separatorsJson is not null
                ? ParseStringList(separatorsJson)
                : null)
        {
            DataIssues = issues
        };
        // A read inside a caller's transaction must not publish values that the
        // owner may still roll back.
        if (issues.Count == 0 && scope is null)
        {
            _lastGoodSettings = loaded;
        }
        return (loaded, revision);
    }

    private static bool IsValidStoredJson(string? json, string column)
    {
        if (json is null)
        {
            return true;
        }
        try
        {
            // Deserialize with the same shapes the loader will use, then check the
            // fields that matter. Syntax alone accepts documents such as {} for a
            // list, whose parse silently becomes an empty preference.
            switch (column)
            {
                case "block list":
                    var blocks = JsonSerializer.Deserialize<List<string>>(json, StoredJsonOptions);
                    return blocks is not null && blocks.All(item => item is not null);
                case "alias rules":
                    var rules = JsonSerializer.Deserialize<List<PersonalGenreAliasRule>>(json, StoredJsonOptions);
                    return rules is not null && rules.All(rule =>
                        rule is not null
                        && !string.IsNullOrWhiteSpace(rule.Alias)
                        && !string.IsNullOrWhiteSpace(rule.Canonical));
                case "vocabulary edits":
                    var edits = JsonSerializer.Deserialize<VocabularyEditsDocument>(json, StoredJsonOptions);
                    return edits is not null
                        && (edits.TermEdits ?? []).All(item => item is not null && !string.IsNullOrWhiteSpace(item.TaxonId))
                        && (edits.SpellingConventions ?? []).All(item =>
                            item is not null
                            && !string.IsNullOrWhiteSpace(item.Key)
                            && !string.IsNullOrWhiteSpace(item.Spelling))
                        && (edits.SplitRules ?? []).All(item =>
                            item is not null
                            && !string.IsNullOrWhiteSpace(item.SourceValue)
                            && item.Parts is not null
                            && item.Parts.All(part => part is not null))
                        && (edits.Consolidations ?? []).All(item =>
                            item is not null
                            && !string.IsNullOrWhiteSpace(item.SourceValue)
                            && !string.IsNullOrWhiteSpace(item.TargetTaxonId));
                case "controlled vocabulary":
                    var vocabulary = JsonSerializer.Deserialize<PersonalGenreControlledVocabulary>(json, StoredJsonOptions);
                    return vocabulary is not null
                        && new[] { vocabulary.Labels, vocabulary.Eras, vocabulary.Regions,
                            vocabulary.Places, vocabulary.Countries }
                            .Where(list => list is not null)
                            .SelectMany(list => list!)
                            .All(item => item is not null
                                && !string.IsNullOrWhiteSpace(item.Slug)
                                && !string.IsNullOrWhiteSpace(item.Name));
                default:
                    return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Saves the settings, treating a null normalization field as "not supplied"
    /// rather than as "reset to defaults".
    ///
    /// A partial payload must not destroy work. A client that only means to change
    /// the genre count sends no alias rules, and silently replacing a user's rules
    /// with the shipped ones because of that would lose data through an ordinary
    /// edit elsewhere.
    /// </summary>
    public Task<PersonalGenreSettings> SaveSettingsAsync(
        PersonalGenreSettings settings,
        CancellationToken cancellationToken = default)
        => SaveSettingsAsync(settings, cancellationToken, null, null, false);

    /// <summary>
    /// Callers that already own a write scope are internal operations. They never
    /// publish into the last-good cache here; the owner decides when to commit.
    /// </summary>
    public Task<PersonalGenreSettings> SaveSettingsAsync(
        PersonalGenreSettings settings,
        CancellationToken cancellationToken,
        WriteScope? scope)
        => SaveSettingsAsync(settings, cancellationToken, scope, null, true);

    public async Task<PersonalGenreSettings> SaveSettingsAsync(
        PersonalGenreSettings settings,
        CancellationToken cancellationToken,
        WriteScope? scope,
        string? expectedRevision,
        bool isInternalSave = false)
    {
        // Check and write in one transaction: a read on a separate connection
        // would still let two tabs race between the comparison and the replace.
        if (scope is null)
        {
            await using var ownedScope = await BeginWriteScopeAsync(cancellationToken);
            var saved = await SaveSettingsAsync(
                settings, cancellationToken, ownedScope, expectedRevision, isInternalSave);
            // The owner commits here. Publishing the cache before this point would
            // advertise preferences that a rollback would never make durable.
            await ownedScope.CommitAsync(cancellationToken);
            _lastGoodSettings = saved;
            return saved;
        }

        await EnsureSchemaAsync(cancellationToken);
        if (expectedRevision is not null)
        {
            var currentRevision = await GetSettingsRevisionAsync(cancellationToken, scope);
            if (!string.Equals(currentRevision, expectedRevision, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Personal Genre settings changed in another tab or host. Reload before saving.");
            }
        }

        var existing = await GetSettingsAsync(cancellationToken, scope);
        if (existing.DataIssues.Count > 0 && _lastGoodSettings is null)
        {
            // A cold start has no preferences to fall back to. Persisting a partial
            // payload here would silently replace unreadable configuration with
            // defaults, so the user must repair or import it first.
            throw new InvalidOperationException(
                "Stored Personal Genre preferences are unreadable ("
                + string.Join(", ", existing.DataIssues) + "); save is refused until they are repaired.");
        }
        var spellingConventions = (settings.SpellingConventions ?? existing.SpellingConventions ?? []).ToList();
        // Only an explicit user edit may capture a new spelling convention.
        // Migrations and other internal saves carry unchanged defaults through,
        // and must never promote those defaults into personal preferences.
        // Compare spellings, not whole records. Toggling Enabled on an existing
        // default alias is not a new spelling choice and must not create one.
        // Only rules the user actually introduces can create a preference. A
        // default already present in the stored list is untouched, even when the
        // UI echoes it back with every other rule.
        var previousSpellings = (existing.GenreTagAliasRules ?? [])
            .Select(rule => (rule.Alias, rule.Canonical))
            .ToHashSet();
        if (!isInternalSave && settings.GenreTagAliasRules is not null
            && !settings.GenreTagAliasRules.SequenceEqual(existing.GenreTagAliasRules ?? []))
        {
            // Capture an explicitly supplied spelling before compatibility defaults
            // are merged. Internal migration saves must never promote those defaults
            // into personal choices. An unrelated partial save carries the unchanged
            // list and therefore does not create a preference either.
            foreach (var rule in settings.GenreTagAliasRules.Where(rule =>
                         !previousSpellings.Contains((rule.Alias, rule.Canonical))
                         && rule.Enabled))
            {
                if (rule is null || string.IsNullOrWhiteSpace(rule.Alias) || string.IsNullOrWhiteSpace(rule.Canonical)) continue;
                var key = DeezSpoTag.Core.Utils.GenreTagAliasNormalizer.ToLookupKey(rule.Alias);
                if (key.Length == 0 || rule.Canonical.IndexOfAny([',', ';']) >= 0
                    || key != DeezSpoTag.Core.Utils.GenreTagAliasNormalizer.ToLookupKey(rule.Canonical)) continue;
                var convention = spellingConventions.FirstOrDefault(item => item.Key == key);
                if (convention is not null)
                {
                    // An independent convention stays independent. Editing the
                    // alias must not overwrite its spelling or take over its
                    // provenance, otherwise disabling the rule would delete it.
                    if (string.IsNullOrWhiteSpace(convention.GeneratedFromRule))
                    {
                        continue;
                    }
                    // The user changed a spelling their rule had generated. Update
                    // that convention so the saved rule and the written value agree.
                    // A separate convention supplied in this payload still wins.
                    var supplied = settings.SpellingConventions?
                        .FirstOrDefault(item => item.Key == key);
                    var previous = existing.SpellingConventions?
                        .FirstOrDefault(item => item.Key == key);
                    // A payload carried forward with `with` still contains the old
                    // convention. That is not a new choice; an actually different
                    // supplied spelling is.
                    var explicitChoice = supplied is not null
                        && (previous is null
                            || !string.Equals(supplied.Spelling, previous.Spelling, StringComparison.Ordinal));
                    if (!explicitChoice
                        && !string.Equals(convention.Spelling, rule.Canonical.Trim(), StringComparison.Ordinal))
                    {
                        var index = spellingConventions.IndexOf(convention);
                        spellingConventions[index] = convention with
                        {
                            Spelling = rule.Canonical.Trim(),
                            GeneratedFromRule = rule.Alias
                        };
                    }
                    continue;
                }
                spellingConventions.Add(new PersonalGenreSpellingConvention(
                    key, rule.Canonical.Trim(), rule.Alias));
            }

            // Re-enabling a rule restores the convention its earlier save created.
            // An independently supplied convention for the same key still wins.
            foreach (var rule in settings.GenreTagAliasRules.Where(rule => rule.Enabled
                         && rule is not null
                         && !string.IsNullOrWhiteSpace(rule.Alias)
                         && !string.IsNullOrWhiteSpace(rule.Canonical)
                         && (existing.GenreTagAliasRules ?? []).Any(previous =>
                             string.Equals(previous.Alias, rule.Alias, StringComparison.OrdinalIgnoreCase)
                             && string.Equals(previous.Canonical, rule.Canonical, StringComparison.OrdinalIgnoreCase)
                             && !previous.Enabled)))
            {
                var key = GenreTagAliasNormalizer.ToLookupKey(rule.Alias);
                if (key.Length == 0 || key != GenreTagAliasNormalizer.ToLookupKey(rule.Canonical)) continue;
                if (spellingConventions.Any(item => item.Key == key)) continue;
                spellingConventions.Add(new PersonalGenreSpellingConvention(
                    key, rule.Canonical.Trim(), rule.Alias));
            }
        }

        var mergedRules = GenreNormalizationSnapshot.MergeDefaultAliasRules(
            settings.GenreTagAliasRules ?? existing.GenreTagAliasRules,
            PersonalGenreSettings.DefaultAliasRules);
        // A generated spelling belongs to its rule. Disabling or deleting that
        // rule removes the rewriting effect; an independent convention has no
        // marker and survives.
        spellingConventions.RemoveAll(convention =>
            !string.IsNullOrWhiteSpace(convention.GeneratedFromRule)
            && !mergedRules.Any(rule => rule.Enabled
                && string.Equals(GenreTagAliasNormalizer.ToLookupKey(rule.Alias), convention.Key, StringComparison.Ordinal)
                && string.Equals(GenreTagAliasNormalizer.ToLookupKey(rule.Canonical), convention.Key, StringComparison.Ordinal)));

        // A name written by the final-name migration belongs to its rule in the
        // same way. Clearing it restores the shipped name; an independently
        // chosen name has no marker and is never touched.
        // Build the same effective convention set the migration uses: enabled
        // same-key alias rules first, stored conventions override them. Names
        // are recomputed from the authoritative taxonomy name with the shared
        // spelling applier, never from an already generated value.
        var effectiveSpellings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rule in mergedRules.Where(rule => rule.Enabled
                     && !string.IsNullOrWhiteSpace(rule.Alias)
                     && !string.IsNullOrWhiteSpace(rule.Canonical)))
        {
            var ruleKey = GenreTagAliasNormalizer.ToLookupKey(rule.Alias);
            if (ruleKey.Length > 0 && ruleKey == GenreTagAliasNormalizer.ToLookupKey(rule.Canonical))
            {
                effectiveSpellings[ruleKey] = rule.Canonical.Trim();
            }
        }
        foreach (var convention in spellingConventions.Where(item =>
                     !string.IsNullOrWhiteSpace(item.Key) && !string.IsNullOrWhiteSpace(item.Spelling)))
        {
            effectiveSpellings[convention.Key] = convention.Spelling;
        }
        var effectiveConventionList = effectiveSpellings
            .Select(pair => new PersonalGenreSpellingConvention(pair.Key, pair.Value))
            .ToList();

        var termEdits = (settings.TermEdits ?? existing.TermEdits ?? []).ToList();
        for (var index = 0; index < termEdits.Count; index++)
        {
            var edit = termEdits[index];
            if (edit is null || string.IsNullOrWhiteSpace(edit.GeneratedFromRule))
            {
                continue;
            }
            var incoming = settings.TermEdits?.FirstOrDefault(item =>
                string.Equals(item.TaxonId, edit.TaxonId, StringComparison.OrdinalIgnoreCase));
            var previous = (existing.TermEdits ?? []).FirstOrDefault(item =>
                string.Equals(item.TaxonId, edit.TaxonId, StringComparison.OrdinalIgnoreCase));
            // Only an explicit user save can make a generated name independent.
            // An internal migration save is the generator itself, not a new
            // user choice, and must keep the provenance it just wrote.
            if (!isInternalSave && incoming is not null && previous is not null
                && !string.Equals(incoming.OriginalName, previous.OriginalName, StringComparison.Ordinal))
            {
                // The user chose a different name explicitly. It is independent
                // from now on, even though the migration originally wrote one.
                termEdits[index] = incoming with { GeneratedFromRule = null };
                continue;
            }
            var originKey = GenreTagAliasNormalizer.ToLookupKey(edit.GeneratedFromRule);
            // Include disabled rules: a disabled rule still owns the generated name,
            // and re-enabling must use the current spelling preference.
            var owner = mergedRules.FirstOrDefault(rule => string.Equals(
                GenreTagAliasNormalizer.ToLookupKey(rule.Alias), originKey, StringComparison.Ordinal));
            // Keep the last generated value unless the current conventions can
            // recompute it; the bare rule canonical is only a fallback for older
            // edits that never stored a generated compound name.
            var currentGeneratedName = edit.GeneratedName ?? owner?.Canonical.Trim();
            if (owner is not null
                && PersonalGenreCatalog.Default.TryGetById(edit.TaxonId, out var baseTaxon)
                && effectiveConventionList.Count > 0)
            {
                var recomputed = GenreSpellingConventions.Apply(baseTaxon.Name, effectiveConventionList);
                // A convention can legitimately return a name to the shipped
                // spelling, so comparing the result with the base name is not
                // enough. Ask the same spelling applier with a sentinel: if it
                // rewrites the authoritative name, the recomputed value is the
                // current rule-owned value. If no convention matches, a name
                // produced by a different migration branch stays untouched.
                var probeConventions = effectiveConventionList
                    .Select(convention => new PersonalGenreSpellingConvention(
                        convention.Key, "__genre_probe__"))
                    .ToList();
                var conventionApplies = !string.Equals(
                    GenreSpellingConventions.Apply(baseTaxon.Name, probeConventions),
                    baseTaxon.Name,
                    StringComparison.Ordinal);
                if (conventionApplies)
                {
                    currentGeneratedName = recomputed;
                }
            }

            termEdits[index] = owner is null || !owner.Enabled
                ? edit with { OriginalName = null, GeneratedName = currentGeneratedName }
                : edit with { OriginalName = currentGeneratedName, GeneratedName = currentGeneratedName };
        }

        var normalized = settings with
        {
            MaxGenres = Math.Clamp(settings.MaxGenres, 1, 10),
            // An omitted rule list keeps the stored one; the shipped defaults are
            // folded in on every save, as they always were, so the list is a set
            // of conventions that is guaranteed present rather than a value that
            // can be accidentally emptied.
            GenreTagAliasRules = mergedRules,
            GenreTagBlockList = settings.GenreTagBlockList ?? existing.GenreTagBlockList,
            TermEdits = termEdits.Count > 0 ? termEdits : null,
            SpellingConventions = spellingConventions.Count > 0 ? spellingConventions : null,
            ControlledVocabulary = settings.ControlledVocabulary ?? existing.ControlledVocabulary,
            AdvancedCompositeNormalization = settings.AdvancedCompositeNormalization,
            SplitRules = settings.SplitRules ?? existing.SplitRules,
            Consolidations = settings.Consolidations ?? existing.Consolidations,
            // A partial save that does not mention separators must keep the stored
            // choice, including the null "never configured" state.
            CompositeSeparators = settings.CompositeSeparators ?? existing.CompositeSeparators,
            DataIssues = []
        };
        // Validate the graph the caller is about to commit, using only data visible
        // in this transaction. A rejected edit leaves the previous graph untouched.
        await EnsureEffectiveGraphIsSafeAsync(scope, normalized.TermEdits, cancellationToken);
        if (scope is not null)
        {
            scope.OnCommitted = () => _lastGoodSettings = normalized;
        }

        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        const string sql = """
INSERT INTO personal_genre_settings
    (id, enabled, max_genres, preserve_unmapped_tags, include_parent_genres,
     normalize_genre_tags, genre_tag_alias_rules_json, genre_tag_block_list_json,
     vocabulary_edits_json, controlled_vocabulary_json, composite_separators_json, updated_at_utc)
VALUES
    (1, @enabled, @maxGenres, @preserveUnmappedTags, @includeParentGenres,
     @normalizeGenreTags, @aliasRulesJson, @blockListJson, @vocabularyEditsJson,
      @controlledVocabularyJson, @compositeSeparatorsJson, @updatedAtUtc)
ON CONFLICT(id) DO UPDATE SET
    enabled = excluded.enabled,
    max_genres = excluded.max_genres,
    preserve_unmapped_tags = excluded.preserve_unmapped_tags,
    include_parent_genres = excluded.include_parent_genres,
    normalize_genre_tags = excluded.normalize_genre_tags,
    genre_tag_alias_rules_json = excluded.genre_tag_alias_rules_json,
    genre_tag_block_list_json = excluded.genre_tag_block_list_json,
    vocabulary_edits_json = excluded.vocabulary_edits_json,
    controlled_vocabulary_json = excluded.controlled_vocabulary_json,
    composite_separators_json = excluded.composite_separators_json,
    updated_at_utc = excluded.updated_at_utc;
""";
        await using var command = new SqliteCommand(sql, connection, scope?.Transaction);
        command.Parameters.AddWithValue("enabled", normalized.Enabled ? 1 : 0);
        command.Parameters.AddWithValue("maxGenres", normalized.MaxGenres);
        command.Parameters.AddWithValue("preserveUnmappedTags", normalized.PreserveUnmappedTags ? 1 : 0);
        command.Parameters.AddWithValue("includeParentGenres", normalized.IncludeParentGenres ? 1 : 0);
        command.Parameters.AddWithValue("normalizeGenreTags", normalized.NormalizeGenreTags ? 1 : 0);
        command.Parameters.AddWithValue("aliasRulesJson", JsonSerializer.Serialize(
            (normalized.GenreTagAliasRules ?? PersonalGenreSettings.DefaultAliasRules)
                .Select(rule => new PersonalGenreAliasRule(rule.Alias, rule.Canonical, rule.Enabled))
                .ToArray()));
        command.Parameters.AddWithValue("blockListJson", normalized.GenreTagBlockList is null
            ? DBNull.Value
            : JsonSerializer.Serialize(normalized.GenreTagBlockList));
        command.Parameters.AddWithValue("vocabularyEditsJson", SerializeVocabularyEdits(normalized));
        command.Parameters.AddWithValue("controlledVocabularyJson", normalized.ControlledVocabulary is null
            ? DBNull.Value
            : JsonSerializer.Serialize(normalized.ControlledVocabulary));
        command.Parameters.AddWithValue("compositeSeparatorsJson", normalized.CompositeSeparators is null
            ? DBNull.Value
            : JsonSerializer.Serialize(normalized.CompositeSeparators));
        command.Parameters.AddWithValue("updatedAtUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (scope is null)
        {
            _lastGoodSettings = normalized;
        }
        return normalized;
    }

    /// <summary>
    /// Whether a named one-time migration has already run.
    ///
    /// The marker is what makes a migration idempotent. Without it the import
    /// would run on every startup and would overwrite anything the user changed
    /// here in the meantime.
    /// </summary>
    public async Task<bool> HasMigrationAsync(string name, CancellationToken cancellationToken = default, WriteScope? scope = null)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        await using var command = new SqliteCommand(
            "SELECT 1 FROM personal_genre_migration WHERE name = @name LIMIT 1;", connection, scope?.Transaction);
        command.Parameters.AddWithValue("name", name);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <summary>
    /// Reads the detail recorded for a migration marker, or null when it has not run.
    /// A marker that recorded "no legacy preferences" must not permanently prevent a
    /// later-arriving settings file from being imported.
    /// </summary>
    public async Task<string?> GetMigrationDetailAsync(string name, CancellationToken cancellationToken = default, WriteScope? scope = null)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        await using var command = new SqliteCommand(
            "SELECT detail FROM personal_genre_migration WHERE name = @name LIMIT 1;", connection, scope?.Transaction);
        command.Parameters.AddWithValue("name", name);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>
    /// Updates the detail of an existing marker. Used when a migration that first
    /// found no input later imports real preferences and must not run again.
    /// </summary>
    public async Task SetMigrationDetailAsync(string name, string detail, CancellationToken cancellationToken = default, WriteScope? scope = null)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        await using var command = new SqliteCommand(
            "UPDATE personal_genre_migration SET detail = @detail WHERE name = @name;", connection, scope?.Transaction);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("detail", detail);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task MarkMigrationAsync(string name, string? detail, CancellationToken cancellationToken = default, WriteScope? scope = null)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        await using var command = new SqliteCommand("""
INSERT INTO personal_genre_migration (name, applied_at_utc, detail)
VALUES (@name, @appliedAt, @detail)
ON CONFLICT(name) DO NOTHING;
""", connection, scope?.Transaction);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("appliedAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("detail", (object?)detail ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public const string LockLibraryIdentityName = "personal-genre-lock-catalog-id-v1";

    public async Task<string> GetLockLibraryIdentityAsync(CancellationToken cancellationToken = default)
    {
        var identity = await GetMigrationDetailAsync(LockLibraryIdentityName, cancellationToken);
        if (!string.IsNullOrEmpty(identity))
        {
            return identity;
        }
        await MarkMigrationAsync(LockLibraryIdentityName, Guid.NewGuid().ToString("N"), cancellationToken);
        return await GetMigrationDetailAsync(LockLibraryIdentityName, cancellationToken)
            ?? throw new InvalidOperationException("Could not establish the genre lock library identity.");
    }

    public async Task<bool> IsLockLibraryAsync(string? identity, WriteScope scope, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(identity)) return false;
        await using var command = new SqliteCommand(
            "SELECT detail FROM personal_genre_migration WHERE name = @name;", scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("name", LockLibraryIdentityName);
        return string.Equals(identity, await command.ExecuteScalarAsync(cancellationToken) as string, StringComparison.Ordinal);
    }

    public sealed record NormalizationRevision(string? SettingsChangedAt, long TaxonCount, string? TaxaChangedAt);

    public async Task<NormalizationRevision> GetNormalizationRevisionAsync(CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand("""
SELECT (SELECT updated_at_utc FROM personal_genre_settings WHERE id = 1),
       COUNT(*), MAX(updated_at_utc)
FROM personal_genre_taxon;
""", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new NormalizationRevision(
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    public async Task<bool> LockEntityExistsAsync(
        string scopeType, long scopeId, WriteScope scope, CancellationToken cancellationToken)
    {
        var table = scopeType == "track" ? scopeType : NormalizeScopedLockType(scopeType);
        await using var command = new SqliteCommand($"SELECT 1 FROM {table} WHERE id = @id LIMIT 1;",
            scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("id", scopeId);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static IReadOnlyList<PersonalGenreAliasRule> ParseAliasRules(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<PersonalGenreAliasRule>>(json, StoredJsonOptions) ?? [];
        }
        catch (JsonException)
        {
            // A rule the user cannot parse is dropped rather than failing the whole
            // settings load, so one bad row cannot take genre configuration down.
            return [];
        }
    }

    public async Task<IReadOnlyList<PersonalGenreTaxon>> GetCustomTaxaAsync(
        CancellationToken cancellationToken = default, WriteScope? scope = null)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        const string sql = """
SELECT id, name, kind, parent_ids_json, context_only, aliases_json, regions_json
FROM personal_genre_taxon
ORDER BY kind, name COLLATE NOCASE, id;
""";
        await using var command = new SqliteCommand(sql, connection, scope?.Transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var output = new List<PersonalGenreTaxon>();
        while (await reader.ReadAsync(cancellationToken))
        {
            output.Add(new PersonalGenreTaxon(
                reader.GetString(0),
                reader.GetString(1),
                ParseTaxonKind(reader.GetString(2)),
                ParseStringList(reader.GetString(3)),
                reader.GetInt32(4) != 0,
                ParseStringList(reader.GetString(5)),
                // A NULL column is the pre-region state and means unscoped.
                reader.IsDBNull(6) ? null : ParseStringList(reader.GetString(6))));
        }

        return output;
    }

    public Task<PersonalGenreTaxon> UpsertCustomTaxonAsync(
        PersonalGenreTaxon taxon,
        CancellationToken cancellationToken = default)
        => UpsertCustomTaxonAsync(taxon, cancellationToken, null);

    public async Task<PersonalGenreTaxon> UpsertCustomTaxonAsync(
        PersonalGenreTaxon taxon,
        CancellationToken cancellationToken,
        WriteScope? scope)
    {
        if (scope is null)
        {
            await using var ownedScope = await BeginWriteScopeAsync(cancellationToken);
            var saved = await UpsertCustomTaxonAsync(taxon, cancellationToken, ownedScope);
            await ownedScope.CommitAsync(cancellationToken);
            return saved;
        }

        await EnsureSchemaAsync(cancellationToken);
        var id = NormalizeCustomTaxonId(taxon.Id);
        var name = RequireValue(taxon.Name, nameof(taxon.Name));
        if (IsShippedTaxonId(id))
        {
            throw new ArgumentException(
                $"'{id}' is a shipped Personal Genre term and cannot be replaced. "
                + "Add an alias, a mapping or a rule instead, or create your own term under a different id.",
                nameof(taxon.Id));
        }

        var parentIds = (taxon.ParentIds ?? Array.Empty<string>())
            .Where(parentId => !string.IsNullOrWhiteSpace(parentId))
            .Select(parentId => parentId.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (parentIds.Any(parentId => string.Equals(parentId, id, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("A taxonomy term cannot be its own parent.", nameof(taxon.ParentIds));
        }

        foreach (var parentId in parentIds)
        {
            await ValidateTaxonAsync(parentId, cancellationToken, scope);
        }

        var aliases = (taxon.Aliases ?? Array.Empty<string>())
            .Where(alias => !string.IsNullOrWhiteSpace(alias))
            .Select(alias => alias.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var requestedKind = taxon.Kind == PersonalGenreTaxonKind.Substyle
            ? PersonalGenreTaxonKind.Style
            : taxon.Kind;
        var normalizedKind = taxon.ContextOnly
            && requestedKind is PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style
            ? PersonalGenreTaxonKind.Context
            : requestedKind;
        var contextOnly = taxon.ContextOnly
            || normalizedKind is PersonalGenreTaxonKind.Context
                or PersonalGenreTaxonKind.Scene
                or PersonalGenreTaxonKind.Language;
        // Region membership is normalized on the way in so a stored selection always
        // reads back in built-in display order with no duplicates and no blanks. An
        // empty result is stored as NULL, i.e. unscoped.
        var regions = PersonalGenreRegions.Normalize(taxon.Regions);
        var normalized = new PersonalGenreTaxon(
            id,
            name,
            normalizedKind,
            parentIds,
            contextOnly,
            aliases,
            regions);

        await ValidateCustomTaxonLookupAsync(normalized, cancellationToken, scope);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        const string sql = """
INSERT INTO personal_genre_taxon
    (id, name, kind, parent_ids_json, context_only, aliases_json, regions_json, created_at_utc, updated_at_utc)
VALUES
    (@id, @name, @kind, @parentIdsJson, @contextOnly, @aliasesJson, @regionsJson, @now, @now)
ON CONFLICT(id) DO UPDATE SET
    name = excluded.name,
    kind = excluded.kind,
    parent_ids_json = excluded.parent_ids_json,
    context_only = excluded.context_only,
    aliases_json = excluded.aliases_json,
    regions_json = excluded.regions_json,
    updated_at_utc = excluded.updated_at_utc;
""";
        await using var command = new SqliteCommand(sql, connection, scope?.Transaction);
        command.Parameters.AddWithValue("id", normalized.Id);
        command.Parameters.AddWithValue("name", normalized.Name);
        command.Parameters.AddWithValue("kind", normalized.Kind.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("parentIdsJson", JsonSerializer.Serialize(normalized.ParentIds ?? Array.Empty<string>()));
        command.Parameters.AddWithValue("contextOnly", normalized.ContextOnly ? 1 : 0);
        command.Parameters.AddWithValue("aliasesJson", JsonSerializer.Serialize(normalized.Aliases ?? Array.Empty<string>()));
        command.Parameters.AddWithValue("regionsJson", regions is null
            ? DBNull.Value
            : JsonSerializer.Serialize(regions));
        command.Parameters.AddWithValue("now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);

        // The row is only visible inside this transaction. Validate the effective
        // graph before the owner commits, so a cycle never reaches a later read.
        var settings = await GetSettingsAsync(cancellationToken, scope);
        await EnsureEffectiveGraphIsSafeAsync(scope, settings.TermEdits, cancellationToken);
        return normalized;
    }

    public async Task DeleteCustomTaxonAsync(
        string taxonId,
        CancellationToken cancellationToken = default,
        WriteScope? scope = null)
    {
        await EnsureSchemaAsync(cancellationToken);
        var id = NormalizeCustomTaxonId(taxonId);
        if (IsShippedTaxonId(id))
        {
            throw new ArgumentException(
                $"'{id}' is a shipped Personal Genre term and cannot be deleted.",
                nameof(taxonId));
        }

        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        const string referenceSql = """
SELECT
    (SELECT COUNT(*) FROM personal_genre_decision WHERE lower(target_taxon_id) = lower(@id)) +
    (SELECT COUNT(*) FROM personal_genre_lock WHERE lower(taxon_id) = lower(@id)) +
    (SELECT COUNT(*) FROM personal_genre_scope_lock WHERE lower(taxon_id) = lower(@id)) +
    (SELECT COUNT(*) FROM personal_genre_learned_variant WHERE lower(taxon_id) = lower(@id)) +
    (SELECT COUNT(*)
       FROM personal_genre_taxon term, json_each(term.parent_ids_json) parent
      WHERE lower(CAST(parent.value AS TEXT)) = lower(@id));
""";
        await using (var referenceCommand = new SqliteCommand(referenceSql, connection, scope?.Transaction))
        {
            referenceCommand.Parameters.AddWithValue("id", id);
            var references = Convert.ToInt32(await referenceCommand.ExecuteScalarAsync(cancellationToken) ?? 0, CultureInfo.InvariantCulture);
            if (references > 0)
            {
                throw new InvalidOperationException(
                    $"Custom taxon '{id}' is still referenced by a mapping, rule, lock, learned variant or child term.");
            }
        }

        // Consolidations and term edits live in the settings document, not in a
        // child table. Deleting a taxon they name would silently discard the
        // user's authority over that value, so they are references too.
        var settings = await GetSettingsAsync(cancellationToken, scope);
        var normalizationReferences = (settings.Consolidations ?? [])
                .Any(item => string.Equals(item.TargetTaxonId, id, StringComparison.OrdinalIgnoreCase))
            || (settings.TermEdits ?? []).Any(item =>
                string.Equals(item.TaxonId, id, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.MergedInto, id, StringComparison.OrdinalIgnoreCase)
                || (item.ParentIds ?? []).Any(parent => string.Equals(parent, id, StringComparison.OrdinalIgnoreCase)));
        if (normalizationReferences)
        {
            throw new InvalidOperationException(
                $"Custom taxon '{id}' is still referenced by a saved normalization preference.");
        }

        // An approved split names its parts by the label the user recognized, which
        // may be an alias of the custom term. Resolve them through the effective
        // catalog instead of comparing strings.
        var catalog = new PersonalGenreCatalog(
            await GetCustomTaxaAsync(cancellationToken, scope), settings.TermEdits);
        var splitReference = (settings.SplitRules ?? [])
            .Where(rule => rule.Enabled && !rule.KeepCombined)
            .SelectMany(rule => rule.Parts ?? [])
            .Any(part => catalog.TryMatch(part, out var matched)
                && string.Equals(matched.Id, id, StringComparison.OrdinalIgnoreCase));
        if (splitReference)
        {
            throw new InvalidOperationException(
                $"Custom taxon '{id}' is still referenced by an approved split rule.");
        }

        const string deleteSql = "DELETE FROM personal_genre_taxon WHERE lower(id) = lower(@id);";
        await using var deleteCommand = new SqliteCommand(deleteSql, connection, scope?.Transaction);
        deleteCommand.Parameters.AddWithValue("id", id);
        await deleteCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The one-time move of tag mappings and user rules into one decision table.
    /// The marker makes the move idempotent: a later edit through the decision API
    /// is never overwritten by a fresh read of the legacy tables.
    /// </summary>
    public const string DecisionMigrationName = "style-construction-decisions-v1";

    public async Task<IReadOnlyList<PersonalGenreDecision>> GetDecisionsAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql = """
SELECT id, source_value, target_taxon_id, input_field, priority, enabled, action, origin_kind
FROM personal_genre_decision
ORDER BY priority DESC, id;
""";
        await using var command = new SqliteCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var output = new List<PersonalGenreDecision>();
        while (await reader.ReadAsync(cancellationToken))
        {
            output.Add(new PersonalGenreDecision(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                TryParseInputField(reader.IsDBNull(3) ? null : reader.GetString(3)),
                reader.GetInt32(4),
                reader.GetInt32(5) != 0,
                ParseMappingAction(reader.IsDBNull(6) ? "map" : reader.GetString(6)),
                reader.GetString(7)));
        }

        return output;
    }

    /// <summary>
    /// Creates or updates one Style Construction decision. Id zero inserts; a
    /// positive id updates in place. Origin is decision strength and is writable,
    /// so an interpretation can be promoted to an override without losing its id.
    /// </summary>
    public Task<PersonalGenreDecision> UpsertDecisionAsync(
        PersonalGenreDecision decision,
        CancellationToken cancellationToken = default)
        => UpsertDecisionAsync(decision, cancellationToken, null);

    public async Task<PersonalGenreDecision> UpsertDecisionAsync(
        PersonalGenreDecision decision,
        CancellationToken cancellationToken,
        WriteScope? scope)
    {
        await EnsureSchemaAsync(cancellationToken);
        // Ignore and Ambiguous are answers about the value itself and need no
        // target. Map and ContextOnly do, exactly as a mapping or a rule did.
        if (decision.Action is PersonalGenreMappingAction.Map or PersonalGenreMappingAction.ContextOnly)
        {
            await ValidateTaxonAsync(decision.TargetTaxonId ?? string.Empty, cancellationToken, scope);
        }
        var sourceValue = RequireValue(decision.SourceValue, nameof(decision.SourceValue));
        var origin = string.Equals(decision.Origin, "rule", StringComparison.Ordinal) ? "rule" : "mapping";
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;

        if (decision.Id > 0)
        {
            const string updateSql = """
UPDATE personal_genre_decision
SET source_value = @sourceValue,
    target_taxon_id = @targetTaxonId,
    input_field = @inputField,
    priority = @priority,
    enabled = @enabled,
    action = @action,
    origin_kind = @origin,
    updated_at_utc = @updatedAtUtc
WHERE id = @id;
""";
            await using var update = new SqliteCommand(updateSql, connection, scope?.Transaction);
            BindDecision(update, decision with { SourceValue = sourceValue });
            update.Parameters.AddWithValue("id", decision.Id);
            update.Parameters.AddWithValue("updatedAtUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            var rows = await update.ExecuteNonQueryAsync(cancellationToken);
            if (rows > 0)
            {
                return decision with { SourceValue = sourceValue, Origin = origin };
            }
        }

        const string insertSql = """
INSERT INTO personal_genre_decision
    (source_value, target_taxon_id, input_field, priority, enabled, action, origin_kind, created_at_utc, updated_at_utc)
VALUES
    (@sourceValue, @targetTaxonId, @inputField, @priority, @enabled, @action, @origin, @now, @now);
SELECT last_insert_rowid();
""";
        await using var insert = new SqliteCommand(insertSql, connection, scope?.Transaction);
        BindDecision(insert, decision with { SourceValue = sourceValue, Origin = origin });
        insert.Parameters.AddWithValue("now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        var id = Convert.ToInt64(await insert.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        return decision with { Id = id, SourceValue = sourceValue, Origin = origin };
    }

    public async Task DeleteDecisionAsync(long id, CancellationToken cancellationToken = default)
        => await DeleteByIdAsync("personal_genre_decision", id, cancellationToken);

    /// <summary>
    /// Compatibility view of the decisions that came from tag mappings. New
    /// writes through this method stay visible to the unified resolver because
    /// they go to the same decision table.
    /// </summary>
    public async Task<IReadOnlyList<PersonalGenreMapping>> GetMappingsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql = """
SELECT id, source_value, target_taxon_id, input_field, priority, enabled, action
FROM personal_genre_decision
WHERE origin_kind = 'mapping'
ORDER BY priority DESC, id;
""";
        await using var command = new SqliteCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var output = new List<PersonalGenreMapping>();
        while (await reader.ReadAsync(cancellationToken))
        {
            output.Add(new PersonalGenreMapping(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                TryParseInputField(reader.IsDBNull(3) ? null : reader.GetString(3)),
                reader.GetInt32(4),
                reader.GetInt32(5) != 0,
                ParseMappingAction(reader.IsDBNull(6) ? "map" : reader.GetString(6))));
        }

        return output;
    }

    public Task<PersonalGenreMapping> UpsertMappingAsync(
        PersonalGenreMapping mapping,
        CancellationToken cancellationToken = default)
        => UpsertMappingAsync(mapping, cancellationToken, null);

    public async Task<PersonalGenreMapping> UpsertMappingAsync(
        PersonalGenreMapping mapping,
        CancellationToken cancellationToken,
        WriteScope? scope)
    {
        var saved = await UpsertDecisionAsync(new PersonalGenreDecision(
            mapping.Id,
            mapping.MatchValue,
            mapping.TargetTaxonId,
            mapping.InputField,
            mapping.Priority,
            mapping.Enabled,
            mapping.Action,
            "mapping"), cancellationToken, scope);
        return mapping with { Id = saved.Id, MatchValue = saved.SourceValue };
    }

    /// <summary>
    /// Pages the track ids a rebuild should consider.
    ///
    /// The candidate set is "indexed track with a readable file", because the
    /// file is the input. Track analysis is deliberately not part of it: a track
    /// that was never analysed still has tags worth classifying, and a track that
    /// was analysed but has no file cannot be resolved at all.
    /// </summary>
    public async Task<IReadOnlyList<long>> GetResolvableTrackIdsAfterAsync(
        long afterTrackId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql = """
SELECT DISTINCT t.id FROM track t
JOIN track_local tl ON tl.track_id = t.id
JOIN audio_file af ON af.id = tl.audio_file_id
WHERE t.id > @afterTrackId
ORDER BY t.id
LIMIT @limit;
""";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("afterTrackId", Math.Max(0, afterTrackId));
        command.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, 1000));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var output = new List<long>();
        while (await reader.ReadAsync(cancellationToken))
        {
            output.Add(reader.GetInt64(0));
        }

        return output;
    }

    /// <summary>
    /// Compatibility view of the decisions that came from user rules. A rule is
    /// a Map decision that keeps its original priority, enabled flag and id.
    /// </summary>
    public async Task<IReadOnlyList<PersonalGenreRule>> GetRulesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql = """
SELECT id, source_value, target_taxon_id, input_field, priority, enabled
FROM personal_genre_decision
WHERE origin_kind = 'rule'
ORDER BY priority DESC, id;
""";
        await using var command = new SqliteCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var output = new List<PersonalGenreRule>();
        while (await reader.ReadAsync(cancellationToken))
        {
            output.Add(new PersonalGenreRule(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                TryParseInputField(reader.IsDBNull(3) ? null : reader.GetString(3)),
                reader.GetInt32(4),
                reader.GetInt32(5) != 0));
        }

        return output;
    }

    public Task<PersonalGenreRule> UpsertRuleAsync(
        PersonalGenreRule rule,
        CancellationToken cancellationToken = default)
        => UpsertRuleAsync(rule, cancellationToken, null);

    public async Task<PersonalGenreRule> UpsertRuleAsync(
        PersonalGenreRule rule,
        CancellationToken cancellationToken,
        WriteScope? scope)
    {
        var saved = await UpsertDecisionAsync(new PersonalGenreDecision(
            rule.Id,
            rule.MatchValue,
            rule.TargetTaxonId,
            rule.InputField,
            rule.Priority,
            rule.Enabled,
            PersonalGenreMappingAction.Map,
            "rule"), cancellationToken, scope);
        return rule with { Id = saved.Id, MatchValue = saved.SourceValue };
    }

    public async Task SaveTrackResultAsync(
        PersonalGenreTrackResult result,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            // The observed state is persisted before anything is written to a
            // file, and both the pre-AutoTag and post-AutoTag snapshots are kept
            // so a later run can show what the file actually contained.
            const string currentSql = """
INSERT INTO personal_genre_track
    (track_id, primary_genre, genres_json, styles_json, substyles_json, contexts_json, scenes_json, languages_json,
     preserved_json, classifications_json, decisions_json, applied_rule_ids_json, observations_json,
     pre_autotag_json, post_autotag_json, resolver_version, resolved_at_utc)
VALUES
    (@trackId, @primaryGenre, @genresJson, @stylesJson, @substylesJson, @contextsJson, @scenesJson, @languagesJson,
     @preservedJson, @classificationsJson, @decisionsJson, @appliedRuleIdsJson, @observationsJson,
     @preAutotagJson, @postAutotagJson, @resolverVersion, @resolvedAtUtc)
ON CONFLICT(track_id) DO UPDATE SET
    primary_genre = excluded.primary_genre,
    genres_json = excluded.genres_json,
    styles_json = excluded.styles_json,
    substyles_json = excluded.substyles_json,
    contexts_json = excluded.contexts_json,
    scenes_json = excluded.scenes_json,
    languages_json = excluded.languages_json,
    preserved_json = excluded.preserved_json,
    classifications_json = excluded.classifications_json,
    decisions_json = excluded.decisions_json,
    applied_rule_ids_json = excluded.applied_rule_ids_json,
    observations_json = excluded.observations_json,
    pre_autotag_json = excluded.pre_autotag_json,
    post_autotag_json = excluded.post_autotag_json,
    resolver_version = excluded.resolver_version,
    resolved_at_utc = excluded.resolved_at_utc;
""";
            await using (var current = new SqliteCommand(currentSql, connection, transaction))
            {
                BindTrackResult(current, result);
                await current.ExecuteNonQueryAsync(cancellationToken);
            }

            const string historySql = """
INSERT INTO personal_genre_resolution_history
    (track_id, primary_genre, genres_json, styles_json, substyles_json, contexts_json, scenes_json, languages_json,
     preserved_json, classifications_json, decisions_json, applied_rule_ids_json, resolver_version, resolved_at_utc)
VALUES
    (@trackId, @primaryGenre, @genresJson, @stylesJson, @substylesJson, @contextsJson, @scenesJson, @languagesJson,
     @preservedJson, @classificationsJson, @decisionsJson, @appliedRuleIdsJson, @resolverVersion, @resolvedAtUtc);
SELECT last_insert_rowid();
""";
            long historyId;
            await using (var history = new SqliteCommand(historySql, connection, transaction))
            {
                BindTrackResult(history, result, includeObservations: false);
                historyId = Convert.ToInt64(
                    await history.ExecuteScalarAsync(cancellationToken),
                    CultureInfo.InvariantCulture);
            }

            await AppendObservationHistoryAsync(
                connection,
                transaction,
                historyId,
                result.Resolution.Observations,
                cancellationToken);
            await AppendClassificationHistoryAsync(
                connection,
                transaction,
                historyId,
                result.Resolution.Classifications,
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<PersonalGenreTrackResult?> GetTrackResultAsync(
        long trackId,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql = """
SELECT primary_genre, genres_json, styles_json, substyles_json, contexts_json, scenes_json, languages_json,
       preserved_json, classifications_json, decisions_json, applied_rule_ids_json, observations_json,
       pre_autotag_json, post_autotag_json, resolver_version, resolved_at_utc
FROM personal_genre_track
WHERE track_id = @trackId;
""";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("trackId", trackId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var resolvedAtUtc = ParseDateTimeOffset(reader.IsDBNull(15) ? null : reader.GetString(15)) ?? DateTimeOffset.MinValue;
        var resolution = new PersonalGenreResolution(
            reader.IsDBNull(0) ? null : reader.GetString(0),
            ParseStringList(reader.GetString(1)),
            ParseStringList(reader.GetString(2)),
            ParseStringList(reader.GetString(3)),
            ParseStringList(reader.GetString(4)),
            ParseStringList(reader.GetString(5)),
            ParseStringList(reader.GetString(6)),
            ParsePreserved(reader.GetString(7)),
            ParseClassifications(reader.GetString(8)),
            ParseDecisions(reader.GetString(9)),
            ParseStringList(reader.GetString(10)),
            ParseObservations(reader.GetString(11)),
            reader.GetString(14));

        return new PersonalGenreTrackResult(
            trackId,
            resolution,
            resolvedAtUtc,
            ParseSnapshot(reader.IsDBNull(12) ? null : reader.GetString(12), resolvedAtUtc),
            ParseSnapshot(reader.IsDBNull(13) ? null : reader.GetString(13), resolvedAtUtc));
    }

    public async Task<IReadOnlyList<PersonalGenreResolutionHistoryItem>> GetTrackHistoryAsync(
        long trackId,
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql = """
SELECT * FROM (
SELECT h.id,
       h.track_id,
       h.primary_genre,
       h.resolver_version,
       h.resolved_at_utc,
       (SELECT COUNT(*) FROM personal_genre_observation_history o WHERE o.resolution_id = h.id),
       (SELECT COUNT(*) FROM personal_genre_classification_history c WHERE c.resolution_id = h.id),
       h.decisions_json
FROM personal_genre_resolution_history h
WHERE h.track_id = @trackId
UNION ALL
SELECT -pg.rowid, tl.track_id,
       json_extract(pg.resolution_json, '$.PrimaryGenre'),
       json_extract(pg.resolution_json, '$.ResolverVersion'),
       pg.resolved_at_utc,
       json_array_length(pg.resolution_json, '$.Observations'),
       json_array_length(pg.resolution_json, '$.Classifications'),
       json_extract(pg.resolution_json, '$.Decisions')
FROM personal_genre_autotag pg
JOIN audio_file af ON af.path = pg.file_path
JOIN track_local tl ON tl.audio_file_id = af.id
WHERE tl.track_id = @trackId AND pg.track_id IS NULL
    AND pg.write_status LIKE 'written:%' AND pg.resolution_json IS NOT NULL
)
ORDER BY resolved_at_utc DESC
LIMIT @limit;
""";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("trackId", trackId);
        command.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, 200));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var output = new List<PersonalGenreResolutionHistoryItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            output.Add(new PersonalGenreResolutionHistoryItem(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3),
                ParseDateTimeOffset(reader.GetString(4)) ?? DateTimeOffset.MinValue,
                reader.GetInt32(5),
                reader.GetInt32(6),
                ParseDecisions(reader.GetString(7))));

        }

        return output;
    }

    public async Task<IReadOnlyList<PersonalGenreLock>> GetLocksAsync(
        long trackId,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql = """
SELECT track_id, taxon_id, enabled, updated_at_utc
FROM personal_genre_lock
WHERE track_id = @trackId
ORDER BY taxon_id;
""";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("trackId", trackId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var output = new List<PersonalGenreLock>();
        while (await reader.ReadAsync(cancellationToken))
        {
            output.Add(new PersonalGenreLock(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt32(2) != 0,
                ParseDateTimeOffset(reader.IsDBNull(3) ? null : reader.GetString(3)),
                ScopeType: "track",
                ScopeId: reader.GetInt64(0)));
        }

        return output;
    }

    /// <summary>Every track lock, for exporting a user's full preference set.</summary>
    public async Task<IReadOnlyList<PersonalGenreLock>> GetAllLocksAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand("""
            SELECT track_id, taxon_id, enabled, updated_at_utc
            FROM personal_genre_lock
            ORDER BY track_id, taxon_id;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var output = new List<PersonalGenreLock>();
        while (await reader.ReadAsync(cancellationToken))
        {
            output.Add(new PersonalGenreLock(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt32(2) != 0,
                ParseDateTimeOffset(reader.IsDBNull(3) ? null : reader.GetString(3)),
                ScopeType: "track",
                ScopeId: reader.GetInt64(0)));
        }
        return output;
    }

    public Task<PersonalGenreLock> SaveLockAsync(
        PersonalGenreLock item,
        CancellationToken cancellationToken = default)
        => SaveLockAsync(item, cancellationToken, null);

    public async Task<PersonalGenreLock> SaveLockAsync(
        PersonalGenreLock item,
        CancellationToken cancellationToken,
        WriteScope? scope)
    {
        await ValidateTaxonAsync(item.TaxonId, cancellationToken, scope);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        var now = DateTimeOffset.UtcNow;
        const string sql = """
INSERT INTO personal_genre_lock
    (track_id, taxon_id, enabled, updated_at_utc)
VALUES
    (@trackId, @taxonId, @enabled, @updatedAtUtc)
ON CONFLICT(track_id, taxon_id) DO UPDATE SET
    enabled = excluded.enabled,
    updated_at_utc = excluded.updated_at_utc;
""";
        await using var command = new SqliteCommand(sql, connection, scope?.Transaction);
        command.Parameters.AddWithValue("trackId", item.TrackId);
        command.Parameters.AddWithValue("taxonId", item.TaxonId);
        command.Parameters.AddWithValue("enabled", item.Enabled ? 1 : 0);
        command.Parameters.AddWithValue("updatedAtUtc", now.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
        return item with { UpdatedAtUtc = now, ScopeType = "track", ScopeId = item.TrackId };
    }

    public async Task DeleteLockAsync(
        long trackId,
        string taxonId,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql = """
DELETE FROM personal_genre_lock
WHERE track_id = @trackId AND taxon_id = @taxonId;
""";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("trackId", trackId);
        command.Parameters.AddWithValue("taxonId", taxonId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Every artist/album lock, for exporting a user's full preference set.</summary>
    public async Task<IReadOnlyList<PersonalGenreScopedLock>> GetAllScopedLocksAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand("""
            SELECT scope_type, scope_id, taxon_id, enabled, updated_at_utc
            FROM personal_genre_scope_lock
            ORDER BY scope_type, scope_id, taxon_id;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var output = new List<PersonalGenreScopedLock>();
        while (await reader.ReadAsync(cancellationToken))
        {
            output.Add(new PersonalGenreScopedLock(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetInt32(3) != 0,
                ParseDateTimeOffset(reader.IsDBNull(4) ? null : reader.GetString(4))));
        }
        return output;
    }

    public async Task<IReadOnlyList<PersonalGenreScopedLock>> GetScopedLocksAsync(
        string scopeType,
        long scopeId,
        CancellationToken cancellationToken = default)
    {
        var normalizedScope = NormalizeScopedLockType(scopeType);
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql = """
SELECT scope_type, scope_id, taxon_id, enabled, updated_at_utc
FROM personal_genre_scope_lock
WHERE scope_type = @scopeType AND scope_id = @scopeId
ORDER BY taxon_id;
""";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("scopeType", normalizedScope);
        command.Parameters.AddWithValue("scopeId", scopeId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var output = new List<PersonalGenreScopedLock>();
        while (await reader.ReadAsync(cancellationToken))
        {
            output.Add(new PersonalGenreScopedLock(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetInt32(3) != 0,
                ParseDateTimeOffset(reader.IsDBNull(4) ? null : reader.GetString(4))));
        }

        return output;
    }

    public Task<PersonalGenreScopedLock> SaveScopedLockAsync(
        PersonalGenreScopedLock item,
        CancellationToken cancellationToken = default)
        => SaveScopedLockAsync(item, cancellationToken, null);

    public async Task<PersonalGenreScopedLock> SaveScopedLockAsync(
        PersonalGenreScopedLock item,
        CancellationToken cancellationToken,
        WriteScope? scope)
    {
        var scopeType = NormalizeScopedLockType(item.ScopeType);
        if (item.ScopeId <= 0)
        {
            throw new ArgumentException("Scope ID must be greater than zero.", nameof(item.ScopeId));
        }

        await ValidateTaxonAsync(item.TaxonId, cancellationToken, scope);
        await ValidateScopeEntityAsync(scopeType, item.ScopeId, cancellationToken, scope);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        var now = DateTimeOffset.UtcNow;
        const string sql = """
INSERT INTO personal_genre_scope_lock
    (scope_type, scope_id, taxon_id, enabled, updated_at_utc)
VALUES
    (@scopeType, @scopeId, @taxonId, @enabled, @updatedAtUtc)
ON CONFLICT(scope_type, scope_id, taxon_id) DO UPDATE SET
    enabled = excluded.enabled,
    updated_at_utc = excluded.updated_at_utc;
""";
        await using var command = new SqliteCommand(sql, connection, scope?.Transaction);
        command.Parameters.AddWithValue("scopeType", scopeType);
        command.Parameters.AddWithValue("scopeId", item.ScopeId);
        command.Parameters.AddWithValue("taxonId", item.TaxonId);
        command.Parameters.AddWithValue("enabled", item.Enabled ? 1 : 0);
        command.Parameters.AddWithValue("updatedAtUtc", now.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
        return item with { ScopeType = scopeType, UpdatedAtUtc = now };
    }

    public async Task DeleteScopedLockAsync(
        string scopeType,
        long scopeId,
        string taxonId,
        CancellationToken cancellationToken = default)
    {
        var normalizedScope = NormalizeScopedLockType(scopeType);
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql = """
DELETE FROM personal_genre_scope_lock
WHERE scope_type = @scopeType
  AND scope_id = @scopeId
  AND taxon_id = @taxonId;
""";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("scopeType", normalizedScope);
        command.Parameters.AddWithValue("scopeId", scopeId);
        command.Parameters.AddWithValue("taxonId", taxonId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PersonalGenreLock>> GetEffectiveLocksAsync(
        long trackId,
        CancellationToken cancellationToken = default)
    {
        var scope = await GetTrackScopeAsync(trackId, cancellationToken);
        if (scope is null)
        {
            return await GetLocksAsync(trackId, cancellationToken);
        }

        var output = new List<PersonalGenreLock>();
        var artistLocks = await GetScopedLocksAsync("artist", scope.ArtistId, cancellationToken);
        var albumLocks = await GetScopedLocksAsync("album", scope.AlbumId, cancellationToken);
        var trackLocks = await GetLocksAsync(trackId, cancellationToken);

        output.AddRange(artistLocks.Select(item => new PersonalGenreLock(
            trackId,
            item.TaxonId,
            item.Enabled,
            item.UpdatedAtUtc,
            ScopeType: "artist",
            ScopeId: item.ScopeId)));
        output.AddRange(albumLocks.Select(item => new PersonalGenreLock(
            trackId,
            item.TaxonId,
            item.Enabled,
            item.UpdatedAtUtc,
            ScopeType: "album",
            ScopeId: item.ScopeId)));
        output.AddRange(trackLocks);
        return output;
    }

    public async Task<PersonalGenreTrackScope?> GetTrackScopeAsync(
        long trackId,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql = """
SELECT t.id, t.album_id, a.artist_id
FROM track t
JOIN album a ON a.id = t.album_id
WHERE t.id = @trackId
LIMIT 1;
""";
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("trackId", trackId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new PersonalGenreTrackScope(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2))
            : null;
    }

    /// <summary>
    /// Aggregates resolved per-track genre/style/mood values across the
    /// library for discovery surfaces. Returns the strongest taxa per kind
    /// with one representative album/artist for artwork and context.
    /// </summary>
    public async Task<IReadOnlyList<PersonalGenreTaxonCount>> GetTaxonCountsAsync(
        int limitPerKind = 5,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            return Array.Empty<PersonalGenreTaxonCount>();
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql = """
SELECT pgt.genres_json, pgt.styles_json, pgt.moods_json,
       a.artist_id, ar.name, a.id, a.title, a.preferred_cover_path
FROM personal_genre_track pgt
JOIN track t ON t.id = pgt.track_id
JOIN album a ON a.id = t.album_id
JOIN artist ar ON ar.id = a.artist_id
LIMIT 10000;
""";
        await using var command = new SqliteCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var counts = new Dictionary<string, PersonalGenreTaxonCount>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(cancellationToken))
        {
            var artistId = reader.GetInt64(3);
            var artistName = reader.IsDBNull(4) ? null : reader.GetString(4);
            var albumId = reader.GetInt64(5);
            var albumTitle = reader.IsDBNull(6) ? null : reader.GetString(6);
            var coverPath = reader.IsDBNull(7) ? null : reader.GetString(7);
            AddTaxa(counts, "genre", ReadJsonStringList(reader, 0), artistId, artistName, albumId, albumTitle, coverPath);
            AddTaxa(counts, "style", ReadJsonStringList(reader, 1), artistId, artistName, albumId, albumTitle, coverPath);
            AddTaxa(counts, "mood", ReadJsonStringList(reader, 2), artistId, artistName, albumId, albumTitle, coverPath);
        }

        var safeLimit = Math.Clamp(limitPerKind, 1, 25);
        return counts.Values
            .GroupBy(item => item.Kind, StringComparer.OrdinalIgnoreCase)
            .SelectMany(group => group.OrderByDescending(item => item.TrackCount).Take(safeLimit))
            .ToList();
    }

    private static List<string> ReadJsonStringList(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return new List<string>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(reader.GetString(ordinal)) ?? new List<string>();
        }
        catch (JsonException)
        {
            return new List<string>();
        }
    }

    private static void AddTaxa(
        Dictionary<string, PersonalGenreTaxonCount> counts,
        string kind,
        List<string> names,
        long artistId,
        string? artistName,
        long albumId,
        string? albumTitle,
        string? coverPath)
    {
        foreach (var name in names)
        {
            var trimmed = name?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            var key = $"{kind}|{trimmed}";
            if (counts.TryGetValue(key, out var existing))
            {
                counts[key] = string.IsNullOrWhiteSpace(existing.CoverPath) && !string.IsNullOrWhiteSpace(coverPath)
                    ? existing with { TrackCount = existing.TrackCount + 1, CoverPath = coverPath, AlbumId = albumId, AlbumTitle = albumTitle, ArtistId = artistId, ArtistName = artistName }
                    : existing with { TrackCount = existing.TrackCount + 1 };
            }
            else
            {
                counts[key] = new PersonalGenreTaxonCount(kind, trimmed, 1, artistId, artistName, albumId, albumTitle, coverPath);
            }
        }
    }

    private static void BindTrackResult(
        SqliteCommand command,
        PersonalGenreTrackResult result,
        bool includeObservations = true)
    {
        command.Parameters.AddWithValue("trackId", result.TrackId);
        command.Parameters.AddWithValue("primaryGenre", (object?)result.Resolution.PrimaryGenre ?? DBNull.Value);
        command.Parameters.AddWithValue("genresJson", JsonSerializer.Serialize(result.Resolution.Genres));
        command.Parameters.AddWithValue("stylesJson", JsonSerializer.Serialize(result.Resolution.Styles));
        command.Parameters.AddWithValue("substylesJson", JsonSerializer.Serialize(result.Resolution.Substyles));
        command.Parameters.AddWithValue("contextsJson", JsonSerializer.Serialize(result.Resolution.Contexts));
        command.Parameters.AddWithValue("scenesJson", JsonSerializer.Serialize(result.Resolution.Scenes));
        command.Parameters.AddWithValue("languagesJson", JsonSerializer.Serialize(result.Resolution.Languages));
        command.Parameters.AddWithValue("preservedJson", JsonSerializer.Serialize(result.Resolution.Preserved));
        command.Parameters.AddWithValue("classificationsJson", JsonSerializer.Serialize(result.Resolution.Classifications));
        command.Parameters.AddWithValue("decisionsJson", JsonSerializer.Serialize(result.Resolution.Decisions));
        command.Parameters.AddWithValue("appliedRuleIdsJson", JsonSerializer.Serialize(result.Resolution.AppliedRuleIds));
        if (includeObservations)
        {
            command.Parameters.AddWithValue("observationsJson", JsonSerializer.Serialize(result.Resolution.Observations));
            command.Parameters.AddWithValue("preAutotagJson", SerializeSnapshot(result.PreAutoTagSnapshot));
            command.Parameters.AddWithValue("postAutotagJson", SerializeSnapshot(result.PostAutoTagSnapshot));
        }
        command.Parameters.AddWithValue("resolverVersion", result.Resolution.ResolverVersion);
        command.Parameters.AddWithValue("resolvedAtUtc", result.ResolvedAtUtc.ToString("O", CultureInfo.InvariantCulture));
    }

    private static object SerializeSnapshot(GenreSemanticSnapshot? snapshot)
        => snapshot is null
            ? DBNull.Value
            : JsonSerializer.Serialize(snapshot.Observations);

    private static GenreSemanticSnapshot? ParseSnapshot(string? json, DateTimeOffset fallback)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return new GenreSemanticSnapshot(JsonSerializer.Deserialize<List<GenreTagObservation>>(json) ?? [], fallback);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task AppendObservationHistoryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long historyId,
        IReadOnlyList<GenreTagObservation> observations,
        CancellationToken cancellationToken)
    {
        const string sql = """
INSERT INTO personal_genre_observation_history
    (resolution_id, sequence, raw_value, input_field, origin)
VALUES
    (@resolutionId, @sequence, @rawValue, @inputField, @origin);
""";
        for (var index = 0; index < observations.Count; index++)
        {
            var item = observations[index];
            await using var command = new SqliteCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("resolutionId", historyId);
            command.Parameters.AddWithValue("sequence", index);
            command.Parameters.AddWithValue("rawValue", item.RawValue);
            command.Parameters.AddWithValue("inputField", item.InputField.ToString().ToLowerInvariant());
            command.Parameters.AddWithValue("origin", item.Origin.ToString().ToLowerInvariant());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task AppendClassificationHistoryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long historyId,
        IReadOnlyList<PersonalGenreClassification> classifications,
        CancellationToken cancellationToken)
    {
        const string sql = """
INSERT INTO personal_genre_classification_history
    (resolution_id, taxon_id, name, kind, origin_fields_json, user_locked, status)
VALUES
    (@resolutionId, @taxonId, @name, @kind, @originFieldsJson, @userLocked, @status);
""";
        foreach (var item in classifications)
        {
            await using var command = new SqliteCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("resolutionId", historyId);
            command.Parameters.AddWithValue("taxonId", item.TaxonId);
            command.Parameters.AddWithValue("name", item.Name);
            command.Parameters.AddWithValue("kind", item.Kind.ToString().ToLowerInvariant());
            command.Parameters.AddWithValue("originFieldsJson", JsonSerializer.Serialize(
                item.OriginFields.Select(field => field.ToString().ToLowerInvariant()).ToArray()));
            command.Parameters.AddWithValue("userLocked", item.UserLocked ? 1 : 0);
            command.Parameters.AddWithValue("status", item.Status);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task ValidateScopeEntityAsync(
        string scopeType,
        long scopeId,
        CancellationToken cancellationToken,
        WriteScope? scope = null)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        // The scope table is one of two fixed names, so the check is spelled out
        // per table rather than spliced from the caller's string.
        const string ArtistScopeSql = "SELECT 1 FROM artist WHERE id = @scopeId LIMIT 1;";
        const string AlbumScopeSql = "SELECT 1 FROM album WHERE id = @scopeId LIMIT 1;";
        var sql = scopeType == "artist" ? ArtistScopeSql : AlbumScopeSql;
        await using var command = new SqliteCommand(sql, connection, scope?.Transaction);
        command.Parameters.AddWithValue("scopeId", scopeId);
        if (await command.ExecuteScalarAsync(cancellationToken) is null)
        {
            throw new ArgumentException($"Unknown {scopeType} ID '{scopeId}'.", nameof(scopeId));
        }
    }

    private static string NormalizeScopedLockType(string scopeType)
    {
        var normalized = (scopeType ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "artist" => "artist",
            "album" => "album",
            _ => throw new ArgumentException("Scoped Personal Genre locks support only 'artist' or 'album'.", nameof(scopeType))
        };
    }

    private static DateTimeOffset? ParseDateTimeOffset(string? value)
        => DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed)
            ? parsed
            : null;

    public async Task DeleteMappingAsync(long id, CancellationToken cancellationToken = default)
        => await DeleteDecisionAsync(id, cancellationToken);

    public async Task DeleteRuleAsync(long id, CancellationToken cancellationToken = default)
        => await DeleteDecisionAsync(id, cancellationToken);

    private async Task DeleteByIdAsync(string table, long id, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var sql = table switch
        {
            "personal_genre_decision" => "DELETE FROM personal_genre_decision WHERE id = @id;",
            // The legacy tables are never written now; these two cases remain so a
            // direct delete against an old row still removes it if a caller held
            // a pre-migration id.
            "personal_genre_mapping" => "DELETE FROM personal_genre_mapping WHERE id = @id;",
            "personal_genre_rule" => "DELETE FROM personal_genre_rule WHERE id = @id;",
            _ => throw new InvalidOperationException("Unsupported Personal Genre table.")
        };
        await using var command = new SqliteCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaReady)
        {
            return;
        }

        await _schemaGate.WaitAsync(cancellationToken);
        try
        {
            if (_schemaReady)
            {
                return;
            }

            await using var connection = await OpenAsync(cancellationToken);
            const string sql = """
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
-- Genre normalization is owned here rather than in the general application
-- settings. The alias rules and block list are stored as JSON rather than in
-- child tables because they are a single editable preference that is read and
-- written as a unit, and because their shape is user data that must survive
-- untouched through a migration.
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
    vocabulary_edits_json TEXT NULL,
    -- User-created values that extend the shipped closed vocabularies. NULL means
    -- the user never added one; an empty list would mean they removed them all.
    controlled_vocabulary_json TEXT NULL,
    -- NULL means "never configured": the shipped / \ & separators stay in force.
    -- An explicit list can add ":" without changing older profiles.
    composite_separators_json TEXT NULL,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);
INSERT OR IGNORE INTO personal_genre_settings (id) VALUES (1);

-- Variants the user's files showed for a genre they opted into learning. These
-- are proposals only: accepting one writes a taxonomy alias, so the taxonomy
-- remains the single source of truth. A rejected value stays rejected rather
-- than being proposed again on every run.
CREATE TABLE IF NOT EXISTS personal_genre_learned_variant (
    raw_value TEXT NOT NULL,
    taxon_id TEXT NOT NULL,
    occurrences INTEGER NOT NULL DEFAULT 1,
    fields_json TEXT NULL,
    first_seen_utc TEXT NULL,
    last_seen_utc TEXT NULL,
    status TEXT NOT NULL DEFAULT 'pending',
    PRIMARY KEY (raw_value, taxon_id)
);

-- Advanced composite normalization proposals. The signature is the canonical
-- set of target ids, so separator variants collapse to one review row.
CREATE TABLE IF NOT EXISTS personal_genre_composite_proposal (
    signature TEXT NOT NULL PRIMARY KEY,
    raw_value TEXT NOT NULL,
    parts_json TEXT NOT NULL,
    source_values_json TEXT NULL,
    occurrences INTEGER NOT NULL DEFAULT 1,
    fields_json TEXT NULL,
    first_seen_utc TEXT NULL,
    last_seen_utc TEXT NULL,
    status TEXT NOT NULL DEFAULT 'pending',
    -- Older rows read as combined; unknown terms have no split parts.
    kind TEXT NOT NULL DEFAULT 'combined',
    -- Per-component outcomes of an approved split review. Older rows read as empty.
    component_decisions_json TEXT NOT NULL DEFAULT '[]'
);

-- Records that the one-time move of genre normalization out of the general
-- application settings has already happened. Without this a later change made
-- here would be reverted on every startup by a fresh import of the old values.
CREATE TABLE IF NOT EXISTS personal_genre_migration (
    name TEXT NOT NULL PRIMARY KEY,
    applied_at_utc TEXT NOT NULL,
    detail TEXT
);

-- File-source architecture. The audio file is the only semantic input now, so a
-- snapshot records observed values and the field each was read from. `order`
-- preserves the position within its field; `origin` distinguishes a value the
-- AutoTag platforms wrote from one that was already in the file and survived.
--
-- weight/authority_cap are retained from the provider era and are no longer
-- written: a file tag has no authority to accumulate.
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
    -- Nullable on purpose, for the same reason genre_tag_block_list_json is: NULL
    -- means "unscoped", which is how every universal term and every term created
    -- before regions existed is expressed. A default of '[]' would be equivalent
    -- for reading, but NULL keeps "never classified by region" distinguishable from
    -- an explicitly emptied selection.
    regions_json TEXT NULL,
    created_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);
CREATE INDEX IF NOT EXISTS idx_personal_genre_taxon_kind_name
    ON personal_genre_taxon (kind, name COLLATE NOCASE);

-- A tag mapping answers "when this value is found in a file, how should it be
-- read?". `input_field` scopes the mapping to one file field (genre/style/
-- substyle/context/scene/language) or is NULL to match any field. It replaces
-- the provider `source` column, which is meaningless once the file is the input.
CREATE TABLE IF NOT EXISTS personal_genre_mapping (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    match_value TEXT NOT NULL,
    target_taxon_id TEXT NOT NULL,
    input_field TEXT,
    priority INTEGER NOT NULL DEFAULT 100,
    enabled INTEGER NOT NULL DEFAULT 1,
    action TEXT NOT NULL DEFAULT 'map',
    created_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);
-- The mapping and rule indexes are created in MigrateSchemaAsync instead of
-- here: they reference input_field, which a provider-era table does not have
-- until that migration adds it.

CREATE TABLE IF NOT EXISTS personal_genre_rule (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    match_value TEXT NOT NULL,
    target_taxon_id TEXT NOT NULL,
    input_field TEXT,
    priority INTEGER NOT NULL DEFAULT 1000,
    enabled INTEGER NOT NULL DEFAULT 1,
    created_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

-- The unified Style Construction decision table. A tag mapping and a user rule
-- are one instruction with an action and a priority now; origin_kind is storage
-- provenance for the compatibility endpoints and is never read by resolution.
-- The legacy tables above stay in place so a profile created before this change
-- can be migrated once, and so an older build can still read its own rows.
CREATE TABLE IF NOT EXISTS personal_genre_decision (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    source_value TEXT NOT NULL,
    -- Ignore and Ambiguous are decisions about the value and have no target.
    target_taxon_id TEXT NULL,
    input_field TEXT,
    priority INTEGER NOT NULL DEFAULT 100,
    enabled INTEGER NOT NULL DEFAULT 1,
    action TEXT NOT NULL DEFAULT 'map',
    origin_kind TEXT NOT NULL DEFAULT 'mapping',
    created_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at_utc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);
CREATE INDEX IF NOT EXISTS idx_personal_genre_decision_match
    ON personal_genre_decision (source_value, input_field, enabled, priority DESC);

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

-- `preserved_json` holds values the taxonomy does not know. They are kept
-- verbatim, are not classified, and are written back to the field they came
-- from so personal tagging survives the round trip.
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

-- One row per value that was read out of the file, in the order it appeared.
-- `input_field` is the tag it was read from; `origin` records whether a platform
-- wrote it or it was already present.
CREATE TABLE IF NOT EXISTS personal_genre_observation_history (
    resolution_id BIGINT NOT NULL REFERENCES personal_genre_resolution_history(id) ON DELETE CASCADE,
    sequence INTEGER NOT NULL,
    raw_value TEXT NOT NULL,
    input_field TEXT NOT NULL,
    origin TEXT NOT NULL DEFAULT 'post_platform',
    PRIMARY KEY (resolution_id, sequence)
);

-- `origin_fields_json` records which file fields a classification was seen in,
-- which is what makes a field correction auditable. `confidence` and
-- `sources_json` are provider-era columns: they stay in place so existing
-- history is not destroyed, and nothing writes them any more. A NOT NULL
-- flag left on those columns is relaxed by the migration below.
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

""";
            await using var command = new SqliteCommand(sql, connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
            await MigrateSchemaAsync(connection, cancellationToken);
            await MigrateStyleConstructionDecisionsAsync(connection, cancellationToken);
            _schemaReady = true;
        }
        finally
        {
            _schemaGate.Release();
        }
    }

    /// <summary>
    /// Brings a database created by the earlier provider-based Genre Intelligence
    /// up to the file-source schema.
    ///
    /// The obsolete columns (provider <c>source</c>, <c>weight</c>,
    /// <c>authority_cap</c>, <c>confidence</c>, <c>sources_json</c>,
    /// <c>evidence_state</c>) are left in place. Dropping them would discard the
    /// record of what past resolutions believed. Nothing writes them any more.
    /// A provider-era NOT NULL flag with no default still rejects the current
    /// insert, so those flags are relaxed. Existing values are copied. A missing
    /// confidence stays missing; it is not replaced with a made-up score.
    ///
    /// Existing rows are preserved: the old evidence JSON is migrated into the
    /// snapshot table as a <c>legacy</c> stage so an interrupted run can still be
    /// read, and the settings flag is carried across so a user who had provider
    /// fallback enabled keeps the equivalent non-destructive behaviour.
    /// </summary>
    private static async Task MigrateSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await AddColumnIfMissingAsync(connection, "personal_genre_mapping", "input_field", "TEXT", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_rule", "input_field", "TEXT", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_settings", "preserve_unmapped_tags", "INTEGER NOT NULL DEFAULT 1", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_track", "preserved_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_track", "observations_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_track", "pre_autotag_json", "TEXT", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_track", "post_autotag_json", "TEXT", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_resolution_history", "preserved_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_classification_history", "origin_fields_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await SqliteSchemaUtils.RelaxObsoleteClassificationHistoryConstraintsAsync(connection, cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_observation_history", "origin", "TEXT NOT NULL DEFAULT 'post_platform'", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_settings", "normalize_genre_tags", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_settings", "genre_tag_alias_rules_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        // Added with no default on purpose. An existing row then reads as NULL,
        // which is the "never configured" state the migration expects to find, and
        // which is distinguishable from a user who deliberately emptied the list.
        // A default of '[]' here would collapse those two states into one.
        await AddColumnIfMissingAsync(connection, "personal_genre_settings", "genre_tag_block_list_json", "TEXT", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_settings", "vocabulary_edits_json", "TEXT", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_settings", "controlled_vocabulary_json", "TEXT", cancellationToken);
        // Regional organization is additive metadata. An existing row reads as NULL,
        // which is unscoped, so no user-created term is hidden by this change and no
        // existing row has to be rewritten.
        await AddColumnIfMissingAsync(connection, "personal_genre_taxon", "regions_json", "TEXT", cancellationToken);
        // Existing combined rows keep their identity; unknown rows use a separate
        // signature prefix and never invent split parts.
        await AddColumnIfMissingAsync(connection, "personal_genre_composite_proposal", "kind",
            "TEXT NOT NULL DEFAULT 'combined'", cancellationToken);
        // Additive review state. A NULL separators column is the never-configured
        // state; an empty decision list is a row decided before this column existed.
        await AddColumnIfMissingAsync(connection, "personal_genre_settings", "composite_separators_json",
            "TEXT", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_composite_proposal", "component_decisions_json",
            "TEXT NOT NULL DEFAULT '[]'", cancellationToken);

        // Very old build databases can be missing columns that later reads treat as
        // present. Add them here so opening such a database cannot fail the decision
        // migration or lose a decision trail written by an older version.
        await AddColumnIfMissingAsync(connection, "personal_genre_mapping", "action", "TEXT", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_autotag", "resolution_json", "TEXT", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_autotag", "write_status", "TEXT", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_autotag", "resolved_at_utc", "TEXT", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_track", "scenes_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_track", "languages_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_track", "classifications_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_track", "decisions_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);
        await AddColumnIfMissingAsync(connection, "personal_genre_resolution_history", "decisions_json", "TEXT NOT NULL DEFAULT '[]'", cancellationToken);

        // Only once the columns exist, so these cannot fail against a
        // provider-era table.
        await using (var command = new SqliteCommand("""
CREATE INDEX IF NOT EXISTS idx_personal_genre_mapping_match
    ON personal_genre_mapping (match_value, input_field, enabled, priority DESC);
CREATE INDEX IF NOT EXISTS idx_personal_genre_rule_match
    ON personal_genre_rule (match_value, input_field, enabled, priority DESC);
""", connection))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        // A user who had unknown-provider-value preservation enabled keeps it: it
        // is the same intent, expressed without a provider.
        // `preserve_unmapped_tags` is added with DEFAULT 1, so a genuine "off"
        // and a never-set row are indistinguishable. Overwriting from the legacy
        // flag on every start would make the new setting impossible to turn off.
        // Carry across only while the new column still holds its default and the
        // user had explicitly disabled the old behaviour; afterwards the new
        // column is authoritative.
        await using (var command = new SqliteCommand(
            """
UPDATE personal_genre_settings
SET preserve_unmapped_tags = preserve_provider_fallback
WHERE preserve_unmapped_tags = 1 AND preserve_provider_fallback = 0;
""",
            connection))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        // An in-flight run from the provider era still has its evidence under the
        // old column. Keep it readable as a legacy snapshot instead of dropping a
        // checkpoint a resumed run may still need.
        await using (var command = new SqliteCommand(
            """
INSERT OR IGNORE INTO personal_genre_snapshot (job_id, file_path, stage, snapshot_json, track_id, read_at_utc)
SELECT job_id, file_path, 'legacy', evidence_json, track_id, COALESCE(resolved_at_utc, CURRENT_TIMESTAMP)
FROM personal_genre_autotag
WHERE evidence_json IS NOT NULL AND evidence_json <> '[]';
""",
            connection))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Moves the existing tag mappings and user rules into the decision table
    /// once. The legacy rows are left untouched: they are the record of what the
    /// user had, and the migration marker makes sure they are never re-read after
    /// this pass.
    /// </summary>
    private static async Task MigrateStyleConstructionDecisionsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using (var marker = new SqliteCommand(
            "SELECT 1 FROM personal_genre_migration WHERE name = @name LIMIT 1;", connection))
        {
            marker.Parameters.AddWithValue("name", DecisionMigrationName);
            if (await marker.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return;
            }
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var mappings = new List<PersonalGenreDecision>();
            await using (var read = new SqliteCommand(
                """
                SELECT id, match_value, target_taxon_id, input_field, priority, enabled, action
                FROM personal_genre_mapping
                ORDER BY id;
                """, connection, transaction))
            {
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    mappings.Add(new PersonalGenreDecision(
                        reader.GetInt64(0),
                        reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        TryParseInputField(reader.IsDBNull(3) ? null : reader.GetString(3)),
                        reader.GetInt32(4),
                        reader.GetInt32(5) != 0,
                        ParseMappingAction(reader.IsDBNull(6) ? "map" : reader.GetString(6)),
                        "mapping"));
                }
            }

            var rules = new List<PersonalGenreDecision>();
            await using (var read = new SqliteCommand(
                """
                SELECT id, match_value, target_taxon_id, input_field, priority, enabled
                FROM personal_genre_rule
                ORDER BY id;
                """, connection, transaction))
            {
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    rules.Add(new PersonalGenreDecision(
                        reader.GetInt64(0),
                        reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        TryParseInputField(reader.IsDBNull(3) ? null : reader.GetString(3)),
                        reader.GetInt32(4),
                        reader.GetInt32(5) != 0,
                        PersonalGenreMappingAction.Map,
                        "rule"));
                }
            }

            // Mapping ids are safe to keep. Rule ids are offset past the highest
            // mapping id so the two id spaces cannot collide in one table; the
            // offset is derived from stored data, never from insertion order, so a
            // second run produces the same result. Where there are no mappings,
            // a rule keeps its original id (including the id reported in an
            // existing resolution's AppliedRuleIds).
            var idOffset = mappings.Count == 0 ? 0L : mappings.Max(item => item.Id);
            await using (var insert = new SqliteCommand(
                """
                INSERT OR IGNORE INTO personal_genre_decision
                    (id, source_value, target_taxon_id, input_field, priority, enabled, action, origin_kind,
                     created_at_utc, updated_at_utc)
                VALUES
                    (@id, @sourceValue, @targetTaxonId, @inputField, @priority, @enabled, @action, @origin,
                     @now, @now);
                """, connection, transaction))
            {
                var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                insert.Parameters.Add("id", SqliteType.Integer);
                insert.Parameters.AddWithValue("sourceValue", string.Empty);
                insert.Parameters.Add("targetTaxonId", SqliteType.Text);
                insert.Parameters.Add("inputField", SqliteType.Text);
                insert.Parameters.Add("priority", SqliteType.Integer);
                insert.Parameters.Add("enabled", SqliteType.Integer);
                insert.Parameters.AddWithValue("action", "map");
                insert.Parameters.AddWithValue("origin", "mapping");
                insert.Parameters.AddWithValue("now", now);

                foreach (var mapping in mappings)
                {
                    BindMigrationDecision(insert, mapping, mapping.Id, now);
                    await insert.ExecuteNonQueryAsync(cancellationToken);
                }

                insert.Parameters["origin"].Value = "rule";
                foreach (var rule in rules)
                {
                    BindMigrationDecision(insert, rule, idOffset + rule.Id, now);
                    await insert.ExecuteNonQueryAsync(cancellationToken);
                }
            }

            await using (var mark = new SqliteCommand(
                """
                INSERT INTO personal_genre_migration (name, applied_at_utc, detail)
                VALUES (@name, @appliedAt, @detail)
                ON CONFLICT(name) DO NOTHING;
                """, connection, transaction))
            {
                mark.Parameters.AddWithValue("name", DecisionMigrationName);
                mark.Parameters.AddWithValue("appliedAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                mark.Parameters.AddWithValue("detail", $"mappings={mappings.Count};rules={rules.Count}");
                await mark.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private static void BindMigrationDecision(
        SqliteCommand command,
        PersonalGenreDecision decision,
        long id,
        string now)
    {
        command.Parameters["id"].Value = id;
        command.Parameters["sourceValue"].Value = decision.SourceValue;
        command.Parameters["targetTaxonId"].Value = (object?)decision.TargetTaxonId ?? DBNull.Value;
        command.Parameters["inputField"].Value =
            (object?)decision.InputField?.ToString().ToLowerInvariant() ?? DBNull.Value;
        command.Parameters["priority"].Value = decision.Priority;
        command.Parameters["enabled"].Value = decision.Enabled ? 1 : 0;
        command.Parameters["action"].Value = decision.Action.ToString().ToLowerInvariant();
        command.Parameters["now"].Value = now;
    }

    private static async Task AddColumnIfMissingAsync(
        SqliteConnection connection,
        string table,
        string column,
        string definition,
        CancellationToken cancellationToken)
        // The read-then-ALTER ordering this helper used to spell out is handled
        // inside SqliteSchemaUtils (it probes through the parameterized
        // pragma_table_info form and validates both identifiers before altering).
        => await SqliteSchemaUtils.EnsureColumnAsync(connection, table, column, definition, cancellationToken);

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            throw new InvalidOperationException("Library database connection is not configured.");
        }

        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var pragma = new SqliteCommand("PRAGMA foreign_keys = ON;", connection);
        await pragma.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    /// <summary>
    /// Rejects a custom taxon that would take a lookup key another taxon already owns.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The invariant is one normalized lookup key to exactly one semantic taxon,
    /// across the whole merged taxonomy. A value is matched by dropping punctuation and
    /// lowercasing, so "Thai Trap", "thai-trap" and "Thai-Trap" are one key, and a
    /// second taxon claiming any of them would make classification depend on precedence
    /// rather than on meaning.
    /// </para>
    /// <para>
    /// This is deliberately not settled at runtime by letting a custom term win. Two
    /// taxa answering to one value is a corrupted namespace, not a preference. The
    /// supported way to say something different about a value is a user rule, a mapping
    /// or a lock, each of which leaves the vocabulary itself intact.
    /// </para>
    /// <para>
    /// The protected side is the merged catalog, not the original built-in array.
    /// Checking only the built-ins would leave every researched term shadowable, which
    /// is the same blind spot that once made a guard read as if it were universal.
    /// </para>
    /// </remarks>
    private async Task ValidateCustomTaxonLookupAsync(
        PersonalGenreTaxon taxon,
        CancellationToken cancellationToken,
        WriteScope? scope = null)
    {
        var candidates = LookupKeys(taxon);

        // A key already owned by the shared, read-only vocabulary. This is the
        // authoritative side of the invariant: the user cannot redefine what any term
        // DeezSpoTag ships means.
        foreach (var (key, owner) in ProtectedLookupKeys.Value)
        {
            if (candidates.TryGetValue(key, out var protectedValue))
            {
                ThrowCollision(protectedValue, owner, taxon.Id, "protected");
            }
        }

        // And a key another of the user's own taxa already owns. The taxon being
        // edited is skipped, so renaming, re-parenting and editing aliases remain
        // ordinary operations instead of colliding with the taxon's own previous state.
        // When the caller has an open write scope, validation must read through
        // that same transaction. A separate connection only sees committed data,
        // so two terms added in one import transaction would both pass here and
        // commit as an ambiguous label.
        var existing = await GetCustomTaxaAsync(cancellationToken, scope);
        foreach (var other in existing.Where(item =>
            !string.Equals(item.Id, taxon.Id, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var (key, owner) in LookupKeys(other))
            {
                if (candidates.TryGetValue(key, out var customValue))
                {
                    ThrowCollision(customValue, other, taxon.Id, "custom");
                }
            }
        }
    }

    /// <summary>
    /// The lookup keys of the read-only vocabulary, computed once.
    /// </summary>
    private static readonly Lazy<Dictionary<string, PersonalGenreTaxon>> ProtectedLookupKeys =
        new(() => PersonalGenreCatalog.Default.Taxa
            .SelectMany(taxon => LookupKeys(taxon).Keys
                .Select(key => new KeyValuePair<string, PersonalGenreTaxon>(key, taxon)))
            .GroupBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.Ordinal));

    /// <summary>
    /// The lookup keys a taxon answers to: its id, its display name and every alias,
    /// mapped to the value as the user would have typed it.
    /// </summary>
    private static Dictionary<string, string> LookupKeys(PersonalGenreTaxon taxon)
        => new[] { taxon.Id, taxon.Name }
            .Concat(taxon.Aliases ?? Array.Empty<string>())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => new
            {
                Key = PersonalGenreTaxonomy.Normalize(value),
                Value = value.Trim()
            })
            .Where(pair => pair.Key.Length > 0)
            .GroupBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.Ordinal);

    private static void ThrowCollision(
        string proposedValue,
        PersonalGenreTaxon existing,
        string proposedId,
        string existingKind)
    {
        throw new ArgumentException(
            $"A taxonomy term already resolves from '{proposedValue}': {existing.Name}. "
            + $"Custom taxon '{proposedId}' would share its lookup key with the {existingKind} term "
            + $"'{existing.Id}'. "
            + "Use a mapping, a user rule or a lock for an intentional override.",
            nameof(existing));
    }

    /// <summary>
    /// Whether an id belongs to a vocabulary term DeezSpoTag ships.
    /// </summary>
    /// <remarks>
    /// This deliberately asks the merged catalog rather than
    /// <see cref="PersonalGenreTaxonomy"/>. The built-in array alone knows only the
    /// original 156 terms, so a guard written against it would treat a researched term
    /// such as "rap" as unknown and let a user-defined term silently shadow it.
    /// Everything the user did not create must be refused, whichever vocabulary it came
    /// from.
    /// </remarks>
    private static bool IsShippedTaxonId(string? taxonId)
        => !string.IsNullOrWhiteSpace(taxonId)
           && PersonalGenreCatalog.Default.TryGetById(taxonId.Trim(), out _);

    private async Task ValidateTaxonAsync(
        string taxonId,
        CancellationToken cancellationToken,
        WriteScope? scope = null)
    {
        var normalized = taxonId?.Trim() ?? string.Empty;
        if (IsShippedTaxonId(normalized))
        {
            return;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        const string sql = """
SELECT 1
FROM personal_genre_taxon
WHERE lower(id) = lower(@id)
LIMIT 1;
""";
        await using var command = new SqliteCommand(sql, connection, scope?.Transaction);
        command.Parameters.AddWithValue("id", normalized);
        var exists = await command.ExecuteScalarAsync(cancellationToken);
        if (exists is null)
        {
            throw new ArgumentException($"Unknown Personal Genre taxon '{taxonId}'.", nameof(taxonId));
        }
    }

    private static string NormalizeCustomTaxonId(string? taxonId)
    {
        var value = taxonId?.Trim().ToLowerInvariant() ?? string.Empty;
        if (value.Length == 0
            || value.Any(character => !char.IsLetterOrDigit(character) && character is not '-' and not '_'))
        {
            throw new ArgumentException(
                "Custom taxon ID must contain only letters, numbers, hyphens, or underscores.",
                nameof(taxonId));
        }

        return value;
    }

    private static PersonalGenreTaxonKind ParseTaxonKind(string value)
        => value.Trim().ToLowerInvariant() switch
        {
            "genre" => PersonalGenreTaxonKind.Genre,
            "style" => PersonalGenreTaxonKind.Style,
            // Legacy rows used Substyle for musical sub-genre. That is Style.
            "substyle" => PersonalGenreTaxonKind.Style,
            "context" => PersonalGenreTaxonKind.Context,
            "scene" => PersonalGenreTaxonKind.Scene,
            "language" => PersonalGenreTaxonKind.Language,
            _ => throw new InvalidOperationException($"Unknown Personal Genre taxon kind '{value}'.")
        };

    private static string RequireValue(string value, string parameterName)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("Value cannot be empty.", parameterName);
        }

        return trimmed;
    }

    private static void BindDecision(SqliteCommand command, PersonalGenreDecision decision)
    {
        command.Parameters.AddWithValue("sourceValue", decision.SourceValue);
        command.Parameters.AddWithValue("targetTaxonId", (object?)decision.TargetTaxonId ?? DBNull.Value);
        command.Parameters.AddWithValue("inputField", (object?)decision.InputField?.ToString().ToLowerInvariant() ?? DBNull.Value);
        command.Parameters.AddWithValue("priority", decision.Priority);
        command.Parameters.AddWithValue("enabled", decision.Enabled ? 1 : 0);
        command.Parameters.AddWithValue("action", decision.Action.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("origin",
            string.Equals(decision.Origin, "rule", StringComparison.Ordinal) ? "rule" : "mapping");
    }

    /// <summary>
    /// Proposed spelling variants, optionally narrowed to one status.
    /// </summary>
    public async Task<IReadOnlyList<PersonalGenreLearnedVariant>> GetLearnedVariantsAsync(
        string? status = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var sql = """
            SELECT raw_value, taxon_id, occurrences, fields_json, first_seen_utc, last_seen_utc, status
            FROM personal_genre_learned_variant
            """ + (status is null ? " ORDER BY raw_value;" : " WHERE status = @status ORDER BY raw_value;");
        await using var command = new SqliteCommand(sql, connection);
        if (status is not null)
        {
            command.Parameters.AddWithValue("status", status);
        }

        var results = new List<PersonalGenreLearnedVariant>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var now = DateTimeOffset.UtcNow;
            results.Add(new PersonalGenreLearnedVariant(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.IsDBNull(3) ? null : ParseStringList(reader.GetString(3)),
                reader.IsDBNull(4) ? null : DateTimeOffset.TryParse(reader.GetString(4), out var first) ? first : now,
                reader.IsDBNull(5) ? null : DateTimeOffset.TryParse(reader.GetString(5), out var last) ? last : now,
                reader.GetString(6)));
        }

        return results;
    }

    /// <summary>
    /// Records, or counts again, a variant observed in the user's files. A value the
    /// user rejected is never re-opened by a later run.
    /// </summary>
    public Task UpsertLearnedVariantAsync(
        PersonalGenreLearnedVariant variant,
        CancellationToken cancellationToken = default)
        => UpsertLearnedVariantAsync(variant, cancellationToken, null);

    public async Task UpsertLearnedVariantAsync(
        PersonalGenreLearnedVariant variant,
        CancellationToken cancellationToken,
        WriteScope? scope)
    {
        await EnsureSchemaAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        await using var command = new SqliteCommand(
            """
            INSERT INTO personal_genre_learned_variant
                (raw_value, taxon_id, occurrences, fields_json, first_seen_utc, last_seen_utc, status)
            VALUES
                (@rawValue, @taxonId, @occurrences, @fieldsJson, @now, @now, @status)
            ON CONFLICT(raw_value, taxon_id) DO UPDATE SET
                occurrences = CASE
                    WHEN personal_genre_learned_variant.status = 'rejected'
                    THEN personal_genre_learned_variant.occurrences
                    ELSE personal_genre_learned_variant.occurrences + 1 END,
                fields_json = excluded.fields_json,
                last_seen_utc = excluded.last_seen_utc;
            """,
            connection, scope?.Transaction);
        command.Parameters.AddWithValue("rawValue", variant.RawValue);
        command.Parameters.AddWithValue("taxonId", variant.TargetTaxonId);
        command.Parameters.AddWithValue("occurrences", Math.Max(1, variant.Occurrences));
        command.Parameters.AddWithValue("status", string.IsNullOrWhiteSpace(variant.Status) ? "pending" : variant.Status);
        command.Parameters.AddWithValue("fieldsJson", JsonSerializer.Serialize(variant.Fields ?? []));
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Accepting or rejecting a proposal is a one-way decision.</summary>
    public async Task<bool> SetLearnedVariantStatusAsync(
        string rawValue,
        string taxonId,
        string status,
        CancellationToken cancellationToken = default)
    {
        if (status is not ("accepted" or "rejected"))
        {
            return false;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand(
            """
            UPDATE personal_genre_learned_variant
            SET status = @status, last_seen_utc = @now
            WHERE raw_value = @rawValue AND taxon_id = @taxonId;
            """,
            connection);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("rawValue", rawValue);
        command.Parameters.AddWithValue("taxonId", taxonId);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<IReadOnlyList<PersonalGenreCompositeProposal>> GetCompositeProposalsAsync(
        string? status = null,
        CancellationToken cancellationToken = default, WriteScope? scope = null)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        var sql = """
            SELECT signature, raw_value, parts_json, source_values_json, occurrences,
                   fields_json, first_seen_utc, last_seen_utc, status, kind,
                   component_decisions_json
            FROM personal_genre_composite_proposal
            """ + (status is null ? " ORDER BY raw_value;" : " WHERE status = @status ORDER BY raw_value;");
        await using var command = new SqliteCommand(sql, connection, scope?.Transaction);
        if (status is not null)
        {
            command.Parameters.AddWithValue("status", status);
        }

        var results = new List<PersonalGenreCompositeProposal>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new PersonalGenreCompositeProposal(
                reader.GetString(0),
                reader.GetString(1),
                ParseStringList(reader.GetString(2)),
                reader.GetInt32(4),
                reader.IsDBNull(5) ? null : ParseStringList(reader.GetString(5)),
                reader.IsDBNull(6) ? null : DateTimeOffset.TryParse(reader.GetString(6), out var first) ? first : null,
                reader.IsDBNull(7) ? null : DateTimeOffset.TryParse(reader.GetString(7), out var last) ? last : null,
                reader.GetString(8),
                reader.IsDBNull(3) ? null : ParseStringList(reader.GetString(3)),
                reader.IsDBNull(9) ? "combined" : reader.GetString(9),
                reader.IsDBNull(10) ? null : ParseComponentDecisions(reader.GetString(10))));
        }

        return results;
    }

    public Task UpsertCompositeProposalAsync(
        PersonalGenreCompositeProposal proposal,
        CancellationToken cancellationToken = default)
        => UpsertCompositeProposalAsync(proposal, cancellationToken, null);

    public async Task UpsertCompositeProposalAsync(
        PersonalGenreCompositeProposal proposal,
        CancellationToken cancellationToken,
        WriteScope? scope)
    {
        await EnsureSchemaAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;

        var sourceValues = new List<string> { proposal.RawValue };
        sourceValues.AddRange(proposal.SourceValues ?? []);
        var fields = new List<string>(proposal.Fields ?? []);
        await using (var read = new SqliteCommand(
            "SELECT source_values_json, fields_json FROM personal_genre_composite_proposal WHERE signature = @signature;",
            connection, scope?.Transaction))
        {
            read.Parameters.AddWithValue("signature", proposal.Signature);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                if (!reader.IsDBNull(0)) sourceValues.AddRange(ParseStringList(reader.GetString(0)));
                if (!reader.IsDBNull(1)) fields.AddRange(ParseStringList(reader.GetString(1)));
            }
        }
        // Keep spelling variants (including case variants) as separate source values;
        // they are evidence of what the user's files actually contained.
        var distinctSources = sourceValues
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var distinctFields = fields
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        await using var command = new SqliteCommand(
            """
            INSERT INTO personal_genre_composite_proposal
                (signature, raw_value, parts_json, source_values_json, occurrences, fields_json, first_seen_utc, last_seen_utc, status, kind, component_decisions_json)
            VALUES
                (@signature, @rawValue, @partsJson, @sourceValuesJson, @occurrences, @fieldsJson, @now, @now, @status, @kind, @decisionsJson)
            ON CONFLICT(signature) DO UPDATE SET
                occurrences = personal_genre_composite_proposal.occurrences + @occurrences,
                source_values_json = excluded.source_values_json,
                fields_json = excluded.fields_json,
                last_seen_utc = excluded.last_seen_utc;
            """,
            connection, scope?.Transaction);
        command.Parameters.AddWithValue("signature", proposal.Signature);
        command.Parameters.AddWithValue("occurrences", Math.Max(1, proposal.Occurrences));
        command.Parameters.AddWithValue("status", string.IsNullOrWhiteSpace(proposal.Status) ? "pending" : proposal.Status);
        command.Parameters.AddWithValue("rawValue", proposal.RawValue);
        command.Parameters.AddWithValue("partsJson", JsonSerializer.Serialize(proposal.Parts));
        command.Parameters.AddWithValue("sourceValuesJson", JsonSerializer.Serialize(distinctSources));
        command.Parameters.AddWithValue("fieldsJson", JsonSerializer.Serialize(distinctFields));
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("kind", string.IsNullOrWhiteSpace(proposal.Kind)
            ? "combined" : proposal.Kind);
        // An observation never rewrites a decision already recorded for the row.
        command.Parameters.AddWithValue("decisionsJson",
            JsonSerializer.Serialize(proposal.ComponentDecisions ?? []));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> IsCompositeProposalSuppressedAsync(
        string signature,
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand(
            """
            SELECT 1 FROM personal_genre_composite_proposal
            WHERE signature = @signature AND status IN ('accepted', 'kept', 'ignored', 'blocked')
            LIMIT 1;
            """,
            connection);
        command.Parameters.AddWithValue("signature", signature);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    public async Task<bool> SetCompositeProposalStatusAsync(
        string signature,
        string status,
        CancellationToken cancellationToken = default,
        WriteScope? scope = null)
    {
        if (status is not ("accepted" or "kept" or "ignored" or "blocked"))
        {
            return false;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        await using var command = new SqliteCommand(
            """
            UPDATE personal_genre_composite_proposal
            SET status = @status, last_seen_utc = @now
            WHERE signature = @signature AND status = 'pending';
            """,
            connection, scope?.Transaction);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("signature", signature);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>
    /// Records the outcome of a component review together with the proposal status,
    /// in the caller's write scope. The row must still be pending, so a concurrent
    /// tab cannot overwrite a decision already made.
    /// </summary>
    public async Task<bool> SetCompositeProposalOutcomeAsync(
        string signature,
        string status,
        IReadOnlyList<PersonalGenreComponentDecision> decisions,
        CancellationToken cancellationToken = default,
        WriteScope? scope = null)
    {
        if (status is not ("accepted" or "kept" or "ignored" or "blocked"))
        {
            return false;
        }

        await EnsureSchemaAsync(cancellationToken);
        await using var ownedConnection = scope is null ? await OpenAsync(cancellationToken) : null;
        var connection = scope?.Connection ?? ownedConnection!;
        await using var command = new SqliteCommand(
            """
            UPDATE personal_genre_composite_proposal
            SET status = @status, component_decisions_json = @decisions, last_seen_utc = @now
            WHERE signature = @signature AND status = 'pending';
            """,
            connection, scope?.Transaction);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("decisions", JsonSerializer.Serialize(decisions));
        command.Parameters.AddWithValue("now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("signature", signature);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static IReadOnlyList<PersonalGenreComponentDecision> ParseComponentDecisions(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<PersonalGenreComponentDecision>>(
                json, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Reopens a proposal whose Block decision was later removed from the blocklist,
    /// so the next observation can be reviewed again. A different disposition is
    /// never reopened by this method.
    /// </summary>
    public async Task<bool> ReopenBlockedProposalAsync(
        string signature, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqliteCommand(
            """
            UPDATE personal_genre_composite_proposal
            SET status = 'pending'
            WHERE signature = @signature AND status = 'blocked';
            """, connection);
        command.Parameters.AddWithValue("signature", signature);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>
    /// Reads a stored input-field filter. A value left over from a provider-era
    /// row (a source name such as "audiomack") is not a file field, so it is
    /// discarded and the row becomes unconditional rather than silently never
    /// matching.
    /// </summary>
    private static PersonalGenreTaxonKind? TryParseInputField(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? null
            : Enum.TryParse<PersonalGenreTaxonKind>(value.Trim(), ignoreCase: true, out var parsed)
                ? parsed
                : null;

    private static IReadOnlyList<string> ParseStringList(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, StoredJsonOptions) ?? [];
        }
        catch (JsonException)
        {
            // One malformed legacy value must not make the whole settings load fail.
            return [];
        }
    }

    private static VocabularyEditsDocument? ParseVocabularyEdits(string? json)
    {
        if (json is null) return null;
        try
        {
            return JsonSerializer.Deserialize<VocabularyEditsDocument>(json, StoredJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static PersonalGenreControlledVocabulary? ParseControlledVocabulary(string? json)
    {
        if (json is null) return null;
        try
        {
            return JsonSerializer.Deserialize<PersonalGenreControlledVocabulary>(json, StoredJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record VocabularyEditsDocument(
        IReadOnlyList<PersonalGenreTermEdit>? TermEdits,
        IReadOnlyList<PersonalGenreSpellingConvention>? SpellingConventions,
        bool AdvancedCompositeNormalization = false,
        IReadOnlyList<PersonalGenreSplitRule>? SplitRules = null,
        IReadOnlyList<PersonalGenreConsolidation>? Consolidations = null);

    private static string SerializeVocabularyEdits(PersonalGenreSettings settings)
        => JsonSerializer.Serialize(new VocabularyEditsDocument(
            settings.TermEdits,
            settings.SpellingConventions,
            settings.AdvancedCompositeNormalization,
            settings.SplitRules,
            settings.Consolidations));

    private static IReadOnlyList<PersonalGenreTermEdit>? ParseTermEdits(string json)
        => JsonSerializer.Deserialize<VocabularyEditsDocument>(json, StoredJsonOptions)?.TermEdits;

    private static IReadOnlyList<PersonalGenreSpellingConvention>? ParseSpellingConventions(string json)
        => JsonSerializer.Deserialize<VocabularyEditsDocument>(json, StoredJsonOptions)?.SpellingConventions;

    private static PersonalGenreMappingAction ParseMappingAction(string value)
        => value.Trim().ToLowerInvariant() switch
        {
            "contextonly" or "context_only" => PersonalGenreMappingAction.ContextOnly,
            "ignore" => PersonalGenreMappingAction.Ignore,
            "ambiguous" => PersonalGenreMappingAction.Ambiguous,
            _ => PersonalGenreMappingAction.Map
        };

    private static IReadOnlyList<PersonalGenreClassification> ParseClassifications(string json)
        => JsonSerializer.Deserialize<List<PersonalGenreClassification>>(json) ?? [];

    private static IReadOnlyList<PersonalGenreEvidenceDecision> ParseDecisions(string json)
        => JsonSerializer.Deserialize<List<PersonalGenreEvidenceDecision>>(json) ?? [];

    private static IReadOnlyList<GenreTagObservation> ParseObservations(string json)
        => JsonSerializer.Deserialize<List<GenreTagObservation>>(json) ?? [];

    private static IReadOnlyList<PreservedTagValue> ParsePreserved(string json)
        => JsonSerializer.Deserialize<List<PreservedTagValue>>(json) ?? [];
}
