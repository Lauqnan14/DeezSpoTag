using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Security;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using GenreSemanticSnapshot = DeezSpoTag.Services.Genre.GenreSemanticSnapshot;
using TagLib;
using IOFile = System.IO.File;
using DownloadLyricsService = DeezSpoTag.Services.Download.Utils.LyricsService;
using LyricsProviderRegistry = DeezSpoTag.Services.Download.Utils.LyricsProviderRegistry;

namespace DeezSpoTag.Web.Services.AutoTag;

public sealed partial class LocalAutoTagRunner : IAutoTagRunner
{
    /// <summary>
    /// Bounded window for retrying SQLite contention during snapshot
    /// preparation. Internal so tests can hold a real lock past the window
    /// (and cancellation) without waiting the production window out.
    /// </summary>
    internal static TimeSpan GenreIntelligenceCheckpointRetryWindow { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Records the file's own semantic tags before any AutoTag platform runs.
    ///
    /// This is not the resolution input — the post-platform read is. It exists so
    /// a value the user wrote themselves cannot be destroyed by a rewrite, and so
    /// history can show the file's true starting state. Capture is the gate for
    /// every provider write to the file: no snapshot, no write.
    ///
    /// Resume handling is evidence-based, per file. A missing snapshot on a
    /// resumed run is never, by itself, proof that this file was written — a
    /// run-wide cursor or platform index does not establish that. Recorded
    /// post-write lifecycle evidence (a post-AutoTag snapshot or a terminal
    /// resolution row), or a write already made earlier in this run, proves
    /// the current tags are not the originals and blocks the file without
    /// reconstructing anything. Without such evidence the current tags are
    /// captured now only with affirmative safe-capture evidence: a fresh run
    /// (this gate blocks every write until a snapshot is persisted, so a
    /// missing snapshot means no write was permitted for this file yet), or
    /// the durable retryable-contention record (a gated attempt on this file
    /// that made no writes). A resume cursor position — anchored or not, on
    /// any platform — and another file's snapshot are never such evidence:
    /// they say nothing about whether THIS file was written. A resumed file
    /// with neither a snapshot nor any of that evidence is preserved and
    /// reported as unsafe — absence of evidence is not proof its tags are
    /// original.
    ///
    /// Database contention is transient infrastructure failure, not a property
    /// of the file: snapshot operations retry busy/locked errors within a
    /// bounded, cancellation-aware window, the physical observations are held
    /// in memory across persistence retries, and exhaustion records the
    /// retryable-contention marker (affirmative non-write evidence, not a
    /// block) — the file stays retryable and untouched. Only a genuinely
    /// unreadable source file or recorded post-write state is marked blocked.
    /// </summary>
    private async Task CapturePreAutoTagSemanticSnapshotAsync(AutoTagFileRunContext context)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<DeezSpoTag.Services.Genre.PersonalGenreStore>();
        var jobId = context.Plan.JobId;

        // A file carrying a snapshot-failure marker stays blocked for the whole
        // job. A retry must not re-read the file and quietly start trusting it
        // again, because by then the file may have been partially written. The
        // marker kind decides the reported cause. The one exception is the
        // retryable-contention record: it proves a gated capture attempt made
        // no writes, so capture may proceed (and is itself the affirmative
        // safe-capture evidence for a resumed run).
        var marker = await RunGenreCheckpointDatabaseOperationAsync(
            ct => store.GetAutoTagSnapshotMarkerAsync(jobId, context.File, ct),
            context.Token);
        var hasRetryablePreparationRecord = string.Equals(marker, "snapshot_retryable_contention", StringComparison.Ordinal);
        if (marker is not null && !hasRetryablePreparationRecord)
        {
            throw marker switch
            {
                "snapshot_unreadable" => new GenreIntelligenceCheckpointException(
                    GenreIntelligenceCheckpointKind.SourceUnreadable,
                    "genre_intelligence_snapshot_unreadable",
                    "Genre Intelligence could not read the file's existing semantic tags; the source tags are unreadable, so no snapshot was taken and existing metadata was preserved."),
                "snapshot_post_write_unsafe" => PostWriteUnsafeCheckpointException(),
                _ => new GenreIntelligenceCheckpointException(
                    GenreIntelligenceCheckpointKind.IncompleteSnapshot,
                    "genre_intelligence_checkpoint_error",
                    "Genre Intelligence has an incomplete semantic snapshot; existing metadata was preserved.")
            };
        }

        if (await RunGenreCheckpointDatabaseOperationAsync(
                ct => store.GetSnapshotAsync(
                    jobId, context.File, DeezSpoTag.Services.Genre.GenreSnapshotStage.PreAutoTag, ct),
                context.Token) is not null)
        {
            return;
        }

        // No snapshot yet. Decide from this file's own recorded evidence —
        // never from the run-wide resume cursor — whether its current tags
        // can still be the originals.
        var hasPostWriteEvidence = context.Plan.TaggedFileIndices.Contains(context.FileIndex)
            || context.Plan.TaggedByAnyPlatform.Contains(context.File)
            || await RunGenreCheckpointDatabaseOperationAsync(
                ct => store.HasAutoTagPostWriteEvidenceAsync(jobId, context.File, ct),
                context.Token);
        if (hasPostWriteEvidence)
        {
            await TryMarkGenreSnapshotFailureAsync(store, jobId, context.File, "snapshot_post_write_unsafe", context.Token);
            throw PostWriteUnsafeCheckpointException();
        }

        // Absence of recorded provider-write evidence is not proof that the
        // current tags are originals, and neither is any cross-file evidence:
        // a resume cursor position (anchored or not, any platform) and another
        // file's snapshot say nothing about whether THIS file was written by an
        // earlier segment. On a resumed run the only affirmative per-file
        // evidence is the retryable contention record above (a gated attempt on
        // THIS file that made no writes) or this file's own existing snapshot
        // (handled above). Without either, preserve the file without
        // manufacturing an original snapshot from potentially modified tags.
        if (context.Plan.IsResumedRun && !hasRetryablePreparationRecord)
        {
            // Not persisted as a marker: ambiguity alone must not poison a
            // later fresh run of this job, which can still capture safely
            // because the gate blocked every write in between.
            throw new GenreIntelligenceCheckpointException(
                GenreIntelligenceCheckpointKind.PostWriteUnsafe,
                "genre_intelligence_snapshot_post_write_unsafe",
                "Genre Intelligence cannot establish the pre-AutoTag snapshot for this file on a resumed run: "
                + "no original snapshot exists and no recorded evidence proves its current tags are the originals, "
                + "so they must not be treated as the starting state or reconstructed from. "
                + "Existing metadata was preserved in this run; no further writes were made.");
        }

        // Settings/catalogue access and the physical tag read are separate
        // phases from persistence: a database failure while loading
        // preferences must not be recorded as an unreadable file, and a
        // persistence failure must not discard the observations just read.
        var preSettings = await RunGenreCheckpointDatabaseOperationAsync(
            ct => store.GetSettingsAsync(ct),
            context.Token);
        var preCatalog = new DeezSpoTag.Services.Genre.PersonalGenreCatalog(
            await RunGenreCheckpointDatabaseOperationAsync(
                ct => store.GetCustomTaxaAsync(ct),
                context.Token),
            preSettings.TermEdits);

        var extension = Path.GetExtension(context.File);
        GenreSemanticSnapshot snapshot;
        try
        {
            using var file = TagLib.File.Create(context.File);
            snapshot = GenreSemanticTagIo.ReadSnapshot(
                file,
                extension,
                ResolveStylesTagName(context.Plan.Config, extension),
                preCatalog,
                DeezSpoTag.Services.Genre.GenreNormalizationSnapshot.Create(preSettings, catalog: preCatalog));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The file itself could not be read, so the stage must not guess
            // what it contained. Marking it keeps any later attempt for this
            // job from treating the file as safe to rewrite.
            await TryMarkGenreSnapshotFailureAsync(store, jobId, context.File, "snapshot_unreadable", context.Token);
            throw new GenreIntelligenceCheckpointException(
                GenreIntelligenceCheckpointKind.SourceUnreadable,
                "genre_intelligence_snapshot_unreadable",
                "Genre Intelligence could not read the file's existing semantic tags "
                + $"({ex.Message}); the source tags are unreadable, so no snapshot was taken and existing metadata was preserved.",
                ex);
        }

        // The track id is optional provenance (the terminal stage re-resolves
        // it when needed); its lookup must never veto an otherwise-captured
        // snapshot or strand the file because of transient contention.
        long? trackId = null;
        try
        {
            var repository = scope.ServiceProvider.GetRequiredService<LibraryRepository>();
            trackId = await RetryOnGenreCheckpointDatabaseBusyAsync(
                ct => repository.GetTrackIdForFilePathAsync(context.File, ct),
                context.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Genre Intelligence snapshot for {File} will be saved without a library track id.",
                SanitizeLogValue(context.File));
        }

        await RunGenreCheckpointDatabaseOperationAsync(
            async ct =>
            {
                await store.SaveSnapshotAsync(
                    jobId,
                    context.File,
                    DeezSpoTag.Services.Genre.GenreSnapshotStage.PreAutoTag,
                    snapshot,
                    trackId,
                    ct);
                return true;
            },
            context.Token);

        if (context.Plan.IsResumedRun)
        {
            // Logging only: never let a missing callback fail capture itself.
            context.LogCallback?.Invoke(
                $"Genre Intelligence: established the pre-AutoTag snapshot for {Path.GetFileName(context.File)} "
                + "on a resumed run; no prior provider-write evidence was recorded for this file.");
        }
    }

    private static GenreIntelligenceCheckpointException PostWriteUnsafeCheckpointException()
        => new(
            GenreIntelligenceCheckpointKind.PostWriteUnsafe,
            "genre_intelligence_snapshot_post_write_unsafe",
            "Genre Intelligence cannot establish the pre-AutoTag snapshot for this file: provider writes are "
            + "already recorded for it, so its current tags cannot be treated as the original values and must "
            + "not be reconstructed from them. Existing metadata was preserved in this run; no further writes were made.");

    /// <summary>
    /// Runs one snapshot database operation, retrying SQLite contention within
    /// the bounded window and classifying exhaustion or other failures as
    /// checkpoint exceptions (never as file defects).
    /// </summary>
    private static async Task<T> RunGenreCheckpointDatabaseOperationAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken token)
    {
        try
        {
            return await RetryOnGenreCheckpointDatabaseBusyAsync(operation, token).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (IsGenreCheckpointSqliteBusy(ex))
        {
            throw DatabaseContentionCheckpointException(ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new GenreIntelligenceCheckpointException(
                GenreIntelligenceCheckpointKind.PersistenceFailure,
                "genre_intelligence_checkpoint_error",
                "Genre Intelligence could not access the library database to establish the pre-AutoTag snapshot "
                + $"({ex.Message}). No tags were changed; the file can be retried safely.",
                ex);
        }
    }

    private static GenreIntelligenceCheckpointException DatabaseContentionCheckpointException(Exception inner)
        => new(
            GenreIntelligenceCheckpointKind.DatabaseContention,
            "genre_intelligence_snapshot_busy",
            "Genre Intelligence could not establish the pre-AutoTag snapshot because the library database "
            + $"stayed locked after bounded retries ({inner.Message}). No tags were changed; the file was left "
            + "untouched and can be retried safely.",
            inner);

    private static bool IsGenreCheckpointSqliteBusy(SqliteException ex)
        => ex.SqliteErrorCode is 5 or 6;

    /// <summary>
    /// Retries only SQLite busy/locked contention, with bounded exponential
    /// backoff. Every attempt is bounded by the remaining checkpoint budget:
    /// the attempt runs under a linked token AND races a budget timer, because
    /// token cancellation alone does not interrupt a SQLite busy wait in
    /// Microsoft.Data.Sqlite (verified against a real write lock: a 200 ms
    /// budget otherwise took the full 30 s command timeout). On budget expiry
    /// the attempt token is cancelled best-effort and contention is reported
    /// without awaiting the abandoned operation; checkpoint operations are
    /// idempotent reads or single-row writes, so a late-landing attempt is
    /// harmless and is reused or overwritten by the next pass. Caller
    /// cancellation propagates as cancellation, never as contention.
    /// </summary>
    private static async Task<T> RetryOnGenreCheckpointDatabaseBusyAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken token)
    {
        var deadline = DateTimeOffset.UtcNow + GenreIntelligenceCheckpointRetryWindow;
        var delay = TimeSpan.FromMilliseconds(100);
        SqliteException? lastBusy = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw lastBusy ?? new SqliteException("database is locked (checkpoint budget exhausted)", 5);
            }

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            attemptCts.CancelAfter(remaining);
            // Invoke on the thread pool: Microsoft.Data.Sqlite executes
            // synchronously on the caller thread until its first incomplete
            // await, so invoking inline would block this thread inside the busy
            // wait and the budget race below could never fire.
            var operationTask = Task.Run(() => operation(attemptCts.Token));

            var budgetTask = Task.Delay(remaining, attemptCts.Token);
            var completed = await Task.WhenAny(operationTask, budgetTask).ConfigureAwait(false);
            if (completed != operationTask)
            {
                // Budget (or caller cancellation via the linked token) fired first.
                // Cancel best-effort so the abandoned operation winds down, and
                // observe its eventual fault so it cannot surface as unobserved.
                attemptCts.Cancel();
                _ = operationTask.ContinueWith(
                    static task => { _ = task.Exception; },
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                if (token.IsCancellationRequested)
                {
                    token.ThrowIfCancellationRequested();
                }

                throw new SqliteException("database is locked (checkpoint budget exhausted)", 5);
            }

            try
            {
                return await operationTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (SqliteException) when (token.IsCancellationRequested)
            {
                // Caller cancellation wins over budget synthesis, even when the
                // operation surfaced it as a SQLite interrupt/busy error.
                token.ThrowIfCancellationRequested();
                throw;
            }
            catch (SqliteException ex) when (attemptCts.IsCancellationRequested)
            {
                // The attempt budget interrupted the operation (busy sleep or
                // SQLITE_INTERRUPT): report budget exhaustion as contention.
                throw new SqliteException("database is locked (checkpoint budget exhausted)", 5);
            }
            catch (OperationCanceledException) when (attemptCts.IsCancellationRequested)
            {
                throw new SqliteException("database is locked (checkpoint budget exhausted)", 5);
            }
            catch (SqliteException ex) when (IsGenreCheckpointSqliteBusy(ex))
            {
                lastBusy = ex;
                remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    throw;
                }

                await Task.Delay(delay < remaining ? delay : remaining, token).ConfigureAwait(false);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 2000));
            }
        }
    }

    /// <summary>
    /// Best-effort durable marking of a genuine snapshot failure. A marking
    /// failure (for example the same contention that caused the problem) must
    /// never replace the classified failure being reported.
    /// </summary>
    private async Task TryMarkGenreSnapshotFailureAsync(
        DeezSpoTag.Services.Genre.PersonalGenreStore store,
        string jobId,
        string filePath,
        string writeStatus,
        CancellationToken token)
    {
        try
        {
            await RetryOnGenreCheckpointDatabaseBusyAsync(
                async ct =>
                {
                    await store.MarkAutoTagSnapshotFailureAsync(jobId, filePath, writeStatus, ct);
                    return true;
                },
                token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Genre Intelligence could not record the snapshot failure marker ({Status}) for {File} because the run was canceled.",
                writeStatus,
                SanitizeLogValue(filePath));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Genre Intelligence could not record the snapshot failure marker ({Status}) for {File}.",
                writeStatus,
                SanitizeLogValue(filePath));
        }
    }

    /// <summary>
    /// The final AutoTag stage: classify the tags the platforms just wrote, then
    /// rewrite the file consistently.
    /// </summary>
    private async Task ProcessGenreIntelligenceAsync(AutoTagFileRunContext context)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<DeezSpoTag.Services.Genre.PersonalGenreStore>();
        try
        {
            context.Token.ThrowIfCancellationRequested();
            EmitTaggingStatus(context, null, false);
            if (!await store.IsAutoTagSnapshotValidAsync(context.Plan.JobId, context.File, context.Token))
            {
                throw new InvalidOperationException(
                    "Genre Intelligence has an incomplete semantic snapshot; existing metadata was preserved.");
            }

            var extension = Path.GetExtension(context.File);
            if (!GenreSemanticTagIo.IsSupportedExtension(extension))
            {
                throw new NotSupportedException(
                    "Genre Intelligence semantic write-back supports MP3, FLAC and MP4-family files.");
            }

            // §6: the file as it stands after every ordinary platform has run. This
            // is the state Genre Intelligence is being asked to clean up, and it is
            // the primary input.
            var stylesTagName = ResolveStylesTagName(context.Plan.Config, extension);
            var genreSettings = await store.GetSettingsAsync(context.Token);
            var catalog = new DeezSpoTag.Services.Genre.PersonalGenreCatalog(
                await store.GetCustomTaxaAsync(context.Token), genreSettings.TermEdits);
            var normalization = DeezSpoTag.Services.Genre.GenreNormalizationSnapshot.Create(
                genreSettings, catalog: catalog);
            var postSnapshot = PersonalGenreService.ReadFileSnapshot(
                context.File, stylesTagName, catalog, normalization);
            var preSnapshot = await store.GetSnapshotAsync(
                context.Plan.JobId, context.File, DeezSpoTag.Services.Genre.GenreSnapshotStage.PreAutoTag, context.Token);

            // §25: the post-AutoTag state is recorded as its own snapshot. It is
            // the file as the provider left it, which is not the same as the
            // resolver's input once values have been carried forward.
            await store.SaveSnapshotAsync(
                context.Plan.JobId,
                context.File,
                DeezSpoTag.Services.Genre.GenreSnapshotStage.PostAutoTag,
                postSnapshot,
                null,
                context.Token);

            var service = scope.ServiceProvider.GetRequiredService<PersonalGenreService>();
            var knownTrackId = await store.GetAutoTagTrackIdAsync(context.Plan.JobId, context.File, context.Token)
                ?? await scope.ServiceProvider.GetRequiredService<LibraryRepository>()
                    .GetTrackIdForFilePathAsync(context.File, context.Token);
            // Findings are collected here, at the real genre-resolution seam, and handed to
            // the coordinated batch state immediately. The job callback persists them before
            // the per-file resume checkpoint can advance, so a restart cannot lose them.
            var batchFindings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var resolved = await service.ResolveFileAsync(
                knownTrackId,
                context.File,
                postSnapshot,
                preSnapshot,
                context.Plan.Config.GenreIntelligence,
                context.Token,
                onFinding: signature => batchFindings.Add(signature));
            if (batchFindings.Count > 0)
            {
                context.RecordBatchFindings?.Invoke(batchFindings.ToArray());
            }
            var result = resolved.Result;
            var resolution = result.Resolution;

            // §27: the complete final payload is built and the decision record made
            // durable before any tag is touched, so a failure mid-write leaves a
            // full record of what was found rather than a half-written file.
            var plan = GenreSemanticTagIo.PlanFields(
                resolution, context.Plan.Config.CapitalizeGenres, stylesTagName,
                resolved.Context.Normalization, catalog, genreSettings.SpellingConventions);

            // The proposed transformation is computed from the same plan the writer
            // consumes, and it is computed before the write. Describing the moves
            // afterwards would only ever report what already happened, which cannot
            // be reviewed before it happens.
            var moves = GenreSemanticTagIo.DescribeFieldMoves(result.PostAutoTagSnapshot!.Observations, plan);
            // The removals come from the resolution context rather than being
            // recomputed, so the blocked values this stage reports are exactly the
            // ones the resolver was told about — the same list the cleanup preview
            // endpoint shows for this file.
            var preview = GenreCleanupPreviewBuilder.Build(new GenreCleanupPreviewBuilder.GenreCleanupPreviewOptions
            {
                Resolution = resolution,
                BeforeObservations = postSnapshot.Observations,
                RemovedByNormalization = resolved.Context.RemovedByNormalization,
                CapitalizeGenres = context.Plan.Config.CapitalizeGenres,
                CanonicalStyleField = stylesTagName,
                Normalization = resolved.Context.Normalization,
                Catalog = catalog,
                SpellingConventions = genreSettings.SpellingConventions
            });

            await store.SaveAutoTagResultAsync(
                context.Plan.JobId, context.File, knownTrackId, resolution, "resolved", context.Token);
            context.Token.ThrowIfCancellationRequested();

            var written = WriteGenreIntelligenceTags(context.File, context.Plan.Config, resolution, plan);
            context.Token.ThrowIfCancellationRequested();

            // §27: confirm the write by reading the file back, so a silently
            // ignored field is reported as a failure rather than a success.
            var verify = GenreSemanticTagIo.VerifyWrittenFields(
                context.File,
                extension,
                stylesTagName,
                plan,
                context.Plan.Config.GenreIntelligence,
                BuildConfiguredTagSet(context.Plan.Config.Tags),
                resolution,
                catalog,
                normalization);
            if (verify.Count > 0)
            {
                await store.SaveAutoTagResultAsync(
                    context.Plan.JobId, context.File, knownTrackId, resolution, "write_failed", context.Token);
                throw new IOException(
                    "Genre Intelligence could not write these semantic fields: " + string.Join("; ", verify) +
                    ". The file may be partially updated.");
            }

            await store.SaveAutoTagResultAsync(
                context.Plan.JobId, context.File, knownTrackId, resolution, "written:" + string.Join(",", written), context.Token);

            var message = resolution.Genres.Count == 0 ? "no canonical genre" : resolution.PrimaryGenre;
            context.LogCallback(
                $"Genre Intelligence: read {postSnapshot.Observations.Count} file tag values; " +
                $"{resolution.Classifications.Count} classifications; " +
                $"{resolution.Preserved.Count} preserved unmapped; " +
                $"{preview.Removed.Count} removed; " +
                $"{preview.Moved.Count} moved; " +
                $"{preview.Canonicalized.Count} canonicalized; " +
                $"{preview.PreservedUnknown.Count} kept as unknown; " +
                $"vocabulary {preview.CatalogVersion}; " +
                $"{(resolution.Classifications.Any(item => item.UserLocked) ? "user lock applied" : "no user lock")}; " +
                $"tags written: {(written.Count == 0 ? "none" : string.Join(", ", written))}." +
                (moves.Count == 0 ? string.Empty : " Corrections: " + string.Join("; ", moves) + "."));
            string outcome;
            if (written.Count > 0)
            {
                outcome = "genre_intelligence_written";
            }
            else if (resolution.Genres.Count == 0)
            {
                outcome = "no_canonical_result";
            }
            else
            {
                outcome = "no_selected_semantic_values";
            }
            EmitStatus(context, written.Count == 0 ? "skipped" : "tagged", new StatusEmissionDetails
            {
                Message = message,
                Outcome = outcome
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException && DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            // §28: the file is left as it is. A failure here is recoverable for the
            // rest of the run and is surfaced rather than swallowed.
            context.LogCallback($"Genre Intelligence failed for {Path.GetFileName(context.File)}: {ex.Message}");
            EmitErrorStatus(context, ex.Message, false, "genre_intelligence_error");
        }
    }

    /// <summary>
    /// Writes one raw semantic tag, used by the Genre Intelligence tests to build
    /// a fixture through the same encoder a real run uses. A second parser in the
    /// test would drift from the real one and hide encoding bugs.
    /// </summary>
    internal static void SetSemanticRawTagForTest(string path, string rawName, string[] values)
    {
        var config = new AutoTagRunnerConfig();
        var extension = Path.GetExtension(path);
        using var file = TagLib.File.Create(path);
        var context = new TagWriteContext(
            file,
            extension,
            config,
            ResolveSeparatorForFormat(config, extension),
            "genre-intelligence",
            config.Technical?.UseNullSeparator == true,
            new Dictionary<string, string>(),
            Array.Empty<string>(),
            false,
            new HashSet<SupportedTag>());
        SetRaw(context, rawName, SupportedTag.OtherTags, values.ToList(), force: true);
        file.Save();
    }

    /// <summary>
    /// Writes the final semantic state.
    ///
    /// Each selected dimension is replaced wholesale rather than merged into what
    /// the providers left, because the whole point of this stage is to leave a
    /// coherent classification instead of a provider's opinion plus corrections.
    /// Writes inside a selected dimension are forced, so an existing value is never
    /// left in front of the resolved one. A dimension the run did not select is not
    /// written here; an empty selected dimension is explicitly cleared.
    ///
    /// StylesOptions is deliberately not applied. Those transformations belong to
    /// the provider stage, and re-running them over an already-classified result
    /// would undo the classification.
    /// </summary>
    private static List<string> WriteGenreIntelligenceTags(
        string path,
        AutoTagRunnerConfig config,
        DeezSpoTag.Services.Genre.PersonalGenreResolution resolution,
        IReadOnlyDictionary<DeezSpoTag.Services.Genre.PersonalGenreTaxonKind, List<string>> plan)
    {
        var extension = Path.GetExtension(path);
        if (!GenreSemanticTagIo.IsSupportedExtension(extension))
        {
            throw new NotSupportedException("Genre Intelligence semantic write-back supports MP3, FLAC and MP4-family files.");
        }

        var writeConfig = JsonSerializer.Deserialize<AutoTagRunnerConfig>(JsonSerializer.Serialize(config))!;
        writeConfig.OverwriteTags = [GenreTag, StyleTag, LanguageTag];
        var selected = BuildConfiguredTagSet(config.Tags);
        var stylesTagName = ResolveStylesTagName(config, extension);
        var written = new List<string>();

        using var file = TagLib.File.Create(path);
        // Genre Intelligence writes each value as its own container entry. A
        // comma or slash inside a canonical name is part of that name, so the
        // display separator must not join the values into one string.
        var context = new TagWriteContext(file, extension, writeConfig,
            string.Empty, "genre-intelligence",
            UseNullSeparator: true,
            new Dictionary<string, string>(), Array.Empty<string>(), false, new HashSet<SupportedTag>());

        // An enabled field is replaced with the plan, including when the plan is
        // empty. Empty means clear. It does not mean leave the old value in place.
        if (selected.Contains(GenreTag))
        {
            var values = Values(DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Genre);
            if (values.Count == 0)
            {
                ClearGenre(context);
            }
            else
            {
                SetField(context, new TagFieldBinding("TCON", Mp4GenreTag, "©gen", SupportedTag.Genre), values);
            }

            written.Add(GenreTag);
        }

        if (selected.Contains(StyleTag))
        {
            WriteStyleDimension(context, stylesTagName, resolution, plan);
            written.Add(StyleTag);
        }

        if (selected.Contains(LanguageTag))
        {
            WriteOrClearRaw(context, LanguageRawTag, SupportedTag.Language,
                Values(DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Language));
            written.Add(LanguageTag);
        }

        if (config.GenreIntelligence.WriteContext)
        {
            WriteOrClearRaw(context, "CONTEXT", SupportedTag.OtherTags,
                Values(DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Context));
            written.Add("context");
        }

        if (config.GenreIntelligence.WriteScene)
        {
            WriteOrClearRaw(context, "SCENE", SupportedTag.OtherTags,
                Values(DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Scene));
            written.Add("scene");
        }

        if (written.Count > 0)
        {
            file.Save();
        }

        return written;

        List<string> Values(DeezSpoTag.Services.Genre.PersonalGenreTaxonKind field)
            => plan.TryGetValue(field, out var values) ? values : [];
    }

    /// <summary>
    /// Writes the canonical Style field and clears other Style / Sub-genre tags
    /// that Genre Intelligence discovered. An unknown left in one of those tags
    /// is written back there and nowhere else.
    /// </summary>
    private static void WriteStyleDimension(
        TagWriteContext context,
        string stylesTagName,
        DeezSpoTag.Services.Genre.PersonalGenreResolution resolution,
        IReadOnlyDictionary<DeezSpoTag.Services.Genre.PersonalGenreTaxonKind, List<string>> plan)
    {
        var canonical = plan.TryGetValue(DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Style, out var values)
            ? values
            : [];
        WriteOrClearRaw(context, stylesTagName, SupportedTag.Style, canonical);

        foreach (var tag in GenreSemanticTagIo.StylePhysicalFields.DiscoveryNames(stylesTagName))
        {
            if (tag.Equals(stylesTagName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var residual = resolution.Preserved
                .Where(item => tag.Equals(item.PhysicalTag, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Value)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            WriteOrClearRaw(context, tag, SupportedTag.OtherTags, residual);
        }
    }

    private static void WriteOrClearRaw(
        TagWriteContext context,
        string rawName,
        SupportedTag tag,
        List<string> values)
    {
        if (values.Count == 0)
        {
            RemoveRawTagValues(context, rawName);
            return;
        }

        SetRaw(context, rawName, tag, values, force: true);
    }

    private static void ClearGenre(TagWriteContext context)
    {
        context.File.Tag.Genres = [];
        RemoveRawTagValues(context, "GENRE");
        if (context.Extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
            && context.File.GetTag(TagTypes.Id3v2, false) is TagLib.Id3v2.Tag id3)
        {
            id3.RemoveFrames("TCON");
        }
    }

    private static ProviderTagPlan BuildProviderTagPlan(AutoTagFileRunContext context)
    {
        var configured = ResolveConfiguredProviderTags(context);
        var (eligible, retained) = ResolveProviderTagEligibility(context, configured);
        return new ProviderTagPlan(configured, eligible, retained);
    }

    private static HashSet<SupportedTag> ResolveConfiguredProviderTags(AutoTagFileRunContext context)
    {
        var configured = context.Plan.Config.Tags
            .Select(tag => tag?.Trim())
            .OfType<string>()
            .Where(tag => tag.Length > 0)
            .Select(tag => SupportedTagMap.TryGetValue(tag, out var mapped) ? (SupportedTag?)mapped : null)
            .Where(tag => tag.HasValue)
            .Select(tag => tag ?? default)
            .ToHashSet();

        if (!context.Plan.PlatformSupportedTags.TryGetValue(context.Platform, out var supported))
        {
            return configured;
        }

        var shared = SharedSongDetailKeys.Where(SupportedTagMap.ContainsKey).Select(key => SupportedTagMap[key]).ToHashSet();
        var common = configured.Where(tag => shared.Contains(tag) || tag is SupportedTag.ArtistCountry or SupportedTag.ArtistCity
            or SupportedTag.ArtistRegion or SupportedTag.ArtistLanguage).ToArray();
        configured.IntersectWith(supported);
        configured.UnionWith(common);
        return configured;
    }

    private static (HashSet<SupportedTag> Eligible, HashSet<SupportedTag> Retained) ResolveProviderTagEligibility(
        AutoTagFileRunContext context,
        HashSet<SupportedTag> configured)
    {
        var retained = new HashSet<SupportedTag>();
        var eligible = new HashSet<SupportedTag>();
        try
        {
            using var file = TagLib.File.Create(context.File);
            var extension = Path.GetExtension(context.File);
            var aliasOverwrite = ApplyPreferredArtistAliasToExistingCredits(
                new TagSettings(), new AutoTagTrack(),
                file.Tag.Performers?.ToList() ?? new List<string>(),
                file.Tag.AlbumArtists?.ToList() ?? new List<string>(), file.Tag.Title);
            foreach (var tag in configured)
            {
                var requiresPreferredAlias = (tag == SupportedTag.Artist && aliasOverwrite.ForcedArtist)
                    || (tag == SupportedTag.AlbumArtist && aliasOverwrite.ForcedAlbumArtist)
                    || (tag == SupportedTag.Title && aliasOverwrite.ForcedTitle);
                var provisional = context.Plan.SharedSongDetailTags.TryGetValue(context.FileIndex, out var sharedKeys)
                    && sharedKeys.Any(key => SupportedTagMap.TryGetValue(key, out var mapped) && mapped == tag);
                if (!requiresPreferredAlias && !provisional && !ShouldOverwriteTag(context.Plan.Config, tag)
                    && HasTag(file, extension, tag, context.Plan.Config, context.Platform))
                {
                    retained.Add(tag);
                }
                else
                {
                    eligible.Add(tag);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            eligible.UnionWith(configured);
        }

        return (eligible, retained);
    }

    private static void ApplyTechnicalOverrides(DeezSpoTagSettings settings, TechnicalTagSettings? technical)
    {
        if (technical == null)
        {
            return;
        }

        TechnicalLyricsSettingsApplier.Apply(settings, technical);
        settings.Tags ??= new TagSettings();

        settings.DateFormat = technical.DateFormat;
        settings.AlbumVariousArtists = technical.AlbumVariousArtists;
        settings.RemoveAlbumVersion = technical.RemoveAlbumVersion;
        settings.RemoveFeaturedFromAlbumTitle = technical.RemoveFeaturedFromAlbumTitle;
        settings.RemoveDuplicateArtists = technical.RemoveDuplicateArtists;
        settings.FeaturedToTitle = technical.FeaturedToTitle;
        settings.TitleCasing = technical.TitleCasing;
        settings.ArtistCasing = technical.ArtistCasing;

        settings.Tags.SavePlaylistAsCompilation = technical.SavePlaylistAsCompilation;
        settings.Tags.UseNullSeparator = technical.UseNullSeparator;
        settings.Tags.SaveID3v1 = technical.SaveID3v1;
        settings.Tags.MultiArtistSeparator = technical.MultiArtistSeparator;
        settings.Tags.SingleAlbumArtist = technical.SingleAlbumArtist;
        settings.Tags.CoverDescriptionUTF8 = technical.CoverDescriptionUTF8;
    }

    private static void ApplyFolderStructureOverrides(DeezSpoTagSettings settings, FolderStructureSettings? folderStructure)
    {
        if (folderStructure == null)
        {
            return;
        }

        settings.CreateArtistFolder = folderStructure.CreateArtistFolder;
        settings.CreateAlbumFolder = folderStructure.CreateAlbumFolder;
        settings.CreateCDFolder = folderStructure.CreateCDFolder;
        settings.CreateStructurePlaylist = folderStructure.CreateStructurePlaylist;
        settings.CreateSingleFolder = folderStructure.CreateSingleFolder;
        settings.CreatePlaylistFolder = folderStructure.CreatePlaylistFolder;

        if (!string.IsNullOrWhiteSpace(folderStructure.ArtistNameTemplate))
        {
            settings.ArtistNameTemplate = folderStructure.ArtistNameTemplate.Trim();
        }

        if (!string.IsNullOrWhiteSpace(folderStructure.AlbumNameTemplate))
        {
            settings.AlbumNameTemplate = folderStructure.AlbumNameTemplate.Trim();
        }

        if (!string.IsNullOrWhiteSpace(folderStructure.PlaylistNameTemplate))
        {
            settings.PlaylistNameTemplate = folderStructure.PlaylistNameTemplate.Trim();
        }

        if (!string.IsNullOrWhiteSpace(folderStructure.IllegalCharacterReplacer))
        {
            settings.IllegalCharacterReplacer = folderStructure.IllegalCharacterReplacer.Trim();
        }
    }

    private static string? NormalizeManualReleasePreference(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            AutoTagReleaseCategory.Album => AutoTagReleaseCategory.Album,
            AutoTagReleaseCategory.Single => AutoTagReleaseCategory.Single,
            _ => null
        };

    private static int? ParsePositiveInt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        return int.TryParse(trimmed, out var value) && value > 0 ? value : null;
    }

    private async Task<TagFileWriteResult> TagFileAsync(
        TagFileWriteRequest request,
        CancellationToken token)
    {
        var filePath = request.FilePath;
        var track = request.Track;
        var tagSettings = request.TagSettings;
        var config = request.Config;
        var settings = request.Settings;
        var platformId = request.PlatformId;
        var providerIdentity = request.ProviderIdentity;
        EnsureReleaseCategory(track);
        var separator = ResolveSeparatorForFormat(config, Path.GetExtension(filePath));
        ApplyArtistAliasPreference(track);
        var effectiveTagSettings = ApplyOverwriteRules(filePath, tagSettings, config, platformId, track, settings);
        NormalizeTrackArtistsForTagging(track, effectiveTagSettings.SingleAlbumArtist);
        var coreTrack = BuildCoreTrack(track, separator, effectiveTagSettings.SingleAlbumArtist, settings);
        string? tempCoverPath = null;
        var shouldPrepareTemplateArtworkSidecar = ShouldPrepareTemplateArtworkSidecar(config);

        if ((effectiveTagSettings.Cover || shouldPrepareTemplateArtworkSidecar) && !string.IsNullOrWhiteSpace(track.Art))
        {
            tempCoverPath = TryResolveExistingCoverSidecar(filePath, track, coreTrack, config, settings)
                ?? await DownloadCoverAsync(track.Art, token);
        }

        if (effectiveTagSettings.Cover &&
            string.IsNullOrWhiteSpace(tempCoverPath) &&
            !TrackHasEmbeddedArtwork(filePath, config, platformId))
        {
            tempCoverPath = TryResolveFolderArtworkPath(filePath);
        }

        var embeddedCoverPath = effectiveTagSettings.Cover && !string.IsNullOrWhiteSpace(tempCoverPath)
            ? await PrepareEmbeddedArtworkFileAsync(tempCoverPath, filePath, settings, token)
            : null;

        var writeResult = await WriteTagsOnetaggerStyleAsync(
            new TagWriteRequest
            {
                FilePath = filePath,
                SourceTrack = track,
                CoreTrack = coreTrack,
                EffectiveTagSettings = effectiveTagSettings,
                Config = config,
                Settings = settings,
                PlatformId = platformId,
                Separator = separator,
                TempCoverPath = embeddedCoverPath
            },
            token);
        await EnsureTemplateFoldersAndArtworkSidecarAsync(
            track,
            coreTrack,
            config,
            settings,
            filePath,
            tempCoverPath,
            token);
        if (!IsMp4Family(Path.GetExtension(filePath)))
        {
            writeResult.AttemptedTags.UnionWith(await ApplyCustomTagsAsync(
                filePath,
                track,
                config,
                platformId,
                effectiveTagSettings.UseNullSeparator,
                settings.GenreNormalization.AliasMap,
                settings.GenreNormalization.BlockList,
                settings.GenreNormalization.Enabled,
                settings.GenreNormalization.IsAtomic));
        }

        // Provider identity is written once, through the backend that owns this
        // container, after every ordinary write has been saved.
        var identityWriteResult = await WriteProviderIdentityAsync(
            filePath,
            providerIdentity,
            config,
            ResolveEnabledProviderIdentityFields(config),
            token);
        writeResult.AttemptedTags.UnionWith(identityWriteResult.AttemptedTags);
        if (identityWriteResult.Failures.Count > 0)
        {
            var failure = identityWriteResult.Failures[0];
            throw new IOException(
                $"Provider identity persistence failed: format={failure.Format}, provider={failure.Provider}, field={failure.Field}, reason={failure.Reason}.");
        }

        if (!string.IsNullOrWhiteSpace(embeddedCoverPath))
        {
            IOFile.Delete(embeddedCoverPath);
        }
        if (!string.IsNullOrWhiteSpace(tempCoverPath) && !string.Equals(Path.GetDirectoryName(tempCoverPath), Path.GetDirectoryName(filePath), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                IOFile.Delete(tempCoverPath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // best effort
            }
        }

        return writeResult;
    }

    /// <summary>
    /// Rewrites the track's artist credits, album artists, featured names, and
    /// "feat." strings inside track titles so every user-defined alias
    /// becomes its preferred name before tags are written. Applies to every
    /// tagging run — enrichment, enhancement, and merge-triggered runs alike.
    /// </summary>
    private static void ApplyArtistAliasPreference(AutoTagTrack track)
    {
        try
        {
            track.Artists = RewriteCreditList(track.Artists);
            track.AlbumArtists = RewriteCreditList(track.AlbumArtists);
            if (!string.IsNullOrWhiteSpace(track.Title))
            {
                track.Title = DeezSpoTag.Services.Library.ArtistAliasGateway.ResolveTitleCredit(track.Title);
            }

            foreach (var key in track.Other.Keys.Where(key =>
                key.Equals("ARTIST", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ARTISTS", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ALBUMARTIST", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ALBUM_ARTIST", StringComparison.OrdinalIgnoreCase)
                || key.Equals("FEATUREDARTIST", StringComparison.OrdinalIgnoreCase)
                || key.Equals("FEATURING", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                track.Other[key] = RewriteCreditList(track.Other[key]);
            }
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex)
            || ex is TagLib.CorruptFileException or TagLib.UnsupportedFormatException or KeyNotFoundException)
        {
            // Alias resolution must never break tagging.
        }
    }

    internal async Task<TagFileWriteResult> WriteTagsOnetaggerStyleAsync(
        TagWriteRequest request,
        CancellationToken token)
    {
        var context = BuildTagWriteExecutionContext(request);
        var chapterSnapshot = AtlTagHelper.CaptureChapters(context.FilePath, context.Extension, _logger);

        using var file = TagLib.File.Create(context.FilePath);
        PrepareId3Version(file, context);

        var tagWriteContext = new TagWriteContext(
            file,
            context.Extension,
            context.Config,
            context.Separator,
            context.PlatformId,
            context.EffectiveTagSettings.UseNullSeparator,
            context.GenreAliasMap,
            context.GenreBlockList,
            context.SplitCompositeGenres,
            context.AttemptedTags,
            context.GenreIsAtomic, context.GenreSpellingConventions);
        ApplyPrimaryTagWrites(tagWriteContext, context);
        ApplyAudioFeatureTagWrites(tagWriteContext, context);
        ApplyGenreAndStyleTagWrites(file, tagWriteContext, context);
        ApplyReleaseAndMetadataTagWrites(file, tagWriteContext, context);
        ApplyTrackAndLyricsTagWrites(file, tagWriteContext, context);
        ApplyAlbumArtTagWrite(file, context);
        file.Save();
        RemoveId3v1TagIfDisabled(file, context);
        file.Dispose();

        if (IsMp4Family(context.Extension)
            && context.AttemptedTags.Contains(SupportedTag.AlbumArt)
            && !string.IsNullOrWhiteSpace(context.TempCoverPath))
        {
            var bytes = await IOFile.ReadAllBytesAsync(context.TempCoverPath, token);
            using var image = SixLabors.ImageSharp.Image.Load(bytes);
            EmbeddedArtworkWriter.WriteAndVerify(
                context.FilePath,
                new ArtworkVariant(
                    bytes,
                    Path.GetExtension(context.TempCoverPath).TrimStart('.').ToLowerInvariant(),
                    CoverArtMimeTypeResolver.Resolve(context.TempCoverPath, bytes),
                    image.Width,
                    image.Height));
        }

        AtlTagHelper.RestoreChapters(context.FilePath, chapterSnapshot, _logger);

        var sidecarWriteResult = await WriteLyricsSidecarsAsync(context, token);
        CleanupUpgradedTxtSidecar(context, sidecarWriteResult);

        if (sidecarWriteResult.WroteTtmlSidecar)
        {
            context.AttemptedTags.Add(SupportedTag.TtmlLyrics);
        }

        return new TagFileWriteResult(context.AttemptedTags);
    }

    internal static TagWriteExecutionContext BuildTagWriteExecutionContext(TagWriteRequest request)
    {
        var extension = Path.GetExtension(request.FilePath);
        var enabledTags = BuildConfiguredTagSet(request.Config.Tags);
        // Genre Intelligence owns the genre-spelling preferences. The provider
        // stage applies them on the way in; the terminal stage classifies first
        // and then builds its final plan from the same effective snapshot. The
        // low-level writer must not normalize that plan a second time.
        var genreNormalization = request.Settings.GenreNormalization;
        var normalizeGenreTags = genreNormalization.Enabled;
        var genreAliasMap = genreNormalization.AliasMap;
        var genreBlockList = genreNormalization.BlockList;
        var allowsSyncedByToggle = request.Settings.SyncedLyrics;
        var allowsUnsyncedByToggle = request.Settings.SaveLyrics;
        var allowsLyricsBySettings = allowsSyncedByToggle || allowsUnsyncedByToggle;
        var selectedLyricsTypes = ParseLyricsTypeSelection(request.Settings.LrcType);
        var allowsSyncedType = allowsSyncedByToggle
            && (selectedLyricsTypes.Contains(LyricsTag) || selectedLyricsTypes.Contains(SyllableLyricsType));
        var allowsUnsyncedType = allowsUnsyncedByToggle && selectedLyricsTypes.Contains(UnsyncedLyricsType);
        var allowsTtmlByFormat = allowsSyncedByToggle
            && selectedLyricsTypes.Contains(TtmlLyricsType)
            && ParseLyricsFormatSelection(request.Settings.LrcFormat).Contains("ttml");
        var allowsLrcByFormat = allowsSyncedByToggle
            && ParseLyricsFormatSelection(request.Settings.LrcFormat).Contains("lrc");
        var sidecarState = GetLyricsSidecarState(request.FilePath);

        return new TagWriteExecutionContext
        {
            FilePath = request.FilePath,
            SourceTrack = request.SourceTrack,
            CoreTrack = request.CoreTrack,
            EffectiveTagSettings = request.EffectiveTagSettings,
            Config = request.Config,
            Settings = request.Settings,
            PlatformId = request.PlatformId,
            Separator = request.Separator,
            TempCoverPath = request.TempCoverPath,
            Extension = extension,
            EnabledTags = enabledTags,
            GenreAliasMap = genreAliasMap,
            GenreBlockList = genreBlockList,
            SplitCompositeGenres = normalizeGenreTags,
            GenreIsAtomic = genreNormalization.IsAtomic,
            GenreSpellingConventions = genreNormalization.SpellingConventions,
            AllowsLyricsBySettings = allowsLyricsBySettings,
            AllowsSyncedType = allowsSyncedType,
            AllowsUnsyncedType = allowsUnsyncedType,
            AllowsLrcByFormat = allowsLrcByFormat,
            AllowsTtmlByFormat = allowsTtmlByFormat,
            SidecarState = sidecarState,
            ShouldSkipEmbeddedLyrics = sidecarState.HasAny
        };
    }

    private static void ApplyPrimaryTagWrites(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        WriteTitleTag(tagWriteContext, context);
        WriteVersionTag(tagWriteContext, context);
        WriteArtistTag(tagWriteContext, context);
        WriteArtistsTag(tagWriteContext, context);
        WriteAlbumArtistTag(tagWriteContext, context);
        WriteAlbumTag(tagWriteContext, context);
        WriteKeyTag(tagWriteContext, context);
        WriteBpmTag(tagWriteContext, context);
        WriteLabelTag(tagWriteContext, context);
    }

    private static void ApplyAudioFeatureTagWrites(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        WriteAudioFeatureTag(tagWriteContext, context, "danceability", DanceabilityTag, SupportedTag.Danceability, context.SourceTrack.Danceability);
        WriteAudioFeatureTag(tagWriteContext, context, "energy", EnergyTag, SupportedTag.Energy, context.SourceTrack.Energy);
        WriteAudioFeatureTag(tagWriteContext, context, "valence", ValenceTag, SupportedTag.Valence, context.SourceTrack.Valence);
        WriteAudioFeatureTag(tagWriteContext, context, "acousticness", AcousticnessTag, SupportedTag.Acousticness, context.SourceTrack.Acousticness);
        WriteAudioFeatureTag(tagWriteContext, context, "instrumentalness", InstrumentalnessTag, SupportedTag.Instrumentalness, context.SourceTrack.Instrumentalness);
        WriteAudioFeatureTag(tagWriteContext, context, "speechiness", SpeechinessTag, SupportedTag.Speechiness, context.SourceTrack.Speechiness);
        WriteAudioFeatureTag(tagWriteContext, context, "loudness", LoudnessTag, SupportedTag.Loudness, context.SourceTrack.Loudness);
        WriteAudioFeatureTag(tagWriteContext, context, "tempo", TempoTag, SupportedTag.Tempo, context.SourceTrack.Tempo);
        WriteAudioFeatureTag(tagWriteContext, context, "liveness", LivenessTag, SupportedTag.Liveness, context.SourceTrack.Liveness);
        WriteAudioFeatureTag(tagWriteContext, context, "melodicness", "MELODICNESS", SupportedTag.Melodicness, context.SourceTrack.Melodicness);

        if (context.EnabledTags.Contains("timeSignature") && context.SourceTrack.TimeSignature.HasValue)
        {
            SetRaw(
                tagWriteContext,
                TimeSignatureTag,
                SupportedTag.TimeSignature,
                new List<string> { context.SourceTrack.TimeSignature.Value.ToString(CultureInfo.InvariantCulture) });
        }
    }

    private static void ApplyGenreAndStyleTagWrites(
        TagLib.File file,
        TagWriteContext tagWriteContext,
        TagWriteExecutionContext context)
    {
        // These values are already normalized and blocked below. Do not let a
        // format-specific writer reapply catalog spellings after capitalization.
        var preparedWriteContext = tagWriteContext with { SemanticValuesPrepared = true };
        var genres = SanitizeGenres(
            context.CoreTrack.Album?.Genre ?? new List<string>(),
            context.GenreAliasMap,
            context.GenreBlockList,
            context.SplitCompositeGenres,
            context.GenreIsAtomic, context.GenreSpellingConventions);
        var styles = NormalizeStyleValues(
            context.SourceTrack.Styles,
            context.Separator,
            context.GenreAliasMap,
            context.GenreBlockList,
            context.SplitCompositeGenres,
            context.GenreIsAtomic, context.GenreSpellingConventions);
        (genres, styles) = ApplyStylesOptions(genres, styles, context.Config.StylesOptions);

        if (context.EnabledTags.Contains(GenreTag) && context.EffectiveTagSettings.Genre && genres.Count > 0)
        {
            var existingGenres = ReadExistingGenre(context.FilePath);
            var incoming = context.Config.MergeGenres && context.Config.CapitalizeGenres
                ? genres.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
            if (context.Config.MergeGenres)
            {
                var existing = SanitizeGenres(
                    existingGenres,
                    context.GenreAliasMap,
                    context.GenreBlockList,
                    context.SplitCompositeGenres,
                    context.GenreIsAtomic, context.GenreSpellingConventions);
                var genreSet = new HashSet<string>(genres, StringComparer.OrdinalIgnoreCase);
                genres.AddRange(existing.Where(genreSet.Add));
            }

            genres = SanitizeGenres(
                genres,
                context.GenreAliasMap,
                context.GenreBlockList,
                context.SplitCompositeGenres,
                context.GenreIsAtomic, context.GenreSpellingConventions);
            if (context.Config.CapitalizeGenres)
            {
                genres = CapitalizeWithExplicitSpellings(genres, context.GenreAliasMap, context.GenreBlockList, incoming);
            }

            // Strict no-op: when the merge (after alias/split/capitalize) produced the
            // exact set already on the file — same values, same casing, any order —
            // the genre write is skipped entirely instead of touching the tag block.
            if (!GenreWriteAddsNothing(genres, existingGenres))
            {
                SetField(preparedWriteContext, new TagFieldBinding("TCON", Mp4GenreTag, "©gen", SupportedTag.Genre), genres);
            }
        }

        if (!context.EnabledTags.Contains(StyleTag) || styles.Count == 0)
        {
            return;
        }

        var styleTagName = ResolveStylesTagName(context.Config, context.Extension);
        var styleValues = styles;
        var incomingStyles = context.Config.MergeGenres && context.Config.CapitalizeGenres
            ? styles.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        if (context.Config.MergeGenres)
        {
            var existingStyles = NormalizeStyleValues(
                ReadStoredStyleTokens(file, context.Extension, styleTagName, context.GenreIsAtomic),
                context.Separator,
                context.GenreAliasMap,
                context.GenreBlockList,
                context.SplitCompositeGenres,
                context.GenreIsAtomic, context.GenreSpellingConventions);
            var existingStyleSet = new HashSet<string>(existingStyles, StringComparer.OrdinalIgnoreCase);
            existingStyles.AddRange(styleValues.Where(existingStyleSet.Add));
            styleValues = existingStyles;
        }

        if (context.Config.CapitalizeGenres)
        {
            styleValues = CapitalizeWithExplicitSpellings(styleValues, context.GenreAliasMap, context.GenreBlockList, incomingStyles);
        }

        var rawName = context.Config.StylesOptions.Equals("customTag", StringComparison.OrdinalIgnoreCase)
            ? styleTagName
            : ResolveFieldRawName(SupportedTag.Style, ResolveFormatName(context.Extension), context.Config);
        SetRaw(preparedWriteContext, rawName, SupportedTag.Style, styleValues);
    }

    private static IEnumerable<string> ReadStoredStyleTokens(
        TagLib.File file, string extension, string styleTagName, Func<string, bool> isAtomic)
        => ReadRawTagValues(file, extension, styleTagName)
            .SelectMany(value => GenreValueTokenizer.Tokenize(value, extension, normalizationEnabled: false, isAtomic: isAtomic));

    /// <summary>
    /// Capitalizes only ordinary spellings. A value with an explicit Original
    /// name or saved alias retains the exact spelling the user chose, as do
    /// explicitly kept composites and unknown values carried through a merge.
    /// </summary>
    private static List<string> CapitalizeWithExplicitSpellings(
        IEnumerable<string> values, IReadOnlyDictionary<string, string> aliasMap,
        IReadOnlyList<string> blockList,
        IReadOnlySet<string>? incoming = null)
        => GenreTagAliasNormalizer.DedupeValues(values.Select(value =>
        {
            if (GenreTagAliasNormalizer.IsKeptCombined(value, aliasMap)
                || (incoming is not null && !incoming.Contains(value)
                    && !aliasMap.ContainsKey(GenreTagAliasNormalizer.ToLookupKey(value))))
            {
                return value;
            }

            return DeezSpoTag.Services.Genre.GenreTermRecognizer.IsUserPreferredSpelling(value, aliasMap)
                && aliasMap.TryGetValue(GenreTagAliasNormalizer.ToLookupKey(value), out var explicitSpelling)
                ? explicitSpelling.Trim()
                : CapitalizeGenre(value);
        }), blockList);

    private static (List<string> Genres, List<string> Styles) ApplyStylesOptions(
        List<string> genres,
        List<string> styles,
        string stylesOption)
    {
        switch (stylesOption.ToLowerInvariant())
        {
            case "onlygenres":
                styles = new List<string>();
                break;
            case "onlystyles":
                genres = new List<string>();
                break;
            case "mergetogenres":
                var genreSet = new HashSet<string>(genres, StringComparer.OrdinalIgnoreCase);
                genres.AddRange(styles.Where(genreSet.Add));
                break;
            case "mergetostyles":
                var styleSet = new HashSet<string>(styles, StringComparer.OrdinalIgnoreCase);
                styles.AddRange(genres.Where(styleSet.Add));
                break;
            case "stylestogenre":
                genres = styles.ToList();
                break;
            case "genrestostyle":
                styles = genres.ToList();
                break;
        }

        return (genres, styles);
    }

    private static void ApplyReleaseAndMetadataTagWrites(
        TagLib.File file,
        TagWriteContext tagWriteContext,
        TagWriteExecutionContext context)
    {
        WriteReleaseDateTag(file, context);
        WritePublishDateTag(file, context);
        // Provider identity tags are owned exclusively by WriteProviderIdentityAsync.
        WriteCatalogNumberTag(tagWriteContext, context);
        WriteDurationTag(tagWriteContext, context);
        WriteRemixerTag(tagWriteContext, context);
        WriteIsrcTag(tagWriteContext, context);
        WriteMoodTag(tagWriteContext, context);
        WriteActivityTag(tagWriteContext, context);
    }

    private static void MarkAttemptedIfPresent(TagWriteExecutionContext context, TagLib.File file, SupportedTag tag)
    {
        if (HasTag(file, context.Extension, tag, context.Config, context.PlatformId))
        {
            context.AttemptedTags.Add(tag);
        }
    }

    private Task<HashSet<SupportedTag>> ApplyCustomTagsAsync(
        string filePath,
        AutoTagTrack track,
        AutoTagRunnerConfig config,
        string platformId,
        bool useNullSeparator,
        IReadOnlyDictionary<string, string> genreAliasMap,
        IReadOnlyList<string> genreBlockList,
        bool splitCompositeGenres,
        Func<string, bool> isAtomic)
    {
        if (config.Tags.Count == 0)
        {
            return Task.FromResult(new HashSet<SupportedTag>());
        }

        var attemptedTags = new HashSet<SupportedTag>();
        try
        {
            var extension = Path.GetExtension(filePath);
            var chapterSnapshot = AtlTagHelper.CaptureChapters(filePath, extension, _logger);
            using var file = TagLib.File.Create(filePath);
            var enabledTags = BuildConfiguredTagSet(config.Tags);
            var separator = ResolveArtistSeparator(config, filePath);
            var writes = BuildCustomTagWrites(
                track,
                config,
                platformId,
                extension,
                file,
                genreAliasMap,
                genreBlockList,
                splitCompositeGenres,
                isAtomic);

            if (extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
            {
                var id3 = (TagLib.Id3v2.Tag)file.GetTag(TagTypes.Id3v2, true);
                ApplyId3CustomTags(id3, writes, config, separator, useNullSeparator, enabledTags, attemptedTags);
            }
            else if (extension.Equals(FlacExtension, StringComparison.OrdinalIgnoreCase))
            {
                var vorbis = (TagLib.Ogg.XiphComment)file.GetTag(TagTypes.Xiph, true);
                ApplyVorbisCustomTags(vorbis, writes, config, separator, enabledTags, attemptedTags);
            }
            else if (IsMp4Family(extension))
            {
                var apple = (TagLib.Mpeg4.AppleTag)file.GetTag(TagTypes.Apple, true);
                ApplyAppleCustomTags(apple, writes, config, separator, enabledTags, attemptedTags);
            }

            file.Save();
            AtlTagHelper.RestoreChapters(filePath, chapterSnapshot, _logger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed applying custom tags for {File}", SanitizeLogValue(filePath));
        }

        return Task.FromResult(attemptedTags);
    }

    private static string[] ApplySeparator(List<string> values, string separator, bool useNullSeparator = false)
    {
        if (values.Count == 0)
        {
            return Array.Empty<string>();
        }

        if (useNullSeparator)
        {
            return values.ToArray();
        }

        if (string.IsNullOrEmpty(separator))
        {
            return values.ToArray();
        }

        return new[] { string.Join(separator, values) };
    }

    private static List<CustomTagWrite> BuildCustomTagWrites(
        AutoTagTrack track,
        AutoTagRunnerConfig config,
        string platformId,
        string extension,
        TagLib.File file,
        IReadOnlyDictionary<string, string> genreAliasMap,
        IReadOnlyList<string> genreBlockList,
        bool splitCompositeGenres,
        Func<string, bool> isAtomic)
    {
        var writes = new List<CustomTagWrite>();
        var styleTagName = ResolveStylesTagName(config, extension);
        var format = ResolveFormatName(extension);

        if (track.Styles.Count > 0)
        {
            var separator = ResolveSeparatorForFormat(config, extension);
            var styleValues = NormalizeStyleValues(
                track.Styles,
                separator,
                genreAliasMap,
                genreBlockList,
                splitCompositeGenres,
                isAtomic);
            var incomingStyles = config.MergeGenres && config.CapitalizeGenres
                ? styleValues.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
            if (config.MergeGenres)
            {
                var existing = NormalizeStyleValues(
                    ReadStoredStyleTokens(file, extension, styleTagName, isAtomic),
                    separator,
                    genreAliasMap,
                    genreBlockList,
                    splitCompositeGenres,
                    isAtomic);
                var existingStyleSet = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
                existing.AddRange(styleValues.Where(existingStyleSet.Add));
                styleValues = existing;
            }

            if (config.CapitalizeGenres)
            {
                styleValues = CapitalizeWithExplicitSpellings(styleValues, genreAliasMap, genreBlockList, incomingStyles);
            }

            var styleRaw = config.StylesOptions.Equals("customTag", StringComparison.OrdinalIgnoreCase)
                ? styleTagName
                : ResolveFieldRawName(SupportedTag.Style, format, config);

            writes.Add(new CustomTagWrite(StyleTag, SupportedTag.Style, styleRaw, styleValues));
        }

        AddSingleValueCustomTagWrite(
            writes,
            "mood",
            SupportedTag.Mood,
            ResolveFieldRawName(SupportedTag.Mood, format, config),
            track.Mood);
        AddSingleValueCustomTagWrite(
            writes,
            "key",
            SupportedTag.Key,
            ResolveFieldRawName(SupportedTag.Key, format, config),
            track.Key);
        AddSingleValueCustomTagWrite(
            writes,
            VersionTag,
            SupportedTag.Version,
            ResolveFieldRawName(SupportedTag.Version, format, config),
            track.Version);

        if (track.Remixers.Count > 0)
        {
            writes.Add(new CustomTagWrite(RemixerTag, SupportedTag.Remixer, ResolveFieldRawName(SupportedTag.Remixer, format, config), track.Remixers.ToList()));
        }

        AddSingleValueCustomTagWrite(
            writes,
            CatalogNumberTag,
            SupportedTag.CatalogNumber,
            ResolveFieldRawName(SupportedTag.CatalogNumber, format, config),
            track.CatalogNumber);
        // Provider identity tags (track/album/release/artist/album-artist id and URL)
        // are written by the single provider identity writer, never here.
        AddSingleValueCustomTagWrite(writes, ReleaseGroupIdTag, SupportedTag.ReleaseGroupId, ReleaseGroupIdRawTag, track.ReleaseGroupId);
        if (string.Equals(platformId, "musicbrainz", StringComparison.OrdinalIgnoreCase))
        {
            AddSingleValueCustomTagWrite(writes, ReleaseGroupIdTag, SupportedTag.ReleaseGroupId, "MUSICBRAINZ_RELEASEGROUPID", track.ReleaseGroupId);
        }
        AddSingleValueCustomTagWrite(writes, ReleaseStatusTag, SupportedTag.ReleaseStatus, ReleaseStatusRawTag, track.ReleaseStatus);
        AddSingleValueCustomTagWrite(writes, ReleaseCountryTag, SupportedTag.ReleaseCountry, ReleaseCountryRawTag, track.ReleaseCountry);
        AddSingleValueCustomTagWrite(writes, BarcodeTag, SupportedTag.Barcode, BarcodeRawTag, track.Barcode);
        AddSingleValueCustomTagWrite(writes, LyricistTag, SupportedTag.Lyricist, ResolveFieldRawName(SupportedTag.Lyricist, format, config), track.Lyricist);
        AddSingleValueCustomTagWrite(writes, PublisherTag, SupportedTag.Publisher, ResolveFieldRawName(SupportedTag.Publisher, format, config), track.Publisher);
        AddSingleValueCustomTagWrite(writes, DescriptionTag, SupportedTag.Description, ResolveFieldRawName(SupportedTag.Description, format, config), track.Description);
        if (track.Media.Count > 0)
        {
            writes.Add(new CustomTagWrite(MediaTag, SupportedTag.Media, MediaRawTag, track.Media.ToList()));
        }
        AddOtherTagWrites(writes, track.Other);
        AddMetaTagWrite(writes, config);

        // Provider Style was already normalized before final formatting. Only
        // generic custom writes targeting semantic fields need normalization here.
        return writes.Select(write => write.TagKey != StyleTag && IsGenreOrStyleRawTag(write.RawTagName)
                ? write with
                {
                    Values = SanitizeGenres(
                        write.Values,
                        genreAliasMap,
                        genreBlockList,
                        splitCompositeGenres,
                        isAtomic)
                }
                : write)
            .ToList();
    }

    private static void AddSingleValueCustomTagWrite(
        List<CustomTagWrite> writes,
        string tagKey,
        SupportedTag supportedTag,
        string rawTagName,
        string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        writes.Add(new CustomTagWrite(tagKey, supportedTag, rawTagName, new List<string> { value }));
    }

    private static void ApplyId3CustomTags(
        TagLib.Id3v2.Tag tag,
        List<CustomTagWrite> writes,
        AutoTagRunnerConfig config,
        string separator,
        bool useNullSeparator,
        HashSet<string> enabledTags,
        HashSet<SupportedTag> attemptedTags)
    {
        foreach (var write in writes)
        {
            if (!enabledTags.Contains(write.TagKey) || write.Values.Count == 0)
            {
                continue;
            }

            if (!ShouldOverwriteTag(config, write.SupportedTag) && TagRawProbe.HasId3Raw(tag, write.RawTagName))
            {
                attemptedTags.Add(write.SupportedTag);
                continue;
            }

            SetId3Raw(tag, write.RawTagName, write.Values, separator, useNullSeparator);
            attemptedTags.Add(write.SupportedTag);
        }
    }

    private static void ApplyVorbisCustomTags(TagLib.Ogg.XiphComment tag, List<CustomTagWrite> writes, AutoTagRunnerConfig config, string separator, HashSet<string> enabledTags, HashSet<SupportedTag> attemptedTags)
    {
        foreach (var write in writes)
        {
            if (!enabledTags.Contains(write.TagKey) || write.Values.Count == 0)
            {
                continue;
            }

            if (!ShouldOverwriteTag(config, write.SupportedTag) && TagRawProbe.HasVorbisRaw(tag, write.RawTagName))
            {
                attemptedTags.Add(write.SupportedTag);
                continue;
            }

            SetVorbisRaw(tag, write.RawTagName, write.Values, separator);
            attemptedTags.Add(write.SupportedTag);
        }
    }
}
