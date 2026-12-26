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
using Microsoft.Extensions.DependencyInjection;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using TagLib;
using IOFile = System.IO.File;
using DownloadLyricsService = DeezSpoTag.Services.Download.Utils.LyricsService;
using LyricsProviderRegistry = DeezSpoTag.Services.Download.Utils.LyricsProviderRegistry;

namespace DeezSpoTag.Web.Services.AutoTag;

public sealed partial class LocalAutoTagRunner : IAutoTagRunner
{

    public async Task<AutoTagRunResult> RunAsync(
        AutoTagRunRequest request,
        CancellationToken cancellationToken)
    {
        var jobId = request.JobId;
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _jobTokens[jobId] = linkedCts;
        var token = linkedCts.Token;
        PruneExpiredMatchCaches();
        var jobMatchCache = GetOrCreateMatchCache(jobId);

        try
        {
            await ArtistAliasGateway.EnsureLoadedAsync(token);
            var (runPlan, failure) = await PrepareAutoTagRunPlanAsync(jobId, request.RootPath, request.ConfigPath, token);
            if (failure != null)
            {
                return failure;
            }

            var plan = runPlan ?? throw new InvalidOperationException("AutoTag run plan was not prepared.");
            plan.IsResumedRun = request.ResumeCursor != null;
            LogShazamAvailability(plan, request.LogCallback);
            await ExecutePlatformPassesAsync(
                plan,
                jobMatchCache,
                request.StatusCallback,
                request.LogCallback,
                request.BatchCompletedCallback,
                request.BatchFindingsCallback,
                request.ResumeCursor,
                token);
            await ApplyPostLoopFallbackAsync(plan, token);
            PersistAlbumIdentities(plan);

            return AutoTagRunResult.Completed();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return AutoTagRunResult.Stopped();
        }
        catch (AutoTagRunPausedException ex)
        {
            // Typed outcome: the message is the pause reason, no string prefix needed.
            return AutoTagRunResult.Paused(ex.Message);
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogError(ex, "Local AutoTag run failed with an unexpected request cancellation.");
            return AutoTagRunResult.Failed(ex.ToString());
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogError(ex, "Local AutoTag run failed.");
            return AutoTagRunResult.Failed(ex.ToString());
        }
        finally
        {
            _jobMatchCaches.TryRemove(jobId, out _);
            _jobTokens.TryRemove(jobId, out _);
        }
    }

    private async Task<(AutoTagRunPlan? Plan, AutoTagRunResult? Failure)> PrepareAutoTagRunPlanAsync(
        string jobId,
        string rootPath,
        string configPath,
        CancellationToken token)
    {
        if (!IOFile.Exists(configPath))
        {
            return (null, AutoTagRunResult.Failed("Config not found."));
        }

        var configJson = await IOFile.ReadAllTextAsync(configPath, token);
        var config = NormalizeConfig(JsonSerializer.Deserialize<AutoTagRunnerConfig>(configJson, _jsonOptions));
        var targetPath = string.IsNullOrWhiteSpace(rootPath) ? config.Path : rootPath;
        if (string.IsNullOrWhiteSpace(targetPath) || !Directory.Exists(targetPath))
        {
            return (null, AutoTagRunResult.Failed("Target path not found."));
        }

        var matchingConfig = new AutoTagMatchingConfig
        {
            MatchDuration = config.MatchDuration,
            MaxDurationDifferenceSeconds = config.MaxDurationDifference,
            Strictness = config.Strictness,
            MultipleMatches = config.MultipleMatches,
            PreferredReleaseType = IsManualEnrichment(config)
                ? config.ManualReleasePreference
                : null,
            PreferAvailableRelease = IsManualEnrichment(config)
        };
        var settings = LoadRuntimeSettings(config.Technical, config);
        settings.DownloadLocation = targetPath;
        var shazamBehavior = ResolveShazamEnrichmentBehavior(config);
        LoadPersistedAlbumIdentities();
        var plan = new AutoTagRunPlan
        {
            JobId = jobId,
            ConfigPath = configPath,
            Config = config,
            TargetPath = targetPath,
            MatchingConfig = matchingConfig,
            EffectivePlatforms = BuildEffectivePlatforms(config, settings),
            PlatformSupportedTags = BuildPlatformSupportedTags(),
            Settings = settings,
            TagSettings = BuildTagSettings(config, settings),
            Files = ResolveTargetFiles(targetPath, config).ToList(),
            ShazamCache = new Dictionary<string, ShazamRecognitionInfo?>(StringComparer.OrdinalIgnoreCase),
            EnableShazamFallback = shazamBehavior.EnableFallback,
            ForceShazamMatch = shazamBehavior.ForceMatch,
            ShazamConflictResolution = IsShazamConflictResolution(config)
        };
        SeedPlanAlbumIdentities(plan);

        if (config.SkipTagged)
        {
            plan.PreSkippedFiles.UnionWith(plan.Files.Where(HasExistingTags));
        }

        if (IsLibraryWideEnhancementBatchingEnabled(config))
        {
            // Enhancement runs are alphabetical by main artist: wave 1 holds the files
            // the library DB flagged as missing core metadata plus files with unknown
            // artist/album tags; wave 2 holds the rest. Within a wave: main artist,
            // then album, then track number. Albums stay contiguous inside an artist
            // block so batch windows can still honor album boundaries.
            foreach (var file in plan.Files)
            {
                plan.ArtistSortMeta[file] = ReadArtistSortMeta(file);
            }

            var orderedFiles = OrderFilesForEnhancementRun(
                plan.Files,
                plan.ArtistSortMeta,
                BuildNormalizedPathSet(config.PriorityTargetFiles));
            plan.Files.Clear();
            plan.Files.AddRange(orderedFiles);
        }

        if (config.QueuedReleaseNumbering is { } queuedNumbers)
        {
            for (var index = 0; index < plan.Files.Count; index++)
            {
                if (queuedNumbers.TryGetValue(NormalizeOrderPath(plan.Files[index]), out var numbering))
                    plan.QueuedReleaseNumbers[index] = numbering;
            }
        }
        return (plan, null);
    }

    private async Task ExecutePlatformPassesAsync(
        AutoTagRunPlan plan,
        JobMatchCacheState jobMatchCache,
        Action<TaggingStatusWrap> statusCallback,
        Action<string> logCallback,
        Func<AutoTagCompletedBatch, CancellationToken, Task>? batchCompletedCallback,
        Action<int, int, IReadOnlyList<string>, IReadOnlyList<string>>? batchFindingsCallback,
        AutoTagResumeCursor? resumeCursor,
        CancellationToken token)
    {
        var resumeMismatchReason = GetResumeCheckpointMismatchReason(plan, resumeCursor);
        if (!string.IsNullOrWhiteSpace(resumeMismatchReason))
        {
            logCallback($"onetagger_autotag: resume checkpoint adjusted ({resumeMismatchReason})");
        }

        var (startPlatformIndex, startFileIndex) = ResolveResumeStartIndices(
            plan,
            resumeCursor,
            preferPathAnchor: true);
        var (passPlatformStart, passFileStart) = (startPlatformIndex, startFileIndex);

        // Mid-run pickup: files added while the run is in progress join the run when
        // their artist sorts after the current position, and are deferred to an
        // alphabetical end-wave when their position was already passed.
        var scheduler = new EnhancementPickupScheduler(plan, logCallback);
        var execution = new PlatformPassExecutionContext(
            plan,
            jobMatchCache,
            statusCallback,
            logCallback,
            scheduler,
            token);
        while (true)
        {
            var currentPassFileCount = plan.FileCount;
            if (IsManualEnrichment(plan.Config))
            {
                await PrepareExternalFileEnrichmentAsync(plan, jobMatchCache, statusCallback, logCallback, token);
                OrganizeExternalFileBatchBeforeTagging(
                    plan,
                    0,
                    currentPassFileCount,
                    logCallback,
                    token);
            }
            if (IsLibraryWideEnhancementBatchingEnabled(plan.Config))
            {
                await ExecuteLibraryWideEnhancementBatchesAsync(
                    execution,
                    new EnhancementBatchPassOptions(
                        new PlatformPassRange(passPlatformStart, passFileStart, currentPassFileCount),
                        batchCompletedCallback,
                        batchFindingsCallback));
            }
            else
            {
                await ExecutePlainPlatformPassAsync(
                    execution,
                    new PlatformPassRange(passPlatformStart, passFileStart, currentPassFileCount));
            }

            if (!scheduler.BeginNextPass(plan, logCallback))
            {
                break;
            }

            passPlatformStart = 0;
            passFileStart = currentPassFileCount;
        }
    }

    private async Task ExecutePlainPlatformPassAsync(
        PlatformPassExecutionContext execution,
        PlatformPassRange passRange)
    {
        var (startPlatformIndex, startFileIndex, passFileCount) = passRange;
        var plan = execution.Plan;
        var jobMatchCache = execution.JobMatchCache;
        var statusCallback = execution.StatusCallback;
        var logCallback = execution.LogCallback;
        var scheduler = execution.Scheduler;
        var token = execution.Token;
        for (var platformIndex = startPlatformIndex; platformIndex < plan.PlatformCount; platformIndex++)
        {
            token.ThrowIfCancellationRequested();
            var platform = plan.EffectivePlatforms[platformIndex];
            logCallback($"{AutoTagProtocol.LogMarker} {AutoTagProtocol.StartingPlatformMessage}{platform}");

            var fileStart = platformIndex == startPlatformIndex ? startFileIndex : 0;
            for (var fileIndex = fileStart; fileIndex < passFileCount; fileIndex++)
            {
                token.ThrowIfCancellationRequested();
                if (plan.ReviewedFiles.Contains(plan.Files[fileIndex]))
                {
                    continue;
                }

                var context = new AutoTagFileRunContext
                {
                    Plan = plan,
                    JobMatchCache = jobMatchCache,
                    Platform = platform,
                    PlatformIndex = platformIndex,
                    FileIndex = fileIndex,
                    File = plan.Files[fileIndex],
                    Progress = ComputeOverallProgress(platformIndex, fileIndex, plan.PlatformCount, passFileCount),
                    NextPlatformIndex = ComputeNextPlatformIndex(platformIndex, fileIndex, plan.PlatformCount, passFileCount),
                    NextFileIndex = ComputeNextFileIndex(fileIndex, passFileCount),
                    StatusCallback = statusCallback,
                    LogCallback = logCallback,
                    Token = token
                };
                await ProcessPlatformFileAsync(context);
            }

            scheduler.ScanIfDue(Math.Min(passFileCount, plan.FileCount) - 1, token);
        }

        await ReconcileBatchAlbumIdentitiesAsync(plan, 0, passFileCount, logCallback, token);
    }

    private async Task ExecuteLibraryWideEnhancementBatchesAsync(
        PlatformPassExecutionContext execution,
        EnhancementBatchPassOptions options)
    {
        var (startPlatformIndex, startFileIndex, passFileCount) = options.Range;
        var batchCompletedCallback = options.BatchCompletedCallback;
        var batchFindingsCallback = options.BatchFindingsCallback;
        var plan = execution.Plan;
        var logCallback = execution.LogCallback;
        var token = execution.Token;
        if (startPlatformIndex >= plan.PlatformCount)
        {
            return;
        }

        var batchSize = Math.Max(1, plan.Config.LibraryWideEnhancementBatchSize ?? DefaultLibraryWideEnhancementBatchSize);
        // The pass works on a frozen snapshot; mid-run pickups are appended between passes.
        var ranges = BuildLibraryWideEnhancementBatchRanges(plan.Files, passFileCount, batchSize);

        // Resume inside the range that contains the checkpoint's file index.
        var resumeRangeIndex = ranges.FindIndex(range => startFileIndex < range.End);
        if (resumeRangeIndex < 0)
        {
            return;
        }

        for (var rangeIndex = resumeRangeIndex; rangeIndex < ranges.Count; rangeIndex++)
        {
            var (batchStart, batchEnd) = ranges[rangeIndex];
            var firstPlatformIndex = rangeIndex == resumeRangeIndex ? startPlatformIndex : 0;
            var rangeFileStart = rangeIndex == resumeRangeIndex ? Math.Max(startFileIndex, batchStart) : batchStart;

            // The whole batch is identified and organized as one album group BEFORE any platform writes a
            // tag. Without this, each file was materialized immediately before its own tag write, so track
            // one was moved and tagged while track two was still being identified - and track two could
            // resolve to a different folder. The album then arrives split across two directories, each with
            // a partial set of tags.
            OrganizeExternalFileBatchBeforeTagging(
                plan,
                batchStart,
                batchEnd,
                logCallback,
                token,
                organize: firstPlatformIndex == 0);

            for (var platformIndex = firstPlatformIndex; platformIndex < plan.PlatformCount; platformIndex++)
            {
                token.ThrowIfCancellationRequested();
                var platform = plan.EffectivePlatforms[platformIndex];
                logCallback($"{AutoTagProtocol.LogMarker} {AutoTagProtocol.StartingPlatformMessage}{platform}");

                var fileStart = platformIndex == firstPlatformIndex ? rangeFileStart : batchStart;
                foreach (var fileIndex in Enumerable.Range(fileStart, batchEnd - fileStart)
                             .Where(index => ShouldProcessEnhancementBatchFile(plan, index, token)))
                {
                    token.ThrowIfCancellationRequested();
                    var (nextPlatformIndex, nextFileIndex) = ComputeBatchNextIndices(
                        platformIndex,
                        fileIndex,
                        batchStart,
                        batchEnd,
                        plan.PlatformCount,
                        passFileCount);
                    var context = new AutoTagFileRunContext
                    {
                        Plan = plan,
                        JobMatchCache = execution.JobMatchCache,
                        Platform = platform,
                        PlatformIndex = platformIndex,
                        FileIndex = fileIndex,
                        File = plan.Files[fileIndex],
                        Progress = ComputeBatchOverallProgress(batchStart, batchEnd, platformIndex, fileIndex, plan.PlatformCount, plan.FileCount),
                        NextPlatformIndex = nextPlatformIndex,
                        NextFileIndex = nextFileIndex,
                        StatusCallback = execution.StatusCallback,
                        LogCallback = logCallback,
                        Token = token,
                        // True album-boundary batch position for the progress display.
                        BatchNumber = rangeIndex + 1,
                        BatchCount = ranges.Count,
                        BatchSize = batchEnd - batchStart,
                        BatchProcessed = fileIndex - batchStart + 1,
                        RecordBatchFindings = batchFindingsCallback is null
                            ? null
                            : signatures => batchFindingsCallback(rangeIndex + 1, ranges.Count, signatures,
                                plan.Files.GetRange(batchStart, batchEnd - batchStart))
                    };
                    await ProcessPlatformFileAsync(context).ConfigureAwait(false);
                }
            }

            await ReconcileBatchAlbumIdentitiesAsync(plan, batchStart, batchEnd, logCallback, token).ConfigureAwait(false);
            if (batchCompletedCallback != null)
            {
                // Album-coherent batch: the sidecar/refresh hook sees complete albums.
                var batchFiles = plan.Files.GetRange(batchStart, batchEnd - batchStart);
                await batchCompletedCallback(
                    new AutoTagCompletedBatch(rangeIndex + 1, ranges.Count, batchFiles),
                    token).ConfigureAwait(false);
            }

            execution.Scheduler.ScanIfDue(batchEnd - 1, token);
        }
    }

    private static bool ShouldProcessEnhancementBatchFile(
        AutoTagRunPlan plan,
        int fileIndex,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return !plan.ReviewedFiles.Contains(plan.Files[fileIndex]);
    }

    private static (int PlatformIndex, int FileIndex) ComputeBatchNextIndices(
        int platformIndex,
        int fileIndex,
        int batchStart,
        int batchEnd,
        int platformCount,
        int passFileCount)
    {
        var nextFileIndex = fileIndex + 1;
        if (nextFileIndex < batchEnd)
        {
            return (platformIndex, nextFileIndex);
        }

        var nextPlatformIndex = platformIndex + 1;
        if (nextPlatformIndex < platformCount)
        {
            return (nextPlatformIndex, batchStart);
        }

        return batchEnd >= passFileCount
            ? (platformCount, 0)
            : (0, batchEnd);
    }

    private static bool IsLibraryWideEnhancementBatchingEnabled(AutoTagRunnerConfig config)
        => !IsManualEnrichment(config) && (config.LibraryWideEnhancementBatchSize ?? 0) > 0;

    /// <summary>
    /// Two-wave enhancement order: wave 1 = files flagged missing core metadata by the
    /// library DB plus files with unknown artist/album tags; wave 2 = everything else.
    /// Within a wave: main artist, album, track number, path — all alphabetical.
    /// </summary>
    private static List<string> OrderFilesForEnhancementRun(
        IReadOnlyList<string> files,
        IReadOnlyDictionary<string, ArtistSortMeta> meta,
        HashSet<string> priorityPaths)
    {
        ArtistSortMeta MetaFor(string file) =>
            meta.TryGetValue(file, out var value) ? value : new ArtistSortMeta(string.Empty, string.Empty, null, true);

        IEnumerable<string> Ordered(IEnumerable<string> source) => source
            .Select(file => (File: file, Meta: MetaFor(file)))
            .OrderBy(item => item.Meta.ArtistKey, StringComparer.Ordinal)
            .ThenBy(item => item.Meta.AlbumKey, StringComparer.Ordinal)
            .ThenBy(item => item.Meta.TrackNumber ?? int.MaxValue)
            .ThenBy(item => item.File, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.File);

        var wave1 = new List<string>();
        var wave2 = new List<string>();
        foreach (var file in files)
        {
            var isPriority = priorityPaths.Contains(NormalizeOrderPath(file)) || MetaFor(file).WeakIdentity;
            (isPriority ? wave1 : wave2).Add(file);
        }

        return Ordered(wave1).Concat(Ordered(wave2)).ToList();
    }

    /// <summary>
    /// Contiguous batch ranges of at most <paramref name="batchSize"/> files, extended
    /// past the limit only to finish the album that is currently being processed
    /// ("active album"). With the album-major sort this makes every batch a set of
    /// complete albums — an album is never split across batches.
    /// </summary>
    internal static List<(int Start, int End)> BuildLibraryWideEnhancementBatchRanges(
        IReadOnlyList<string> files,
        int batchSize)
    {
        return BuildLibraryWideEnhancementBatchRanges(files, files.Count, batchSize);
    }

    internal static List<(int Start, int End)> BuildLibraryWideEnhancementBatchRanges(
        IReadOnlyList<string> files,
        int fileCount,
        int batchSize)
        => EnhancementBatchPlanner.BuildRanges(files, fileCount, batchSize);

    /// <summary>Organizes the already-verified release groups before tag application, without new lookups.</summary>
    private static void OrganizeExternalFileBatchBeforeTagging(
        AutoTagRunPlan plan,
        int batchStart,
        int batchEnd,
        Action<string> logCallback,
        CancellationToken token,
        bool organize = true)
    {
        if (!organize
            || !IsExternalFileOrganizationRun(plan.Config.ManualReleasePreference, plan.Config.ManualDestinationFolderId)
            || plan.Config.MaterializeToTemplatePath != true)
        {
            return;
        }

        var recognized = CollectPreparedExternalFiles(plan, batchStart, batchEnd, token);
        if (recognized.Count == 0)
        {
            return;
        }

        // Group by the album identity each accepted match established. Tracks of one release share a key and
        // therefore share a root; different releases stay apart.
        foreach (var group in GroupPreparedExternalFiles(plan, recognized).Values)
        {
            token.ThrowIfCancellationRequested();
            OrganizeExternalFileAlbumGroup(plan, group, recognized, logCallback);
        }
    }

    private static Dictionary<int, (AutoTagAudioInfo Info, AutoTagTrack Track)> CollectPreparedExternalFiles(
        AutoTagRunPlan plan,
        int batchStart,
        int batchEnd,
        CancellationToken token)
    {
        var recognized = new Dictionary<int, (AutoTagAudioInfo Info, AutoTagTrack Track)>();
        for (var fileIndex = batchStart; fileIndex < batchEnd; fileIndex++)
        {
            token.ThrowIfCancellationRequested();
            if (plan.OrganizedFileIndices.Contains(fileIndex))
            {
                // Already organized by an earlier pass or an earlier attempt of this run.
                continue;
            }

            var path = plan.Files[fileIndex];
            if (plan.PreSkippedFiles.Contains(path)
                || plan.ReviewedFiles.Contains(path)
                || plan.MaterializedManualPaths.ContainsKey(fileIndex))
            {
                continue;
            }

            var accepted = GetPreparedExternalRelease(plan, fileIndex, token);
            if (accepted is not null)
            {
                recognized[fileIndex] = (accepted.Value.Info, accepted.Value.Track);
            }
        }

        return recognized;
    }

    private static Dictionary<string, List<int>> GroupPreparedExternalFiles(
        AutoTagRunPlan plan,
        Dictionary<int, (AutoTagAudioInfo Info, AutoTagTrack Track)> recognized)
    {
        var groups = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var fileIndex in recognized.Keys)
        {
            var key = plan.AlbumReleaseContexts.TryGetValue(fileIndex, out var releaseContext)
                ? releaseContext.ReleaseKey
                : $"file:{fileIndex}";
            if (!groups.TryGetValue(key, out var members))
            {
                members = [];
                groups[key] = members;
            }

            members.Add(fileIndex);
        }

        return groups;
    }

    /// <summary>
    ///     Moves one recognized album group into a single shared root, applying templates to the whole group.
    /// </summary>
    private static void OrganizeExternalFileAlbumGroup(
        AutoTagRunPlan plan,
        List<int> group,
        Dictionary<int, (AutoTagAudioInfo Info, AutoTagTrack Track)> recognized,
        Action<string> logCallback)
    {
        // One root for the entire group, decided before anything moves.
        var sharedRoot = ResolveSharedAlbumRoot(
            [.. group.Select(index => plan.AlbumReleaseContexts.TryGetValue(index, out var ctx) ? ctx.AlbumRoot : null)],
            plan.TargetPath);

        if (string.IsNullOrWhiteSpace(sharedRoot))
        {
            return;
        }

        var moved = 0;
        foreach (var fileIndex in group)
        {
            var sourcePath = plan.Files[fileIndex];
            var recognized1 = recognized[fileIndex];

            // The album templates are applied to the group at once, and the established root keeps every
            // member on the same folder and disc.
            var materializedPath = MaterializeFileToTemplatePath(
                sourcePath,
                recognized1.Track,
                plan.Config,
                plan.Settings,
                plan.TagSettings,
                sharedRoot);

            plan.MaterializedManualPaths[fileIndex] = materializedPath;
            plan.Files[fileIndex] = materializedPath;
            plan.OrganizedFileIndices.Add(fileIndex);
            PersistManualMaterializedTargetPath(plan, sourcePath, materializedPath);

            if (!PathsReferToSameFile(sourcePath, materializedPath))
            {
                moved++;
            }
        }

        logCallback(
            $"onetagger_autotag: organized album group of {group.Count} file(s) into {sharedRoot} before tagging ({moved} moved)");
    }

    /// <summary>Fingerprints external audio and resolves providers once, in platform-major order.</summary>
    private async Task PrepareExternalFileEnrichmentAsync(
        AutoTagRunPlan plan, JobMatchCacheState jobMatchCache,
        Action<TaggingStatusWrap> statusCallback, Action<string> logCallback, CancellationToken token)
    {
        var pending = Enumerable.Range(0, plan.FileCount)
            .Where(index => !plan.PreparedExternalFiles.Contains(index)
                && !plan.PreSkippedFiles.Contains(plan.Files[index])
                && !plan.ReviewedFiles.Contains(plan.Files[index])).ToList();
        if (pending.Count == 0) return;

        // Every audio file is fingerprinted before any catalog lookup or tag write.
        foreach (var index in pending)
        {
            if (TryApplyShazamAndPrepareExternalAudio(plan, index, statusCallback, logCallback, token))
            {
                RestoreTrustedCoreIdentity(plan.OriginalManualInfo[index], plan.ResolvedManualInfo[index], plan.Files[index]);
            }
        }

        // Provider-major acquisition happens once. Tagging and organization consume these results,
        // including misses and failures, rather than running a second set of lookups.
        pending.RemoveAll(index => plan.ReviewedFiles.Contains(plan.Files[index]));
        var verified = pending.ToDictionary(index => index,
            _ => new List<(string Platform, AutoTagMatchResult Match)>());
        for (var platformIndex = 0; platformIndex < plan.PlatformCount; platformIndex++)
        {
            var platform = plan.EffectivePlatforms[platformIndex];
            if (IsLyricsOnlyPlatform(platform) || platform == GenreIntelligencePlatform) continue;
            logCallback($"onetagger_autotag: resolving {platform} for {pending.Count} fingerprinted file(s)");
            foreach (var index in pending)
            {
                token.ThrowIfCancellationRequested();
                var context = new AutoTagFileRunContext
                {
                    Plan = plan, JobMatchCache = jobMatchCache, Platform = platform,
                    PlatformIndex = platformIndex, FileIndex = index, File = plan.Files[index], Progress = 0,
                    NextPlatformIndex = platformIndex, NextFileIndex = index,
                    StatusCallback = statusCallback, LogCallback = logCallback, Token = token
                };
                var match = await ResolvePreparedExternalMatchAsync(context).ConfigureAwait(false);
                plan.ExternalMatchResults[(index, platform)] = match;
                plan.ExternalMatchFailures[(index, platform)] = (context.MatchFailureOutcome, context.MatchFailureMessage);
                if (match is not null) verified[index].Add((platform, match));
            }
        }
        foreach (var index in pending)
        {
            SelectExternalReleaseForFile(
                plan,
                index,
                verified[index],
                jobMatchCache,
                statusCallback,
                logCallback,
                token);
            plan.PreparedExternalFiles.Add(index);
        }
    }

    private bool TryApplyShazamAndPrepareExternalAudio(
        AutoTagRunPlan plan,
        int index,
        Action<TaggingStatusWrap> statusCallback,
        Action<string> logCallback,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var file = plan.Files[index];
        var original = BuildAudioInfo(
            file,
            plan.TargetPath,
            plan.Config.ParseFilename,
            plan.Config.TracknameTemplate,
            plan.Config.TitleRegex);
        plan.OriginalManualInfo[index] = CloneAudioInfo(original);
        var working = CloneAudioInfo(original);
        EmitExternalFingerprintStatus(plan, index, file, "Fingerprinting audio", false, statusCallback);
        logCallback($"onetagger_autotag: fingerprinting {index + 1}/{plan.FileCount}: {Path.GetFileName(file)}");
        var recognition = TryApplyShazam(
            new ShazamEnrichmentContext(
                file,
                working,
                plan.Config,
                EnableShazamFallback: true,
                ForceShazamMatch: true,
                plan.ShazamCache,
                logCallback),
            token);
        if (recognition.IsFatal)
        {
            throw new AutoTagRunPausedException(recognition.Error ?? "Shazam is unavailable.");
        }

        var fingerprintUnverified = recognition.FailureKind == ShazamFailureKind.Infrastructure;
        EmitExternalFingerprintStatus(
            plan,
            index,
            file,
            recognition.UsedShazam ? "Audio fingerprint identified"
                : fingerprintUnverified ? "Audio fingerprint unavailable; match not verified"
                : "No audio fingerprint match",
            recognition.UsedShazam,
            statusCallback,
            recognition.UsedShazam ? "fingerprint_identified"
                : fingerprintUnverified ? "fingerprint_unverified" : "fingerprint_no_match");
        if (recognition.UsedShazam)
        {
            plan.ShazamIdentifiedFiles.Add(index);
        }
        else
        {
            logCallback(fingerprintUnverified
                ? $"onetagger_autotag: fingerprint unavailable for {Path.GetFileName(file)}; provider matches still require recording verification"
                : $"onetagger_autotag: fingerprint found no recording for {Path.GetFileName(file)}; provider matches still require recording verification");
        }

        if ((recognition.UsedShazam || recognition.FailureKind == ShazamFailureKind.IdentityConflict)
            && HasTrustworthyEmbeddedIdentity(original, file))
        {
            var fingerprintMatch = new AutoTagMatchResult
            {
                Track = new AutoTagTrack { Title = working.Title, Artists = working.Artists.ToList() }
            };
            var conflict = recognition.FailureKind == ShazamFailureKind.IdentityConflict
                ? recognition.Error
                : EvaluateGlobalMismatchGuard(original, fingerprintMatch, plan.MatchingConfig);
            if (!string.IsNullOrWhiteSpace(conflict))
            {
                plan.ReviewedFiles.Add(file);
                plan.PreparedExternalFiles.Add(index);
                logCallback($"onetagger_autotag: fingerprint conflicts with embedded identity for {Path.GetFileName(file)}: {conflict}; file preserved for review");
                EmitExternalFingerprintStatus(
                    plan,
                    index,
                    file,
                    "Audio fingerprint conflicts with the file's existing identity.",
                    true,
                    statusCallback,
                    "fingerprint_conflict",
                    ShazamConflictReview(original, recognition));
                return false;
            }
        }

        plan.ResolvedManualInfo[index] = CloneAudioInfo(working);
        return true;
    }

    private static void EmitExternalFingerprintStatus(
        AutoTagRunPlan plan,
        int index,
        string file,
        string message,
        bool usedShazam,
        Action<TaggingStatusWrap> statusCallback,
        string? outcome = null,
        AutoTagReviewMetadata? review = null)
    {
        statusCallback(new TaggingStatusWrap
        {
            Platform = ShazamPlatform,
            Progress = 0,
            PlatformIndex = 0,
            PlatformCount = plan.PlatformCount,
            FileIndex = index,
            FileCount = plan.FileCount,
            NextPlatformIndex = 0,
            NextFileIndex = 0,
            Status = new TaggingStatus
            {
                Status = outcome == "fingerprint_conflict" ? "review" : "processing",
                Path = file,
                Message = message,
                RecognitionStrategy = "fingerprint",
                SourceTitle = review?.SourceTitle,
                SourceArtist = review?.SourceArtist,
                SourceAlbum = review?.SourceAlbum,
                SourceIsrc = review?.SourceIsrc,
                SourceDurationSeconds = review?.SourceDurationSeconds,
                CandidateTitle = review?.CandidateTitle,
                CandidateArtist = review?.CandidateArtist,
                CandidateAlbum = review?.CandidateAlbum,
                CandidateIsrc = review?.CandidateIsrc,
                CandidateDurationSeconds = review?.CandidateDurationSeconds,
                DestinationFolderId = plan.Config.ManualDestinationFolderId
                    ?? plan.Config.DestinationFolderId
                    ?? plan.Config.DestinationFolderScopes?.FirstOrDefault()?.Id,
                UsedShazam = usedShazam,
                Outcome = outcome
            }
        });
    }

    private async Task<AutoTagMatchResult?> ResolvePreparedExternalMatchAsync(AutoTagFileRunContext context)
    {
        var plan = context.Plan;
        var original = plan.OriginalManualInfo[context.FileIndex];
        var info = context.Platform == ShazamPlatform
                   && IsTrustedSourceIdentity(original, context.File, plan.Config)
            ? CloneAudioInfo(original)
            : CloneAudioInfo(plan.ResolvedManualInfo[context.FileIndex]);
        var match = await ResolvePlatformMatchAsync(context, PrepareProviderMatchInfo(context, info)).ConfigureAwait(false);
        var validation = HasTrustworthyEmbeddedIdentity(original, context.File)
            ? original
            : plan.ResolvedManualInfo[context.FileIndex];
        return match is not null && !IsAcceptableFirstMatch(context, validation, match)
            ? null
            : match;
    }

    private static void SelectExternalReleaseForFile(
        AutoTagRunPlan plan,
        int index,
        List<(string Platform, AutoTagMatchResult Match)> verified,
        JobMatchCacheState jobMatchCache,
        Action<TaggingStatusWrap> statusCallback,
        Action<string> logCallback,
        CancellationToken token)
    {
        var selected = SelectExternalRelease(
            verified.Select(item => item.Match).ToList(),
            plan.Config.ManualReleasePreference);
        if (selected is null)
        {
            return;
        }

        var preferredFound = AutoTagReleaseCategory.MatchesPreference(
            selected.Track.ReleaseType,
            selected.Track.TrackTotal,
            plan.Config.ManualReleasePreference);
        var incompleteAvailability = plan.ExternalMatchFailures.Any(item => item.Key.FileIndex == index
            && item.Value.Outcome is ProviderErrorOutcome or "provider_timeout" or "provider_unavailable" or "not_configured");
        if (!preferredFound && incompleteAvailability)
        {
            logCallback($"onetagger_autotag: release selection unresolved for {Path.GetFileName(plan.Files[index])}: a provider failed; absence of the preferred release is not established");
            plan.ReviewedFiles.Add(plan.Files[index]);
            statusCallback(new TaggingStatusWrap
            {
                Platform = ShazamPlatform,
                Progress = 0,
                FileIndex = index,
                FileCount = plan.FileCount,
                NextPlatformIndex = 0,
                NextFileIndex = 0,
                Status = new TaggingStatus
                {
                    Status = "review",
                    Path = plan.Files[index],
                    Message = "Release selection could not be verified because a provider failed.",
                    Outcome = ProviderErrorOutcome,
                    UsedShazam = plan.ShazamIdentifiedFiles.Contains(index)
                }
            });
            return;
        }

        var source = verified.Find(item => ReferenceEquals(item.Match, selected));
        if (source.Match is null)
        {
            throw new InvalidOperationException("Selected external release was not present in the verified matches.");
        }
        var selectionContext = new AutoTagFileRunContext
        {
            Plan = plan,
            JobMatchCache = jobMatchCache,
            Platform = source.Platform,
            PlatformIndex = plan.EffectivePlatforms.IndexOf(source.Platform),
            FileIndex = index,
            File = plan.Files[index],
            Progress = 0,
            NextPlatformIndex = 0,
            NextFileIndex = index,
            StatusCallback = statusCallback,
            LogCallback = logCallback,
            Token = token
        };
        var (identity, authoritative) = ResolveCapturedIdentity(selectionContext, selected);
        if (plan.QueuedReleaseNumbers.TryGetValue(index, out var numbering)
            && !ApplyQueuedReleaseNumbering(selected.Track, numbering))
        {
            identity = WithoutAlbumIdentity(identity);
        }
        else
        {
            ApplyAlbumIdentityConsensus(
                selectionContext, plan.OriginalManualInfo[index], selected.Track, identity,
                hasAuthoritativeProviderResult: authoritative);
        }
        selected.ProviderIdentity = identity;
        plan.ExternalReleaseMatches[index] = source;
        plan.FrozenManualReleases[index] = ManualReleaseIdentity.FromTrack(selected.Track);
        ConfirmPreparedReleaseIdentities(selectionContext, verified);
        logCallback($"onetagger_autotag: selected {selected.Track.ReleaseType ?? "unclassified"} release '{selected.Track.Album}' for {Path.GetFileName(plan.Files[index])} via {source.Platform}; preferred {plan.Config.ManualReleasePreference}");
    }

    internal static AutoTagMatchResult? SelectExternalRelease(IReadOnlyList<AutoTagMatchResult> verified, string? preference)
    {
        foreach (var match in verified)
        {
            if (AutoTagReleaseCategory.MatchesPreference(
                    match.Track.ReleaseType,
                    match.Track.TrackTotal,
                    preference))
            {
                return match;
            }
        }

        foreach (var match in verified)
        {
            if (AutoTagReleaseCategory.Resolve(match.Track.ReleaseType, match.Track.TrackTotal) is not null)
            {
                return match;
            }
        }

        return verified.Count > 0 ? verified[0] : null;
    }

    private static (AutoTagAudioInfo Info, AutoTagTrack Track)? GetPreparedExternalRelease(
        AutoTagRunPlan plan, int fileIndex, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!plan.ExternalReleaseMatches.TryGetValue(fileIndex, out var selected))
        {
            return null;
        }

        // The verified release, not a new per-file search, supplies the organization metadata.
        return (CloneAudioInfo(plan.ResolvedManualInfo[fileIndex]), selected.Match.Track);
    }

    /// <summary>
    ///     Whether a candidate clears every guard that decides it is this file's identity.
    /// </summary>
    /// <remarks>
    ///     Deliberately the same set the tagging path applies, and deliberately silent: nothing is emitted
    ///     here, because a rejected candidate is not an outcome. The tagging pass will reach the same verdict
    ///     on its own and report it normally.
    /// </remarks>
    private static bool IsAcceptableFirstMatch(
        AutoTagFileRunContext context,
        AutoTagAudioInfo validationInfo,
        AutoTagMatchResult match)
    {
        if (string.Equals(context.Platform, BoomplayPlatform, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(EvaluateBoomplayReliabilityGuard(validationInfo, match, context.Plan.MatchingConfig)))
        {
            return false;
        }

        if (!context.Plan.MatchingConfig.PreferAvailableRelease
            && !AutoTagReleaseCategory.MatchesPreference(
                match.Track.ReleaseType,
                match.Track.TrackTotal,
                context.Plan.Config.ManualReleasePreference))
        {
            return false;
        }

        if (context.Plan.MatchingConfig.PreferAvailableRelease
            && HasDurationMismatch(validationInfo.DurationSeconds, match.Track.Duration,
                context.Plan.MatchingConfig.MaxDurationDifferenceSeconds))
        {
            // An ID or shared ISRC cannot make a different-length recording eligible.
            return false;
        }

        var validationBasis = validationInfo;
        var mismatch = context.Plan.ShazamIdentifiedFiles.Contains(context.FileIndex)
            ? EvaluateVerifiedRecordingMismatchGuard(validationBasis, match, context.Plan.MatchingConfig,
                requireRecordingComparison: true)
            : EvaluateGlobalMismatchGuard(validationBasis, match, context.Plan.MatchingConfig, context.File,
                treatSourceAsUntrusted: !HasTrustworthyEmbeddedIdentity(validationBasis, context.File));
        if (!string.IsNullOrWhiteSpace(mismatch))
        {
            return false;
        }

        // An edition conflict is only fatal when the profile opts into reviewing it.
        if (PreserveAlbumEditionIdentity(validationBasis, match.Track)
            && context.Plan.Config.EditionConflictReview == true)
        {
            return false;
        }

        if (context.Plan.QueuedReleaseNumbers.TryGetValue(context.FileIndex, out var numbering))
        {
            ApplyQueuedReleaseNumbering(match.Track, numbering);
        }

        return true;
    }

    private async Task ProcessPlatformFileAsync(AutoTagFileRunContext context)
    {
        await ArtistAliasGateway.EnsureLoadedAsync(context.Token);
        if (TryHandlePreSkippedFile(context))
        {
            return;
        }

        // Genre Intelligence is the terminal stage only: providers fetch and
        // write first, and only then does the genre-intelligence platform read
        // the resulting file and clean it up. Nothing Genre Intelligence needs
        // (snapshot, settings, taxonomy) may authorize, block, skip or alter
        // ordinary provider execution, so there is deliberately no Genre
        // Intelligence preparation on the provider path. The one thing taken
        // here is an in-memory, database-independent observation of the file's
        // current semantic tags, used at the terminal stage as original values
        // on a fresh run; its absence never stops a provider.
        if (context.Plan.Config.GenreIntelligence?.Enabled == true
            && string.Equals(context.Platform, GenreIntelligencePlatform, StringComparison.OrdinalIgnoreCase))
        {
            await ProcessGenreIntelligenceAsync(context).ConfigureAwait(false);
            return;
        }

        CaptureOriginalSemanticObservation(context);

        var tagPlan = BuildProviderTagPlan(context);
        // Identical with Genre Intelligence enabled or disabled: a provider
        // with no eligible configured fields is skipped without a match call
        // either way. Enabling the terminal stage must never change provider
        // execution.
        if (tagPlan.Eligible.Count == 0)
        {
            EmitSkippedStatus(
                context,
                "provider has no eligible configured fields for this file",
                outcome: "no_eligible_tags",
                tagPlan: tagPlan);
            return;
        }

        var (validationInfo, info, usedShazamForStatus, isManualEnrichment) = PreparePlatformFileMatchInfo(context);

        if (context.Plan.ReviewedFiles.Contains(context.File)) return;

        // Shared optional details are independent of the selected matching provider.
        // Reuse the recognition cache above; an outage never changes the match/review decision.
        await GetSharedSongDetailsAsync(context);

        var identityIsTrusted = IsTrustedSourceIdentity(validationInfo, context.File, context.Plan.Config);
        var matchInfo = string.Equals(context.Platform, ShazamPlatform, StringComparison.OrdinalIgnoreCase)
            && identityIsTrusted
            ? validationInfo
            : info;
        matchInfo = PrepareProviderMatchInfo(context, matchInfo);
        var match = await ResolvePlatformMatchAsync(context, matchInfo);
        if (match == null)
        {
            if (string.Equals(context.MatchFailureOutcome, "provider_error", StringComparison.Ordinal))
            {
                EmitErrorStatus(
                    context,
                    context.MatchFailureMessage ?? "provider request failed",
                    usedShazamForStatus,
                    ProviderErrorOutcome,
                    tagPlan);
                return;
            }

            if (context.MatchFailureOutcome is null && context.Platform is "audiomack" or "lastfm")
            {
                context.MatchFailureOutcome = "no_verified_metadata";
                context.MatchFailureMessage = "No verified recording with usable metadata was found.";
            }

            if (isManualEnrichment
                && IsLastPlatform(context)
                && !WasTaggedByAnyPlatform(context))
            {
                EmitReviewStatus(
                    context,
                    $"No {context.Plan.Config.ManualReleasePreference} release could be resolved.",
                    usedShazamForStatus,
                    AutoTagReviewMetadata.FromSourceOnly(validationInfo),
                    context.MatchFailureOutcome ?? "not_in_catalog",
                    tagPlan);
                context.Plan.ReviewedFiles.Add(context.File);
            }
            else
            {
                EmitSkippedStatus(
                    context,
                    context.MatchFailureMessage ?? "no match",
                    usedShazamForStatus,
                    context.MatchFailureOutcome ?? "not_in_catalog",
                    tagPlan);
            }
            return;
        }

        await ApplyResolvedMatchAsync(context, info, validationInfo, match, usedShazamForStatus, tagPlan);
    }

    private (AutoTagAudioInfo ValidationInfo, AutoTagAudioInfo Info, bool UsedShazam, bool IsManualEnrichment) PreparePlatformFileMatchInfo(
        AutoTagFileRunContext context)
    {
        var isManualEnrichment = IsManualEnrichment(context.Plan.Config);
        AutoTagAudioInfo? cachedManualInfo = null;
        var firstManualPass = !isManualEnrichment
            || !context.Plan.ResolvedManualInfo.TryGetValue(context.FileIndex, out cachedManualInfo);
        var validationInfo = firstManualPass
            ? BuildAudioInfo(
                context.File,
                context.Plan.TargetPath,
                context.Plan.Config.ParseFilename,
                context.Plan.Config.TracknameTemplate,
                context.Plan.Config.TitleRegex)
            : CloneAudioInfo(context.Plan.OriginalManualInfo[context.FileIndex]);
        var info = firstManualPass
            ? CloneAudioInfo(validationInfo)
            : CloneAudioInfo(cachedManualInfo
                ?? throw new InvalidOperationException("Prepared external-file metadata is missing."));
        if (context.Plan.QueuedReleaseNumbers.TryGetValue(context.FileIndex, out var numbering))
        {
            validationInfo.TrackNumber = info.TrackNumber = numbering.TrackNumber;
            if (!string.IsNullOrWhiteSpace(numbering.Album)) validationInfo.Album = info.Album = numbering.Album;
        }
        var shazamResult = firstManualPass
            ? TryApplyShazam(
                new ShazamEnrichmentContext(
                    context.File,
                    info,
                    context.Plan.Config,
                    context.Plan.EnableShazamFallback,
                    context.Plan.ForceShazamMatch,
                    context.Plan.ShazamCache,
                    context.LogCallback),
                context.Token)
            : new ShazamEnrichmentResult(
                context.Plan.ShazamIdentifiedFiles.Contains(context.FileIndex),
                null,
                false);
        if (shazamResult.IsFatal)
        {
            throw new AutoTagRunPausedException(shazamResult.Error ?? "Shazam is unavailable.");
        }

        if (shazamResult.FailureKind == ShazamFailureKind.IdentityConflict)
        {
            context.Plan.ReviewedFiles.Add(context.File);
            EmitReviewStatus(context, shazamResult.Error ?? "Shazam recording conflict", true,
                ShazamConflictReview(validationInfo, shazamResult), "fingerprint_conflict");
        }

        // A Shazam miss is a recognizer that could not hear this file, not a verdict on the file. The
        // external-file operations used to review and return here, which meant MusicBrainz and every later
        // platform were never consulted: a track the recognizer missed but a catalogue could identify came
        // back as a review card, indistinguishable from a file no platform could identify at all. Review now
        // happens only when the whole enabled chain has been exhausted (see IsLastPlatform above the
        // rejection helpers), which is the condition the reader actually needs to see.
        if (shazamResult.FailureKind == ShazamFailureKind.NoMatch
            && !string.Equals(context.Platform, ShazamPlatform, StringComparison.OrdinalIgnoreCase))
        {
            context.LogCallback(
                $"onetagger_autotag: shazam could not identify {Path.GetFileName(context.File)}; continuing with {context.Platform}");
        }

        return (validationInfo, info, shazamResult.UsedShazam, isManualEnrichment);
    }

    private static bool IsLastPlatform(AutoTagFileRunContext context)
        => context.PlatformIndex == context.Plan.EffectivePlatforms.FindLastIndex(platform => platform != GenreIntelligencePlatform);

    private static bool WasTaggedByAnyPlatform(AutoTagFileRunContext context)
        => context.Plan.TaggedFileIndices.Contains(context.FileIndex);

    private static string? EvaluateBoomplayReliabilityGuard(
        AutoTagAudioInfo info,
        AutoTagMatchResult match,
        AutoTagMatchingConfig matchingConfig)
    {
        if (match.Track == null)
        {
            return "match rejected by Boomplay guard (missing track payload)";
        }

        var sourceArtists = ResolveSourceArtistCredits(info);
        var incomingArtists = match.Track.Artists ?? new List<string>();
        var artistStrictness = Math.Clamp(matchingConfig.Strictness + 0.12d, 0.80d, 0.98d);
        var artistCompatible = sourceArtists.Count > 0
            && incomingArtists.Count > 0
            && AreArtistIdentitiesCompatibleForOverwrite(sourceArtists, incomingArtists, artistStrictness);
        if (!artistCompatible)
        {
            return "match rejected by Boomplay guard (artist mismatch)";
        }

        var hasMatchingIsrc = HasMatchingIsrc(info.Isrc, match.Track.Isrc);
        var minAccuracy = Math.Clamp(matchingConfig.Strictness + 0.10d, 0.80d, 0.99d);
        if (!hasMatchingIsrc && match.Accuracy < minAccuracy)
        {
            return $"match rejected by Boomplay guard (accuracy {match.Accuracy:0.000} < {minAccuracy:0.000})";
        }

        var incomingFullTitle = OneTaggerMatching.FullTitle(match.Track.Title, match.Track.Version);
        if (TrackTitleMatcher.HasVersionDrift(info.Title, incomingFullTitle))
        {
            return "match rejected by Boomplay guard (version drift)";
        }

        if (!hasMatchingIsrc && !TrackTitleMatcher.HasCompatibleTitleIdentity(info.Title, incomingFullTitle))
        {
            return "match rejected by Boomplay guard (title identity)";
        }

        var sourceTitle = AutoTagSimilarity.NormalizeText(OneTaggerMatching.CleanTitleMatching(info.Title));
        var incomingTitle = AutoTagSimilarity.NormalizeText(
            OneTaggerMatching.CleanTitleMatching(incomingFullTitle));
        if (string.IsNullOrWhiteSpace(sourceTitle) || string.IsNullOrWhiteSpace(incomingTitle))
        {
            return hasMatchingIsrc ? null : "match rejected by Boomplay guard (insufficient title evidence)";
        }

        var titleSimilarity = AutoTagSimilarity.ComputeScore(sourceTitle, incomingTitle);
        var minTitleSimilarity = Math.Clamp(matchingConfig.Strictness + 0.10d, 0.82d, 0.98d);
        if (titleSimilarity < minTitleSimilarity)
        {
            return $"match rejected by Boomplay guard (title similarity {titleSimilarity:0.000} < {minTitleSimilarity:0.000})";
        }

        if (HasDurationMismatch(info.DurationSeconds, match.Track.Duration, matchingConfig.MaxDurationDifferenceSeconds))
        {
            return "match rejected by Boomplay guard (duration mismatch)";
        }

        return null;
    }

    private static List<string> ResolveSourceArtistCredits(AutoTagAudioInfo info)
    {
        if (info.Artists.Count > 0)
        {
            return info.Artists;
        }

        return string.IsNullOrWhiteSpace(info.Artist) ? [] : [info.Artist];
    }

    private static async Task ApplyPostLoopFallbackAsync(AutoTagRunPlan plan, CancellationToken token)
    {
        if (plan.ShazamConflictResolution || !plan.Config.ParseFilename)
        {
            return;
        }

        // Ordinary filename handling is never gated on Genre Intelligence
        // state: a missing or failed Genre Intelligence snapshot is a terminal
        // stage concern and must not skip this fallback either.
        foreach (var file in plan.Files.Where(file =>
                     !plan.PreSkippedFiles.Contains(file)
                     && !plan.TaggedByAnyPlatform.Contains(file)))
        {
            await EnsureCoreTagsFromPathAsync(
                file,
                plan.TargetPath,
                plan.Settings.Tags?.SingleAlbumArtist ?? true,
                token);
        }
    }

    private static double ComputeOverallProgress(int platformIndex, int fileIndex, int platformCount, int fileCount)
    {
        var fileProgress = fileCount == 0
            ? 1.0
            : (fileIndex + 1) / (double)fileCount;

        return platformCount == 0
            ? 1.0
            : (platformIndex / (double)platformCount) + (fileProgress / platformCount);
    }

    private static double ComputeBatchOverallProgress(
        int batchStart,
        int batchEnd,
        int platformIndex,
        int fileIndex,
        int platformCount,
        int fileCount)
    {
        if (platformCount == 0 || fileCount == 0)
        {
            return 1.0;
        }

        var completedFilesBeforeBatch = batchStart;
        var batchFileCount = Math.Max(1, batchEnd - batchStart);
        var batchProgress = (platformIndex / (double)platformCount)
            + (((fileIndex - batchStart) + 1) / (double)batchFileCount / platformCount);
        return Math.Min(1.0, (completedFilesBeforeBatch + (batchProgress * batchFileCount)) / fileCount);
    }

    private static int ComputeNextPlatformIndex(int platformIndex, int fileIndex, int platformCount, int fileCount)
    {
        var nextFileIndex = fileIndex + 1;
        return nextFileIndex >= fileCount ? platformIndex + 1 : platformIndex;
    }

    private static int ComputeNextFileIndex(int fileIndex, int fileCount)
    {
        var nextFileIndex = fileIndex + 1;
        return nextFileIndex >= fileCount ? 0 : nextFileIndex;
    }

    private static List<string> BuildEffectivePlatforms(AutoTagRunnerConfig config, DeezSpoTagSettings? settings = null)
    {
        var platforms = config.Platforms
            .Select(platform => platform?.Trim())
            .Where(platform => !string.IsNullOrWhiteSpace(platform))
            .Where(platform => !string.Equals(platform, GenreIntelligencePlatform, StringComparison.OrdinalIgnoreCase))
            .Select(platform => platform!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var tagPlatforms = platforms.Where(platform => !IsLyricsOnlyPlatform(platform)).ToList();
        if (platforms.Any(IsLyricsOnlyPlatform) && ShouldRequestAnyLyrics(config, settings ?? new DeezSpoTagSettings()))
        {
            tagPlatforms.Add(LyricsPlatform);
        }

        if (config.GenreIntelligence?.Enabled == true)
        {
            tagPlatforms.Add(GenreIntelligencePlatform);
        }
        return tagPlatforms;
    }

    private void SeedPlanAlbumIdentities(AutoTagRunPlan plan)
    {
        if (_albumIdentityStore == null)
        {
            return;
        }

        foreach (var (key, identity, updatedAt) in _albumIdentityStore.Entries)
        {
            plan.AlbumIdentities.Seed(key, NormalizeSharedAlbumIdentity(identity), updatedAt);
        }
    }

    internal static Track BuildCoreTrack(
        AutoTagTrack track,
        string? separator,
        bool singleAlbumArtist,
        DeezSpoTagSettings settings)
    {
        var artists = track.Artists.Count == 0 ? new List<string> { UnknownArtist } : track.Artists;
        var albumArtists = track.AlbumArtists.Count == 0 ? artists : track.AlbumArtists;
        var album = new Album(track.Album ?? "")
        {
            TrackTotal = track.TrackTotal ?? 0,
            DiscTotal = track.DiscTotal,
            Genre = track.Genres.ToList(),
            Label = track.Label,
            ReleaseDate = track.ReleaseDate
        };

        var primaryAlbumArtist = albumArtists
            .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name))
            ?.Trim();
        if (string.IsNullOrWhiteSpace(primaryAlbumArtist))
        {
            primaryAlbumArtist = artists[0];
        }

        var albumMainArtists = singleAlbumArtist
            ? new List<string> { primaryAlbumArtist }
            : albumArtists.ToList();

        album.MainArtist = new DeezSpoTag.Core.Models.Artist(primaryAlbumArtist);
        album.Artists = albumMainArtists.ToList();
        album.Artist["Main"] = albumMainArtists.ToList();

        var coreTrack = new Track
        {
            Title = track.Title,
            Artists = artists.ToList(),
            MainArtist = new DeezSpoTag.Core.Models.Artist(artists[0]),
            Album = album,
            TrackNumber = track.TrackNumber ?? 0,
            DiscNumber = track.DiscNumber ?? 0,
            Bpm = track.Bpm ?? 0,
            Explicit = track.Explicit ?? false,
            ISRC = track.Isrc ?? "",
            Duration = (int?)track.Duration?.TotalSeconds ?? 0
        };

        // A queued playlist row already carries the user's compilation choice;
        // the engine applies it again through ApplySettings.
        if (track.Other.TryGetValue(PlaylistCompilationMarker, out var playlistName)
            && playlistName.FirstOrDefault() is { } compilationName)
        {
            coreTrack.Playlist = new Playlist("0", compilationName)
            {
                TrackTotal = track.TrackTotal ?? 0
            };
            coreTrack.Position = track.Other.GetValueOrDefault(PlaylistPositionMarker)?.FirstOrDefault() is { } position
                && int.TryParse(position, out var parsedPosition) ? parsedPosition : 0;
        }

        if (singleAlbumArtist && artists.Count > 1)
        {
            coreTrack.Artist["Main"] = new List<string> { artists[0] };
            coreTrack.Artist["Featured"] = artists.Skip(1).ToList();
            coreTrack.MainArtist = new DeezSpoTag.Core.Models.Artist(artists[0]);
        }
        else
        {
            coreTrack.Artist["Main"] = artists.ToList();
        }

        coreTrack.GenerateMainFeatStrings();
        coreTrack.ArtistString = coreTrack.MainArtist?.Name ?? artists[0];
        coreTrack.ArtistsString = string.IsNullOrWhiteSpace(separator) ? string.Join(", ", artists) : string.Join(separator, artists);

        if (track.ReleaseDate.HasValue)
        {
            coreTrack.Date = CustomDate.FromDateTime(track.ReleaseDate.Value);
            coreTrack.DateString = coreTrack.Date.Format("ymd");
        }

        settings.Tags ??= new TagSettings();
        // Ordinary provider writes must not apply Genre Intelligence-owned
        // genre normalization (aliases, blocklists, composite splitting,
        // spelling rules) on their way in. Those rules belong exclusively to
        // the terminal genre-intelligence stage, which cleans up the tags
        // physically present after every provider has written. Every other
        // setting below still applies exactly as before.
        coreTrack.ApplySettings(settings, applyGenreNormalization: false);

        return coreTrack;
    }

    private static void ReplaceTargetPathInRuntimeConfig(
        string configPath,
        string previousPath,
        string materializedPath)
    {
        try
        {
            var root = JsonNode.Parse(IOFile.ReadAllText(configPath)) as JsonObject;
            if (root?["targetFiles"] is not JsonArray targets)
            {
                return;
            }

            var changed = false;
            for (var index = 0; index < targets.Count; index++)
            {
                var existing = targets[index]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(existing) || !PathsReferToSameFile(existing, previousPath))
                {
                    continue;
                }

                targets[index] = materializedPath;
                changed = true;
            }

            if (changed)
            {
                if (root["queuedReleaseNumbering"] is JsonObject queuedNumbers
                    && queuedNumbers.TryGetPropertyValue(NormalizeOrderPath(previousPath), out var numbering))
                {
                    queuedNumbers[NormalizeOrderPath(materializedPath)] = numbering?.DeepClone();
                }
                var transitions = root["materializedPathTransitions"] is JsonObject recorded
                    ? recorded.ToDictionary(pair => pair.Key, pair => pair.Value!.GetValue<string>(), StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                DeezSpoTag.Services.Download.Queue.FinalDestinationTracker.RecordPathTransition(transitions, previousPath, materializedPath);
                root["materializedPathTransitions"] = JsonSerializer.SerializeToNode(transitions);
                IOFile.WriteAllText(configPath, root.ToJsonString(CaseInsensitiveJsonOptions), new UTF8Encoding(false));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            throw new IOException($"Failed to persist manual enrichment staging path '{materializedPath}'.", ex);
        }
    }
}
