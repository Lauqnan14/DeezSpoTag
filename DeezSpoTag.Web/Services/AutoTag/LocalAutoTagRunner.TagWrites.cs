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
    /// Bounded window for retrying SQLite contention during the terminal
    /// Genre Intelligence stage's own database operations. Internal so tests
    /// can hold a real lock past the window (and cancellation) without waiting
    /// the production window out. This budget exists only inside that terminal
    /// stage: no provider entry ever waits on it.
    /// </summary>
    internal static TimeSpan GenreIntelligenceRetryWindow { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Records the file's current semantic tags as in-memory original-value
    /// observations for the terminal Genre Intelligence stage.
    ///
    /// This is deliberately not a snapshot gate: it touches no database, it
    /// never throws for an unreadable file, and its result never authorizes,
    /// blocks, skips or alters any provider. It exists so a personal value a
    /// provider later overwrites can be carried into the terminal resolution
    /// instead of being lost. The observation is also persisted to a small
    /// filesystem sidecar (see PersistOriginalSemanticObservation) so a
    /// cleanup retry in a fresh runner can still carry the value forward
    /// after this run's terminal stage failed. On a resumed run no new
    /// observation is taken at all: by then the file may already hold
    /// provider-written tags, and treating them as originals would fabricate
    /// history; the terminal stage then uses the sidecar/DB record from the
    /// earlier segment when one exists, and otherwise resolves without
    /// originals under genre-intelligence only.
    /// </summary>
    private void CaptureOriginalSemanticObservation(AutoTagFileRunContext context)
    {
        context.Token.ThrowIfCancellationRequested();
        if (context.Plan.Config.GenreIntelligence?.Enabled != true
            || context.Plan.IsResumedRun
            || context.Plan.OriginalSemanticSnapshots.ContainsKey(context.FileIndex))
        {
            return;
        }

        GenreSemanticSnapshot? snapshot = null;
        try
        {
            var extension = Path.GetExtension(context.File);
            if (GenreSemanticTagIo.IsSupportedExtension(extension))
            {
                using var file = TagLib.File.Create(context.File);
                snapshot = GenreSemanticTagIo.ReadSnapshot(
                    file,
                    extension,
                    ResolveStylesTagName(context.Plan.Config, extension));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An unreadable file must not veto provider execution; the
            // providers will report their own read outcome, and the terminal
            // stage will report its own under genre-intelligence.
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Genre Intelligence original-value observation unavailable for {File}; continuing without it.", SanitizeLogValue(context.File));
            }
        }

        context.Plan.OriginalSemanticSnapshots[context.FileIndex] = snapshot;
        if (snapshot is not null)
        {
            // Persist the observation durably (filesystem sidecar in the
            // runtime-config directory, keyed by this job) so a later cleanup
            // retry in a fresh runner can still carry personal values forward
            // after this run's terminal stage failed — e.g. while the library
            // database was locked for the whole run. The sidecar is written
            // synchronously at capture and never waits on the database; any
            // failure is swallowed to in-memory-only behaviour.
            PersistOriginalSemanticObservation(context.Plan, context.File, snapshot);
        }
    }

    private static string? ResolveOriginalsSidecarPath(AutoTagRunPlan plan)
    {
        var directory = Path.GetDirectoryName(plan.ConfigPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        var safeJobId = string.Concat((plan.JobId ?? string.Empty).Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
        if (string.IsNullOrWhiteSpace(safeJobId))
        {
            safeJobId = "unknown";
        }

        return Path.Combine(directory, $"genre-originals-{safeJobId}.json");
    }

    private static string NormalizeOriginalsKey(string filePath)
        => Path.GetFullPath(filePath);

    private void PersistOriginalSemanticObservation(AutoTagRunPlan plan, string filePath, GenreSemanticSnapshot snapshot)
    {
        try
        {
            var sidecarPath = ResolveOriginalsSidecarPath(plan);
            if (sidecarPath is null)
            {
                return;
            }

            var entries = ReadOriginalsSidecar(sidecarPath);
            entries[NormalizeOriginalsKey(filePath)] = snapshot;
            WriteOriginalsSidecar(sidecarPath, entries);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Genre Intelligence original-value sidecar write failed for {File}; continuing in-memory only.", SanitizeLogValue(filePath));
            }
        }
    }

    private GenreSemanticSnapshot? TryLoadOriginalSemanticObservation(AutoTagRunPlan plan, string filePath)
    {
        try
        {
            var sidecarPath = ResolveOriginalsSidecarPath(plan);
            if (sidecarPath is null)
            {
                return null;
            }

            return ReadOriginalsSidecar(sidecarPath).TryGetValue(NormalizeOriginalsKey(filePath), out var snapshot)
                ? snapshot
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Genre Intelligence original-value sidecar read failed for {File}; resolving without originals.", SanitizeLogValue(filePath));
            }

            return null;
        }
    }

    private void RemoveOriginalSemanticObservation(AutoTagRunPlan plan, string filePath)
    {
        try
        {
            var sidecarPath = ResolveOriginalsSidecarPath(plan);
            if (sidecarPath is null)
            {
                return;
            }

            var entries = ReadOriginalsSidecar(sidecarPath);
            if (!entries.Remove(NormalizeOriginalsKey(filePath)))
            {
                return;
            }

            if (entries.Count == 0)
            {
                IOFile.Delete(sidecarPath);
            }
            else
            {
                WriteOriginalsSidecar(sidecarPath, entries);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best effort only: a stale entry is overwritten by the next
            // capture for the same job and file.
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Genre Intelligence original-value sidecar cleanup failed for {File}.", SanitizeLogValue(filePath));
            }
        }
    }

    private void RenameOriginalSemanticObservation(AutoTagRunPlan plan, string originalPath, string movedPath)
    {
        try
        {
            var sidecarPath = ResolveOriginalsSidecarPath(plan);
            if (sidecarPath is null)
            {
                return;
            }

            var entries = ReadOriginalsSidecar(sidecarPath);
            var originalKey = NormalizeOriginalsKey(originalPath);
            if (!entries.TryGetValue(originalKey, out var snapshot))
            {
                return;
            }

            entries.Remove(originalKey);
            entries[NormalizeOriginalsKey(movedPath)] = snapshot;
            WriteOriginalsSidecar(sidecarPath, entries);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Genre Intelligence original-value sidecar rename failed for {File}.", SanitizeLogValue(originalPath));
            }
        }
    }

    private static Dictionary<string, GenreSemanticSnapshot> ReadOriginalsSidecar(string sidecarPath)
    {
        if (!IOFile.Exists(sidecarPath))
        {
            return new Dictionary<string, GenreSemanticSnapshot>(StringComparer.OrdinalIgnoreCase);
        }

        var json = IOFile.ReadAllText(sidecarPath);
        return string.IsNullOrWhiteSpace(json)
            ? new Dictionary<string, GenreSemanticSnapshot>(StringComparer.OrdinalIgnoreCase)
            : JsonSerializer.Deserialize<Dictionary<string, GenreSemanticSnapshot>>(json)
                ?? new Dictionary<string, GenreSemanticSnapshot>(StringComparer.OrdinalIgnoreCase);
    }

    private static void WriteOriginalsSidecar(string sidecarPath, Dictionary<string, GenreSemanticSnapshot> entries)
    {
        var tempPath = sidecarPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            IOFile.WriteAllText(tempPath, JsonSerializer.Serialize(entries));
            IOFile.Move(tempPath, sidecarPath, overwrite: true);
        }
        finally
        {
            if (IOFile.Exists(tempPath))
            {
                IOFile.Delete(tempPath);
            }
        }
    }

    private static bool IsGenreIntelligenceSqliteBusy(SqliteException ex)
        => ex.SqliteErrorCode is 5 or 6;

    /// <summary>
    /// Retries only SQLite busy/locked contention, with bounded exponential
    /// backoff. Every attempt is bounded by the remaining terminal-stage budget:
    /// the attempt runs under a linked token AND races a budget timer, because
    /// token cancellation alone does not interrupt a SQLite busy wait in
    /// Microsoft.Data.Sqlite (verified against a real write lock: a 200 ms
    /// budget otherwise took the full 30 s command timeout). On budget expiry
    /// the attempt token is cancelled best-effort and contention is reported
    /// without awaiting the abandoned operation; terminal-stage database operations are
    /// idempotent reads or single-row writes, so a late-landing attempt is
    /// harmless and is reused or overwritten by the next pass. Caller
    /// cancellation propagates as cancellation, never as contention.
    /// </summary>
    private static async Task<T> RetryOnGenreIntelligenceDatabaseBusyAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken token)
    {
        var deadline = DateTimeOffset.UtcNow + GenreIntelligenceRetryWindow;
        var delay = TimeSpan.FromMilliseconds(100);
        SqliteException? lastBusy = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw lastBusy ?? new SqliteException("database is locked (Genre Intelligence database budget exhausted)", 5);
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

                throw new SqliteException("database is locked (Genre Intelligence database budget exhausted)", 5);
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
                throw new SqliteException("database is locked (Genre Intelligence database budget exhausted)", 5);
            }
            catch (OperationCanceledException) when (attemptCts.IsCancellationRequested)
            {
                throw new SqliteException("database is locked (Genre Intelligence database budget exhausted)", 5);
            }
            catch (SqliteException ex) when (IsGenreIntelligenceSqliteBusy(ex))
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
            // No database snapshot is required to enter this stage: a missing
            // pre-AutoTag snapshot only means the resolver has no recorded
            // original values to carry forward. Provider work already landed
            // on the file is the input either way, and any database failure
            // from here on is reported under genre-intelligence only.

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
            var genreSettings = await RetryOnGenreIntelligenceDatabaseBusyAsync(
                ct => store.GetSettingsAsync(ct), context.Token);
            var catalog = new DeezSpoTag.Services.Genre.PersonalGenreCatalog(
                await RetryOnGenreIntelligenceDatabaseBusyAsync(
                    ct => store.GetCustomTaxaAsync(ct), context.Token), genreSettings.TermEdits);
            var normalization = DeezSpoTag.Services.Genre.GenreNormalizationSnapshot.Create(
                genreSettings, catalog: catalog);
            var postSnapshot = PersonalGenreService.ReadFileSnapshot(
                context.File, stylesTagName, catalog, normalization);
            // Original values come from the observation captured in this run
            // before any provider wrote (fresh runs). Only when none exists —
            // a resumed run, or a run whose providers never reached this file —
            // fall back to a snapshot recorded by an earlier segment. Absence
            // of both is honest input, not an error: the resolver runs without
            // carry-forward instead of originals being fabricated from the
            // already-modified file.
            GenreSemanticSnapshot? preSnapshot;
            if (context.Plan.OriginalSemanticSnapshots.TryGetValue(context.FileIndex, out var observedOriginal))
            {
                preSnapshot = observedOriginal;
            }
            else
            {
                // No observation from this run (resumed run, or providers never
                // reached this file): fall back to the durable sidecar recorded
                // at capture time by an earlier segment of this job — this is
                // what lets a cleanup-only retry after a failed terminal stage
                // still carry personal values forward — and only then to a
                // database snapshot recorded by an older segment.
                preSnapshot = TryLoadOriginalSemanticObservation(context.Plan, context.File)
                    ?? await RetryOnGenreIntelligenceDatabaseBusyAsync(
                        ct => store.GetSnapshotAsync(
                            context.Plan.JobId, context.File, DeezSpoTag.Services.Genre.GenreSnapshotStage.PreAutoTag, ct),
                        context.Token);
            }

            // §25: the post-AutoTag state is recorded as its own snapshot. It is
            // the file as the provider left it, which is not the same as the
            // resolver's input once values have been carried forward.
            await RetryOnGenreIntelligenceDatabaseBusyAsync(async ct =>
            {
                await store.SaveSnapshotAsync(
                    context.Plan.JobId,
                    context.File,
                    DeezSpoTag.Services.Genre.GenreSnapshotStage.PostAutoTag,
                    postSnapshot,
                    null,
                    ct);
                return true;
            }, context.Token);

            var service = scope.ServiceProvider.GetRequiredService<PersonalGenreService>();
            var knownTrackId = await RetryOnGenreIntelligenceDatabaseBusyAsync(
                    ct => store.GetAutoTagTrackIdAsync(context.Plan.JobId, context.File, ct), context.Token)
                ?? await RetryOnGenreIntelligenceDatabaseBusyAsync(
                    ct => scope.ServiceProvider.GetRequiredService<LibraryRepository>()
                        .GetTrackIdForFilePathAsync(context.File, ct), context.Token);
            // Findings are collected here, at the real genre-resolution seam, and handed to
            // the coordinated batch state immediately. The job callback persists them before
            // the per-file resume checkpoint can advance, so a restart cannot lose them.
            var batchFindings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var resolved = await RetryOnGenreIntelligenceDatabaseBusyAsync(
                ct => service.ResolveFileAsync(
                    knownTrackId,
                    context.File,
                    postSnapshot,
                    preSnapshot,
                    context.Plan.Config.GenreIntelligence,
                    ct,
                    onFinding: signature => batchFindings.Add(signature)),
                context.Token);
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

            // A mood that arrived misfiled in Genre/Style (Faded, Party) is
            // only removed from that musical field when the Mood dimension
            // will actually be written in this same save: removing it into a
            // disabled dimension would lose the tag. When Mood is enabled the
            // single file save below is the writeback, so the removal cannot
            // land without the mood landing with it.
            var moodWriteEnabled = context.Plan.Config.GenreIntelligence.WriteMood
                || BuildConfiguredTagSet(context.Plan.Config.Tags).Contains(MoodTag);
            if (!moodWriteEnabled
                && plan.TryGetValue(DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Mood, out var moodPlan)
                && moodPlan.Count > 0)
            {
                if (!plan.TryGetValue(DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Style, out var stylePlan))
                {
                    stylePlan = [];
                    ((Dictionary<DeezSpoTag.Services.Genre.PersonalGenreTaxonKind, List<string>>)plan)[
                        DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Style] = stylePlan;
                }

                var movedBack = moodPlan.Where(name => resolution.Classifications.Any(item =>
                        item.Kind == DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Mood
                        && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)
                        && item.OriginFields.Any(field => field is
                            DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Genre
                            or DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Style
                            or DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Substyle)))
                    .ToList();
                foreach (var name in movedBack)
                {
                    if (!stylePlan.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        stylePlan.Add(name);
                    }

                    moodPlan.RemoveAll(value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase));
                }
            }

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

            await RetryOnGenreIntelligenceDatabaseBusyAsync(async ct =>
            {
                await store.SaveAutoTagResultAsync(
                    context.Plan.JobId, context.File, knownTrackId, resolution, "resolved", ct);
                return true;
            }, context.Token);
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
                await RetryOnGenreIntelligenceDatabaseBusyAsync(async ct =>
                {
                    await store.SaveAutoTagResultAsync(
                        context.Plan.JobId, context.File, knownTrackId, resolution, "write_failed", ct);
                    return true;
                }, context.Token);
                throw new IOException(
                    "Genre Intelligence could not write these semantic fields: " + string.Join("; ", verify) +
                    ". The file may be partially updated.");
            }

            await RetryOnGenreIntelligenceDatabaseBusyAsync(async ct =>
            {
                await store.SaveAutoTagResultAsync(
                    context.Plan.JobId, context.File, knownTrackId, resolution, "written:" + string.Join(",", written), ct);
                return true;
            }, context.Token);

            // Terminal cleanup succeeded: the durable originals for this file
            // have been consumed and must not resurrect on a later run.
            RemoveOriginalSemanticObservation(context.Plan, context.File);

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
    /// <summary>Test-only hook invoked after the Audiomack first save and
    /// before the confirming Mood read-back/second save. Null in production.</summary>
    internal static Action<string>? MoodStyleMoveAfterFirstSaveForTest;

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
        writeConfig.OverwriteTags = [GenreTag, StyleTag, LanguageTag, MoodTag];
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

        // Mood is written when the profile enables it or the run selected the
        // mood tag. An enabled but empty Mood dimension clears TMOO/MOOD, the
        // same wholesale replacement the other dimensions get: a mood that
        // resolved to Style must not linger beside its new home.
        if (config.GenreIntelligence.WriteMood || selected.Contains(MoodTag))
        {
            WriteMoodDimension(context,
                Values(DeezSpoTag.Services.Genre.PersonalGenreTaxonKind.Mood));
            written.Add(MoodTag);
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

    /// <summary>
    /// Writes the Mood dimension through the TMOO/MOOD binding (not a TXXX
    /// MOOD copy), and clears both spellings when the plan is empty.
    /// </summary>
    private static void WriteMoodDimension(TagWriteContext context, List<string> values)
    {
        if (values.Count == 0)
        {
            if (context.Extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
            {
                RemoveRawTagValues(context, "TMOO");
                RemoveLegacyId3MoodFrames(context);
            }
            else
            {
                RemoveRawTagValues(context, "MOOD");
            }

            return;
        }

        if (context.Extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            // A legacy TXXX MOOD would otherwise survive beside the new TMOO
            // value and be read back as a duplicate mood.
            RemoveLegacyId3MoodFrames(context);
        }

        SetField(context, new TagFieldBinding("TMOO", "MOOD", "MOOD", SupportedTag.Mood), values);
    }

    /// <summary>
    /// Removes legacy MP3 mood frames stored as TXXX with description MOOD.
    /// Scoped to the Mood field: a custom TXXX with any other description,
    /// including TMOO, is never touched by the mood writers.
    /// </summary>
    private static void RemoveLegacyId3MoodFrames(TagWriteContext context)
    {
        if (context.File.GetTag(TagTypes.Id3v2, false) is not TagLib.Id3v2.Tag id3)
        {
            return;
        }

        foreach (var frame in id3.GetFrames<TagLib.Id3v2.UserTextInformationFrame>("TXXX")
                     .Where(frame => string.Equals(frame.Description, "MOOD", StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            id3.RemoveFrame(frame);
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
                // Custom-tag writes are ordinary writes: no Genre Intelligence
                // normalization on the way in (see BuildTagWriteExecutionContext).
                new Dictionary<string, string>(StringComparer.Ordinal),
                Array.Empty<string>(),
                false,
                static _ => false));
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
        context.PendingMoodStyleMove = ResolveAudiomackMoodStyleMove(context);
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
        if (context.PendingMoodStyleMove is not null)
        {
            // Test seam (same pattern as SetSemanticRawTagForTest): lets a
            // regression test inject a failure after the first save, before
            // the confirming second save, without a production hookup.
            MoodStyleMoveAfterFirstSaveForTest?.Invoke(context.FilePath);
        }

        CompleteAudiomackMoodStyleMove(context);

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
        // Ordinary provider writes carry NO Genre Intelligence normalization:
        // aliases, blocklists, taxonomy decisions, composite splitting and
        // spelling rules are owned by the terminal genre-intelligence stage,
        // which cleans up the tags physically present after every provider
        // has written. The writer below therefore sees empty GI maps; what
        // remains is ordinary formatting and validation (selected fields,
        // overwrite/merge, container separators, plain capitalization).
        var genreAliasMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var genreBlockList = Array.Empty<string>();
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
            SplitCompositeGenres = false,
            GenreIsAtomic = static _ => false,
            GenreSpellingConventions = [],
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
        // Container list separators are storage, not a Genre Intelligence
        // decision: decode stored/joined lists before deduplication and merge.
        // The atomic recognizer protects literal comma-bearing names without
        // enabling alias, blocklist or composite processing.
        var storage = CreateStorageDecodingContext(
            context.Extension, context.Separator, context.GenreIsAtomic);
        var genres = SanitizeGenres(
            DecodeStoredGenreValues(context.CoreTrack.Album?.Genre, storage),
            context.GenreAliasMap,
            context.GenreBlockList,
            context.SplitCompositeGenres,
            storage.IsAtomic, context.GenreSpellingConventions);
        var styles = NormalizeStyleValues(
            DecodeStoredGenreValues(context.SourceTrack.Styles, storage),
            context.Separator,
            context.GenreAliasMap,
            context.GenreBlockList,
            context.SplitCompositeGenres,
            storage.IsAtomic, context.GenreSpellingConventions);
        var moods = ResolveSourceMoodLabels(context.SourceTrack);
        (genres, styles, moods) = ApplyHandlingOptions(genres, styles, moods, context.Config.StylesOptions);
        // Computed once here; the single Mood writer consumes exactly this
        // routed list, so no later pass can recompute a different one.
        context.RoutedMoods = moods;

        if (context.EnabledTags.Contains(GenreTag) && context.EffectiveTagSettings.Genre && genres.Count > 0)
        {
            var existingGenres = ReadExistingGenre(context.FilePath, storage);
            var incoming = context.Config.MergeGenres && context.Config.CapitalizeGenres
                ? genres.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
            if (context.Config.MergeGenres)
            {
                var existing = SanitizeGenres(
                    existingGenres,
                    context.GenreAliasMap,
                    context.GenreBlockList,
                    context.SplitCompositeGenres,
                    storage.IsAtomic, context.GenreSpellingConventions);
                var genreSet = new HashSet<string>(genres, StringComparer.OrdinalIgnoreCase);
                genres.AddRange(existing.Where(genreSet.Add));
            }

            genres = SanitizeGenres(
                genres,
                context.GenreAliasMap,
                context.GenreBlockList,
                context.SplitCompositeGenres,
                storage.IsAtomic, context.GenreSpellingConventions);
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
        var storedStyles = NormalizeStyleValues(
            ReadStoredStyleTokens(file, context.Extension, styleTagName, storage),
            context.Separator,
            context.GenreAliasMap,
            context.GenreBlockList,
            context.SplitCompositeGenres,
            storage.IsAtomic, context.GenreSpellingConventions);
        var mergeStyles = MergeStylesEnabled(context.Config);
        // An Audiomack Mood/Style move is pending confirmation: the candidate
        // labels must survive this first save even when Style would otherwise
        // be replaced by the incoming list, so stored values are preserved
        // here and only confirmed labels are removed after Mood read-back.
        var preserveForMoodMove = context.PendingMoodStyleMove is not null;
        var styleValues = styles;
        var incomingStyles = (mergeStyles || preserveForMoodMove) && context.Config.CapitalizeGenres
            ? styles.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        if (mergeStyles || preserveForMoodMove)
        {
            var mergedStyles = new List<string>(storedStyles);
            var existingStyleSet = new HashSet<string>(storedStyles, StringComparer.OrdinalIgnoreCase);
            mergedStyles.AddRange(styleValues.Where(existingStyleSet.Add));
            styleValues = mergedStyles;
        }

        if (context.Config.CapitalizeGenres)
        {
            styleValues = CapitalizeWithExplicitSpellings(styleValues, context.GenreAliasMap, context.GenreBlockList, incomingStyles);
        }

        var rawName = context.Config.StylesOptions.Equals("customTag", StringComparison.OrdinalIgnoreCase)
            ? styleTagName
            : ResolveFieldRawName(SupportedTag.Style, ResolveFormatName(context.Extension), context.Config);
        // Strict no-op, mirroring Genre: an unchanged Style field (same
        // values, same casing, any order) is not rewritten.
        if (!GenreWriteAddsNothing(styleValues, storedStyles))
        {
            SetRaw(preparedWriteContext, rawName, SupportedTag.Style, styleValues);
        }
    }

    /// <summary>
    /// Resolves the Audiomack Mood/Style separation candidate for this write.
    /// A candidate exists only when Mood is being written with whole labels and
    /// the configured Style field is allowed to be overwritten by the existing
    /// field rules. Nothing is removed here: the first save keeps Style intact
    /// and writes Mood; the labels are removed later only after the saved Mood
    /// tag is confirmed on disk (see CompleteAudiomackMoodStyleMove).
    /// </summary>
    private static AudiomackMoodStyleMove? ResolveAudiomackMoodStyleMove(TagWriteExecutionContext context)
    {
        if (!string.Equals(context.PlatformId, "audiomack", StringComparison.OrdinalIgnoreCase)
            || !context.EnabledTags.Contains(StyleTag)
            || !context.EnabledTags.Contains(MoodTag)
            || string.IsNullOrWhiteSpace(context.SourceTrack.Mood)
            || !ShouldOverwriteTag(context.Config, SupportedTag.Style))
        {
            return null;
        }

        // Explicit handling routing wins: only options that keep Mood in the
        // Mood field and never copy other lists into Style may separate a
        // leaked mood label from Style. A routing that deliberately places
        // labels in Style (or drops Style entirely) is left exactly as chosen.
        var option = (context.Config.StylesOptions ?? string.Empty).ToLowerInvariant();
        if (option is not ("default" or "onlystyles" or "customtag" or "onlymoods" or "moodcustomtag"))
        {
            return null;
        }

        var labels = context.SourceTrack.MoodValues
            .Select(value => value?.Trim() ?? string.Empty)
            .Where(value => value.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return labels.Count == 0
            ? null
            : new AudiomackMoodStyleMove(labels);
    }

    /// <summary>
    /// Second step of the Audiomack Mood/Style separation. The first save has
    /// already persisted Mood while preserving Style. The file is reopened and
    /// Mood must read back with the expected value; only then are the matching
    /// whole labels removed from Style in a separate save. If Mood is not
    /// confirmed (disabled earlier, a different value retained, or read-back
    /// failed), Style is left exactly as it is. A failure of the Style save
    /// propagates to the caller's existing write-failure reporting.
    /// </summary>
    private void CompleteAudiomackMoodStyleMove(TagWriteExecutionContext context)
    {
        var move = context.PendingMoodStyleMove;
        if (move is null)
        {
            return;
        }

        context.PendingMoodStyleMove = null;
        if (!ShouldOverwriteTag(context.Config, SupportedTag.Style))
        {
            return;
        }

        var format = ResolveFormatName(context.Extension);
        var moodRawName = ResolveFieldRawName(SupportedTag.Mood, format, context.Config);
        // Confirmation is per whole label against the actual saved Mood
        // destination (including a custom Mood field), so a merged Mood field
        // confirms exactly the labels it contains — and an unconfirmed label
        // (retained different value, ambiguous legacy text, failed read-back)
        // never authorizes removal from Style.
        var confirmedLabels = ReadConfirmedMoodLabels(
            context.FilePath, context.Extension, moodRawName, context.Separator, move.MoodLabels);
        if (confirmedLabels.Count == 0)
        {
            _logger.LogWarning(
                "AutoTag mood write could not be confirmed for {File}; leaving Style and Mood as saved.",
                SanitizeLogValue(context.FilePath));
            return;
        }

        var styleTagName = ResolveStylesTagName(context.Config, context.Extension);
        var styleRawName = context.Config.StylesOptions.Equals("customTag", StringComparison.OrdinalIgnoreCase)
            ? styleTagName
            : ResolveFieldRawName(SupportedTag.Style, format, context.Config);
        using var file = TagLib.File.Create(context.FilePath);
        var storage = CreateStorageDecodingContext(
            context.Extension, context.Separator, context.GenreIsAtomic);
        var storedStyles = NormalizeStyleValues(
            ReadStoredStyleTokens(file, context.Extension, styleTagName, storage),
            context.Separator,
            context.GenreAliasMap,
            context.GenreBlockList,
            context.SplitCompositeGenres,
            storage.IsAtomic, context.GenreSpellingConventions);
        var remainingStyles = RemoveConfirmedMoodLabels(storedStyles, confirmedLabels);
        if (remainingStyles.Count == storedStyles.Count)
        {
            return;
        }

        var cleanupContext = new TagWriteContext(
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
            context.GenreIsAtomic,
            context.GenreSpellingConventions);
        if (remainingStyles.Count == 0)
        {
            RemoveRawTagValues(cleanupContext, styleRawName);
        }
        else
        {
            WriteRawTagValues(cleanupContext, styleRawName, remainingStyles);
        }

        file.Save();
    }

    /// <summary>Reads the saved Mood field back and returns the candidate
    /// labels confirmed as whole labels. Any read failure confirms nothing,
    /// so Style is left untouched.</summary>
    internal static HashSet<string> ReadConfirmedMoodLabels(
        string filePath, string extension, string moodRawName, string? separator,
        HashSet<string> candidateLabels)
    {
        try
        {
            using var saved = TagLib.File.Create(filePath);
            var stored = ReadStoredMoodLabels(saved, extension, moodRawName, separator, candidateLabels);
            return candidateLabels
                .Where(label => stored.Contains(label, StringComparer.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
            && (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex)
                || ex is TagLib.CorruptFileException or TagLib.UnsupportedFormatException))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static List<string> RemoveConfirmedMoodLabels(
        List<string> values,
        HashSet<string> moodLabels)
        => values
            .Where(value => !moodLabels.Contains(value.Trim()))
            .ToList();

    private static IEnumerable<string> ReadStoredStyleTokens(
        TagLib.File file,
        string extension,
        string styleTagName,
        GenreValueTokenizer.StorageDecodingContext storage)
        => ReadRawTagValues(file, extension, styleTagName)
            .SelectMany(value => GenreValueTokenizer.DecodeStorageList(value, storage));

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

    /// <summary>
    /// The handling routing transform, computed once from the provider lists.
    /// Default keeps Genre, Style and Mood in their own fields. The original
    /// eight Genre/Style options behave exactly as before (Mood untouched);
    /// the Mood options mirror the same patterns. Routing only transforms the
    /// incoming lists — each destination's selection, overwrite and merge
    /// settings still decide what is actually saved, and a cleared list means
    /// "write nothing", never "clear the stored field".
    /// </summary>
    private static (List<string> Genres, List<string> Styles, List<string> Moods) ApplyHandlingOptions(
        List<string> genres,
        List<string> styles,
        List<string> moods,
        string stylesOption)
    {
        switch ((stylesOption ?? string.Empty).ToLowerInvariant())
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
            case "onlymoods":
                genres = new List<string>();
                styles = new List<string>();
                break;
            case "mergemoodtogenres":
                var moodGenreSet = new HashSet<string>(genres, StringComparer.OrdinalIgnoreCase);
                genres.AddRange(moods.Where(moodGenreSet.Add));
                break;
            case "mergemoodtostyles":
                var moodStyleSet = new HashSet<string>(styles, StringComparer.OrdinalIgnoreCase);
                styles.AddRange(moods.Where(moodStyleSet.Add));
                break;
            case "moodtogenre":
                genres = moods.ToList();
                break;
            case "moodtostyle":
                styles = moods.ToList();
                break;
            case "genretomood":
                moods = genres.ToList();
                break;
            case "styletomood":
                moods = styles.ToList();
                break;
        }

        return (genres, styles, moods);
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
        var format = ResolveFormatName(extension);

        // Style and Mood are owned solely by the main provider writer (which
        // applies handling routing, per-field merge settings and, for
        // Audiomack, the confirmed Mood/Style separation). This pass must
        // never recompute or rewrite them, or it would undo that one
        // authoritative result. Every other custom tag below is unchanged.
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
