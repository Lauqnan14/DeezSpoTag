using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Linq;
using Microsoft.AspNetCore.Hosting;
using DeezSpoTag.Integrations.Plex;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Security;
using DeezSpoTag.Services.Utils;
using DeezSpoTag.Web.Services.CoverPort;
using DeezSpoTag.Web.Services.AutoTag;

namespace DeezSpoTag.Web.Services;

public partial class AutoTagService
{

    private static HashSet<string> BuildEnrichmentStageAllowedKeys()
    {
        var keys = BuildStageAllowedKeys(
            includeSkipTagged: true,
            includeConflictResolution: true,
            includeTargetFiles: true,
            includeLibraryWideEnhancementBatchSize: true);
        keys.Add(AutoTagLiterals.ManualReleasePreferenceKey);
        keys.Add(AutoTagLiterals.ManualDestinationFolderIdKey);
        keys.Add(AutoTagLiterals.ManualForceFingerprintKey);
        keys.Add("queuedReleaseNumbering");
        return keys;
    }

    private static HashSet<string> BuildEnhancementStageAllowedKeys()
    {
        var keys = BuildStageAllowedKeys(
            includeSkipTagged: true,
            includeConflictResolution: true,
            includeTargetFiles: true,
            includeLibraryWideEnhancementBatchSize: true);
        keys.Add(AutoTagLiterals.EnhancementStage);
        keys.Add(AutoTagLiterals.EnhancementForceFingerprintKey);
        keys.Add(AutoTagLiterals.ManualForceFingerprintKey);
        keys.Add(AutoTagLiterals.EnhancementUntrustedTargetsKey);
        return keys;
    }

    public bool TryGetRunningEnrichmentJobId(out string? jobId)
    {
        var stage = _activeJobStages.FirstOrDefault(
            static entry => string.Equals(entry.Value, AutoTagLiterals.EnrichmentStage, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(stage.Key))
        {
            jobId = stage.Key;
            return true;
        }

        var manualJobId = _activeJobIds.Keys.FirstOrDefault(activeJobId =>
            _jobs.TryGetValue(activeJobId, out var activeJob)
            && string.Equals(activeJob.Status, AutoTagLiterals.RunningStatus, StringComparison.OrdinalIgnoreCase)
            && IsExternalFileEnrichmentRunIntent(activeJob.RunIntent));
        if (!string.IsNullOrWhiteSpace(manualJobId))
        {
            jobId = manualJobId;
            return true;
        }

        jobId = null;
        return false;
    }

    private async ValueTask FinalizeStageExecution(AutoTagJob job, bool success)
    {
        if (success && !IsTerminalStopStatus(job.Status))
            CaptureFinalTagDiffSnapshots(job);
        if (!IsTerminalStopStatus(job.Status))
        {
            job.Status = success ? AutoTagLiterals.CompletedStatus : AutoTagLiterals.FailedStatus;
        }
        if (string.Equals(job.Status, AutoTagLiterals.CompletedStatus, StringComparison.OrdinalIgnoreCase))
        {
            job.Progress = 1d;
            job.CurrentPhase = "completed";
            job.ResumeCheckpoint = null;
            job.ResumeFromJobId = null;
        }
        job.ExitCode = success ? 0 : 1;
        job.FinishedAt = DateTimeOffset.UtcNow;
        AppendPlatformSummary(job);
        SaveJob(job);
        AppendActivityLog(job.Id, $"autotag finished: status={job.Status}");
        await NotifyRunFinished(job);
        await NotifyRunStopped(job, job.Status, job.Error ?? string.Empty);
    }

    private static void RegisterStageRuntimeConfigPaths(HashSet<string> runtimeConfigPaths, IReadOnlyList<AutoTagStageConfig> stages)
    {
        foreach (var stageConfigPath in stages
                     .Select(static stage => stage.ConfigPath)
                     .Where(static path => !string.IsNullOrWhiteSpace(path)))
        {
            runtimeConfigPaths.Add(stageConfigPath!);
        }
    }

    private async ValueTask<bool> TryMarkNoStagesConfigured(
        AutoTagJob job,
        IReadOnlyCollection<AutoTagStageConfig> stages,
        bool includesEnhancementWorkflows)
    {
        if (stages.Count > 0)
        {
            return false;
        }

        if (includesEnhancementWorkflows)
        {
            AppendLog(job, "gap-fill tagging skipped: no runnable gap-fill tagging stage was configured");
            return false;
        }

        if (string.Equals(job.RunIntent, AutoTagLiterals.RunIntentDownloadEnrichment, StringComparison.OrdinalIgnoreCase))
        {
            job.Status = AutoTagLiterals.SkippedStatus;
            job.Error = "No runnable download enrichment stage was configured.";
            job.ExitCode = 0;
            job.FinishedAt = DateTimeOffset.UtcNow;
            job.ResumeCheckpoint = null;
            job.ResumeFromJobId = null;
            SaveJob(job);
            AppendActivityLog(job.Id, "autotag skipped: no runnable download enrichment stage configured");
            return true;
        }

        job.Status = AutoTagLiterals.FailedStatus;
        job.Error = "No AutoTag stages configured.";
        job.ExitCode = 1;
        job.FinishedAt = DateTimeOffset.UtcNow;
        job.ResumeCheckpoint = null;
        job.ResumeFromJobId = null;
        SaveJob(job);
        AppendActivityLog(job.Id, "autotag failed: no stages configured");
        await NotifyRunFinished(job);
        return true;
    }

    private async Task<StageRunResult> ExecuteStagesAsync(
        AutoTagJob job,
        IReadOnlyList<AutoTagStageConfig> stages,
        string path,
        string configPath,
        Dictionary<string, FileTagOutcome> fileOutcomes,
        CancellationToken cancellationToken,
        bool initialEnrichmentCheckpointSeededForThisRun = false)
    {
        for (var index = 0; index < stages.Count; index++)
        {
            var stage = stages[index];
            var stageResult = await ExecuteSingleStageAsync(job, stage, index, stages.Count, path, fileOutcomes, cancellationToken, initialEnrichmentCheckpointSeededForThisRun);
            if (!stageResult.Success)
            {
                return new StageRunResult(false);
            }
        }

        return new StageRunResult(true);
    }

    private async Task<StageExecutionResult> ExecuteSingleStageAsync(
        AutoTagJob job,
        AutoTagStageConfig stage,
        int stageIndex,
        int totalStages,
        string path,
        Dictionary<string, FileTagOutcome> fileOutcomes,
        CancellationToken cancellationToken,
        bool initialEnrichmentCheckpointSeededForThisRun = false)
    {
        AppendLog(job, BuildStageStartedLog(stage, stageIndex, totalStages));
        _activeJobStages[job.Id] = stage.Name;
        var resumeCursor = ResolveResumeCursor(job, stage);
        if (initialEnrichmentCheckpointSeededForThisRun
            && resumeCursor != null
            && resumeCursor.PlatformIndex == 0
            && resumeCursor.FileIndex == 0
            && resumeCursor.LastPath == null
            && string.Equals(stage.Name, AutoTagLiterals.EnrichmentStage, StringComparison.OrdinalIgnoreCase))
        {
            // This job's initial enrichment checkpoint was seeded by this very
            // run before its first stage executed; it is not a checkpoint
            // carried over from an interrupted prior segment. Presenting it to
            // the runner as a resume cursor would misclassify a fresh run as
            // resumed (and engage resumed-run evidence rules that do not apply
            // to a job that has never executed). Genuinely resumed jobs keep
            // their carried checkpoint here because seeding is a no-op for
            // them, so this suppression cannot apply to them.
            resumeCursor = null;
        }
        if (resumeCursor != null)
        {
            AppendLog(
                job,
                $"resume checkpoint active for stage '{stage.Name}': platformIndex={resumeCursor.PlatformIndex}, fileIndex={resumeCursor.FileIndex}");
        }
        else if (job.ResumeCheckpoint != null
            && !string.Equals(job.ResumeCheckpoint.StageName, stage.Name, StringComparison.OrdinalIgnoreCase))
        {
            // Only drop the checkpoint when this stage is not the one it belongs to.
            // A drifted config hash must not rewind an enhancement run to file 0.
            job.ResumeCheckpoint = null;
            SaveJob(job);
        }
        EnsureInitialEnrichmentResumeCheckpoint(job, stage);

        try
        {
            await ReplayPendingEnhancementBatchAsync(job, stage.ConfigPath, cancellationToken);
            var result = await _autoTagRunner.RunAsync(
                new AutoTagRunRequest(
                    job.Id,
                    path,
                    stage.ConfigPath,
                    status => UpdateStatus(job, status, stage.Name, stage.ConfigHash, stageIndex, totalStages, fileOutcomes),
                    line => AppendLog(job, line),
                    IsEnhancementRunIntent(job.RunIntent)
                        ? (batch, token) => RunCoordinatedEnhancementBatchAsync(job, stage.ConfigPath, batch, token)
                        : null,
                    resumeCursor,
                    IsEnhancementRunIntent(job.RunIntent)
                        ? (batchNumber, batchCount, signatures, files) =>
                            RecordEnhancementBatchFindings(job, batchNumber, batchCount, signatures, files)
                        : null),
                cancellationToken);
            if (result.Outcome == AutoTagRunOutcome.Stopped)
            {
                return HandleStoppedStage(job);
            }

            if (!result.Success)
            {
                if (result.Outcome == AutoTagRunOutcome.Paused
                    && TryHandlePausedStage(job, result.Error))
                {
                    return new StageExecutionResult(false);
                }

                job.Status = AutoTagLiterals.FailedStatus;
                job.Error = result.Error;
                return new StageExecutionResult(false);
            }

            AppendLog(job, BuildStageFinishedLog(stage, stageIndex, totalStages));
            if (CanApplyResumeCheckpoint(job.ResumeCheckpoint, stage))
            {
                job.ResumeCheckpoint = null;
                SaveJob(job);
            }

            return new StageExecutionResult(true);
        }
        finally
        {
            _activeJobStages.TryRemove(job.Id, out _);
        }
    }

    /// <summary>
    /// Applies a paused runner outcome (AutoTagRunOutcome.Paused) to the job. The
    /// outcome is typed; the error argument is the pause reason itself.
    /// </summary>
    private bool TryHandlePausedStage(AutoTagJob job, string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return false;
        }

        var message = error.Trim();
        if (string.IsNullOrWhiteSpace(message))
        {
            message = "AutoTag paused.";
        }

        job.Status = AutoTagLiterals.PausedStatus;
        job.Error = message;
        AppendLog(job, $"autotag paused: {message}");
        NotifyDownloadToast(message, "warning");
        return true;
    }

    private static StageExecutionResult HandleStoppedStage(AutoTagJob job)
    {
        if (IsTerminalStopStatus(job.Status))
        {
            return new StageExecutionResult(false);
        }

        // The runner stopped without StopJobAsync having stamped a status (external kill).
        // Enhancement runs stay resumable: interrupted, never canceled.
        job.Status = IsEnhancementRunIntent(job.RunIntent) || IsExternalFileEnrichmentRunIntent(job.RunIntent)
            ? AutoTagLiterals.InterruptedStatus
            : AutoTagLiterals.CanceledStatus;
        job.Error = IsEnhancementRunIntent(job.RunIntent) || IsExternalFileEnrichmentRunIntent(job.RunIntent)
            ? "Interrupted. Resume is available."
            : "Stopped by user.";
        return new StageExecutionResult(false);
    }

    private bool EnsureInitialEnrichmentResumeCheckpoint(AutoTagJob job, AutoTagStageConfig stage)
    {
        if (job.ResumeCheckpoint != null
            || !string.Equals(stage.Name, AutoTagLiterals.EnrichmentStage, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        job.ResumeCheckpoint = new AutoTagResumeCheckpoint
        {
            StageName = stage.Name,
            StageConfigHash = stage.ConfigHash,
            PlatformIndex = 0,
            FileIndex = 0,
            PlatformCount = 1,
            FileCount = 1,
            LastPath = null,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        SaveJob(job);
        return true;
    }

    private bool EnsureInitialEnrichmentResumeCheckpoint(AutoTagJob job, IReadOnlyList<AutoTagStageConfig> stages)
    {
        if (job.ResumeCheckpoint != null)
        {
            return false;
        }

        var stage = stages.FirstOrDefault(stage =>
            string.Equals(stage.Name, AutoTagLiterals.EnrichmentStage, StringComparison.OrdinalIgnoreCase));
        if (stage == null)
        {
            return false;
        }

        return EnsureInitialEnrichmentResumeCheckpoint(job, stage);
    }

    [SuppressMessage("Major Code Smell", "S3776", Justification = "Stage planning intentionally evaluates enrichment and enhancement branches explicitly for deterministic run semantics.")]
    private async Task<List<AutoTagStageConfig>> BuildStageConfigsAsync(AutoTagJob job, string configPath)
    {
        var root = LoadConfigRoot(configPath);
        if (root == null)
        {
            return new List<AutoTagStageConfig>();
        }

        var platformCaps = await LoadPlatformCapabilitiesAsync();
        var eligiblePlatforms = await ResolveEligiblePlatformsAsync(root, platformCaps, job);
        var stages = new List<AutoTagStageConfig>();
        var runIntent = NormalizeRunIntent(job.RunIntent);

        var shouldRunEnrichment = ShouldRunEnrichmentForIntent(runIntent);
        var enrichmentSkipReason = string.Empty;
        if (shouldRunEnrichment
            && TryBuildEnrichmentStages(
                root,
                platformCaps,
                eligiblePlatforms,
                new EnrichmentBuildContext(runIntent, job.Id),
                out var enrichmentStages,
                out enrichmentSkipReason,
                out var enrichmentStrippedKeys))
        {
            stages.AddRange(enrichmentStages);
            AppendStageSchemaLog(job, AutoTagLiterals.EnrichmentStage, enrichmentStrippedKeys);
        }
        else
        {
            var reason = shouldRunEnrichment
                ? enrichmentSkipReason
                : $"disabled for run intent '{runIntent}'";
            AppendLog(job, $"enrichment skipped: {reason}");
        }

        // Metadata enhancement belongs to library runs. External-file enrichment still
        // owns its template organization, sidecars and final move in post-processing.
        var shouldRunEnhancement = IsEnhancementRunIntent(runIntent);
        // Folder uniformity is a standalone tidy-up workflow: it works from the tags
        // already on disk and must not drag a file through the provider tagging stage
        // (which Genre Intelligence would otherwise keep alive even with no gap-fill
        // tags selected).
        var folderUniformityOnly = shouldRunEnhancement && IsFolderUniformityOnlyRun(job);
        var enhancementSkipReason = "gap-fill tags not configured";
        if (!folderUniformityOnly
            && shouldRunEnhancement
            && TryBuildEnhancementStage(
                root,
                platformCaps,
                eligiblePlatforms,
                new EnhancementBuildContext(runIntent, job.Id),
                out var enhancementStage,
                out enhancementSkipReason,
                out var enhancementStrippedKeys))
        {
            stages.Add(enhancementStage);
            AppendStageSchemaLog(job, AutoTagLiterals.EnhancementStage, enhancementStrippedKeys);
        }
        else
        {
            if (folderUniformityOnly)
            {
                AppendLog(job, "gap-fill tagging skipped: folder uniformity runs on its own");
            }
            else if (shouldRunEnhancement && HasConfiguredEnhancementWorkflows(root))
            {
                AppendLog(job, $"gap-fill tagging skipped: {enhancementSkipReason}");
            }
            else
            {
                var reason = shouldRunEnhancement
                    ? enhancementSkipReason
                    : $"disabled for run intent '{runIntent}'";
                AppendLog(job, $"enhancement skipped: {reason}");
            }
        }

        return stages;
    }

    /// <summary>
    /// True when this run was started for folder uniformity alone, so no provider
    /// tagging or Genre Intelligence pass belongs in front of the tidy-up workflow.
    /// The persisted run mode is authoritative; the feature list is the fallback for
    /// jobs written before the mode was stored.
    /// </summary>
    private static bool IsFolderUniformityOnlyRun(AutoTagJob job)
    {
        if (string.Equals(
                job.FolderUniformityRunMode,
                EnhancementWorkflowSelection.FolderUniformityModeLibraryWide,
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (job.SelectedEnhancementFeatures.Count == 0)
        {
            return false;
        }

        var selected = EnhancementWorkflowSelection.NormalizeSelectedFeatures(job.SelectedEnhancementFeatures);
        return selected.Count == 1
            && selected.Contains(EnhancementWorkflowSelection.FolderUniformity);
    }

    private bool TryBuildEnhancementStage(
        JsonObject baseRoot,
        Dictionary<string, PlatformTagCapabilities> platformCaps,
        IReadOnlyList<string> eligiblePlatforms,
        EnhancementBuildContext context,
        out AutoTagStageConfig stage,
        out string skipReason,
        out List<string> strippedKeys)
    {
        stage = null!;
        skipReason = "gap-fill tags not configured";
        strippedKeys = new List<string>();

        var genreIntelligenceEnabled = IsGenreIntelligenceEnabled(baseRoot);
        if (!EnhancementWorkflowSelection.IsGapFillRunnable(baseRoot) && !genreIntelligenceEnabled)
        {
            return false;
        }

        var requested = ResolveEnhancementRequestedTags(baseRoot);
        var platforms = eligiblePlatforms
            .Where(platform => !IsLyricsProviderPlatform(platform))
            .ToList();
        if (platforms.Count == 0 && !genreIntelligenceEnabled)
        {
            skipReason = "no eligible enhancement platforms enabled";
            return false;
        }

        var filtered = FilterSupportedTags(requested, platforms, platformCaps);
        if (filtered.Count == 0 && !genreIntelligenceEnabled)
        {
            skipReason = "no supported enhancement tags for enabled platforms";
            return false;
        }

        var stageRoot = CloneRoot(baseRoot);
        WriteStringList(stageRoot, AutoTagLiterals.PlatformsKey, platforms);
        stageRoot[AutoTagLiterals.MultiPlatformKey] = platforms.Count > 1;
        WriteStringList(stageRoot, "tags", filtered);
        if (string.Equals(context.RunIntent, AutoTagLiterals.RunIntentEnhancementRecentDownloads, StringComparison.OrdinalIgnoreCase))
        {
            var targetFiles = ReadStringList(baseRoot, AutoTagLiterals.TargetFilesKey);
            if (targetFiles.Count == 0)
            {
                skipReason = "no recent downloaded files were available for enhancement";
                return false;
            }

            WriteStringList(stageRoot, AutoTagLiterals.TargetFilesKey, targetFiles);
            stageRoot[AutoTagLiterals.LibraryWideEnhancementBatchSizeKey] = EnhancementBatchSize;
        }
        else if (string.Equals(context.RunIntent, AutoTagLiterals.RunIntentEnhancementOnly, StringComparison.OrdinalIgnoreCase))
        {
            stageRoot[AutoTagLiterals.LibraryWideEnhancementBatchSizeKey] = EnhancementBatchSize;
        }

        stageRoot["skipTagged"] = ReadBool(baseRoot, "enhancementSkipTagged")
            ?? ReadBool(baseRoot, "skipTagged")
            ?? false;
        var forceFingerprint = ReadBool(baseRoot, AutoTagLiterals.EnhancementForceFingerprintKey)
            ?? ReadBool(baseRoot, AutoTagLiterals.ManualForceFingerprintKey)
            ?? false;
        if (forceFingerprint)
        {
            stageRoot[AutoTagLiterals.EnhancementForceFingerprintKey] = true;
            if (platforms.Any(platform => string.Equals(platform, "shazam", StringComparison.OrdinalIgnoreCase)))
            {
                ConfigureShazamFingerprintBootstrap(stageRoot);
            }
        }

        if (ReadBool(baseRoot, AutoTagLiterals.EnhancementUntrustedTargetsKey) == true)
        {
            stageRoot[AutoTagLiterals.EnhancementUntrustedTargetsKey] = true;
        }

        strippedKeys = ApplyStageSchema(stageRoot, EnhancementStageAllowedKeys);

        var configJson = stageRoot.ToJsonString(new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        });
        var configPath = WriteRuntimeConfigFile(context.JobId, AutoTagLiterals.EnhancementStage, configJson);
        stage = new AutoTagStageConfig(
            AutoTagLiterals.EnhancementStage,
            configPath,
            filtered.Count,
            ComputeConfigHash(configJson));
        return true;
    }

    private static HashSet<string> BuildStageAllowedKeys(
        bool includeSkipTagged,
        bool includeConflictResolution,
        bool includeTargetFiles,
        bool includeLibraryWideEnhancementBatchSize = false)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            AutoTagLiterals.PlatformsKey,
            "path",
            "tags",
            AutoTagLiterals.OverwriteTagsKey,
            "separators",
            AutoTagLiterals.OverwriteKey,
            "mergeGenres",
            "mergeStyles",
            "mergeMoods",
            "camelot",
            "shortTitle",
            "strictness",
            "matchDuration",
            "maxDurationDifference",
            "matchById",
            "enableShazam",
            "forceShazam",
            AutoTagLiterals.IncludeSubfoldersKey,
            AutoTagLiterals.MultiPlatformKey,
            "priorityTargetFiles",
            "editionConflictReview",
            "parseFilename",
            "id3v24",
            "trackNumberLeadingZeroes",
            "stylesOptions",
            "multipleMatches",
            "titleRegex",
            AutoTagLiterals.CustomKey,
            "stylesCustomTag",
            "moodCustomTag",
            "id3CommLang",
            "capitalizeGenres",
            AutoTagLiterals.DownloadTagSourceKey,
            TracknameTemplateKey,
            "saveArtwork",
            "saveAnimatedArtwork",
            "saveSquareAnimatedArtwork",
            "saveTallAnimatedArtwork",
            "animatedArtworkFormats",
            "animatedArtworkMaxSizeMb",
            "animatedArtworkSquareFileName",
            "animatedArtworkTallFileName",
            "dlAlbumcoverForPlaylist",
            "saveArtworkArtist",
            "coverImageTemplate",
            "artistImageTemplate",
            "localArtworkFormat",
            "organizeSidecarsIntoTemplateFolders",
            "embedMaxQualityCover",
            "jpegImageQuality",
            "runTrigger",
            "technical",
            "genreIntelligence",
            "folderStructure",
            "materializeToTemplatePath",
            "profileId",
            "profileName",
            AutoTagLiterals.DestinationFolderIdKey,
            AutoTagLiterals.DestinationFolderScopesKey,
            "threads"
            // Playlist intake is intentionally disabled for AutoTag stage configs.
            // "isPlaylist"
        };

        if (includeSkipTagged)
        {
            keys.Add("skipTagged");
        }

        if (includeConflictResolution)
        {
            keys.Add("conflictResolution");
        }

        if (includeTargetFiles)
        {
            keys.Add(AutoTagLiterals.TargetFilesKey);
        }

        if (includeLibraryWideEnhancementBatchSize)
        {
            keys.Add(AutoTagLiterals.LibraryWideEnhancementBatchSizeKey);
        }

        return keys;
    }

    private static bool IsGenreIntelligenceEnabled(JsonObject root)
        => root["genreIntelligence"] is JsonObject options && ReadBool(options, "enabled") == true;

    private static List<string> ApplyStageSchema(JsonObject root, HashSet<string> allowedKeys)
    {
        var stripped = root
            .Select(pair => pair.Key)
            .Where(key => !allowedKeys.Contains(key))
            .ToList();
        foreach (var key in stripped)
        {
            root.Remove(key);
        }
        stripped.Sort(StringComparer.OrdinalIgnoreCase);
        return stripped;
    }

    private void AppendStageSchemaLog(AutoTagJob job, string stageName, List<string> strippedKeys)
    {
        if (strippedKeys.Count == 0)
        {
            return;
        }

        AppendLog(job, $"{stageName} config: removed ignored keys ({string.Join(", ", strippedKeys)})");
    }

    private static bool IsManualEnrichmentRunIntent(string? runIntent)
        => string.Equals(
            NormalizeRunIntent(runIntent),
            AutoTagLiterals.RunIntentManualEnrichment,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     Whether this run enriches external audio files that some other owner is responsible for.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Manual enrichment and Soulseek enrichment are one operation run against two different sets of
    ///         files. Both work on files that are not yet library tracks, both apply templates while the audio
    ///         is still staged, both resolve sidecars from the staged copy, both move the finished files into a
    ///         destination and ingest them. Every one of those behaviours belongs to the pair, not to either
    ///         alone, and duplicating the condition at each call site is how the two silently diverged before.
    ///     </para>
    ///     <para>
    ///         Deliberately narrower than "everything that is not download enrichment". Admission and
    ///         ownership are not shared and keep using <see cref="IsManualEnrichmentRunIntent" />:
    ///         <see cref="AutoTagLiterals.RunIntentManualEnrichment" /> is refused inside the download root,
    ///         because those files belong to the queue, while <see cref="AutoTagLiterals.RunIntentSoulseekEnrichment" />
    ///         is admitted only there. Folding that opposite rule into one predicate would admit manual runs
    ///         over live downloads and stop every Soulseek run at the gate.
    ///     </para>
    /// </remarks>
    private static bool IsExternalFileEnrichmentRunIntent(string? runIntent)
        => NormalizeRunIntent(runIntent) is
            AutoTagLiterals.RunIntentManualEnrichment or
            AutoTagLiterals.RunIntentSoulseekEnrichment;

    /// <summary>
    ///     How an external-file enrichment run names itself to the reader.
    /// </summary>
    /// <remarks>
    ///     The two intents share every mechanism but are separately triggered and separately owned, so the
    ///     reader is told which one produced a log line or a history entry. "Soulseek" is named on purpose
    ///     even though the files are no longer from that peer: the identity comes from the platform match, and
    ///     saying so here keeps the log honest about why this run happened at all.
    /// </remarks>
    internal static string DescribeExternalFileEnrichment(string? runIntent)
        => NormalizeRunIntent(runIntent) == AutoTagLiterals.RunIntentSoulseekEnrichment
            ? "Soulseek enrichment"
            : "Manual enrichment";

    private static bool ShouldRunEnrichmentForIntent(string? runIntent)
    {
        return !IsEnhancementRunIntent(runIntent);
    }

    private static string BuildStageStartedLog(AutoTagStageConfig stage, int stageIndex, int stageCount)
    {
        _ = stageIndex;
        _ = stageCount;
        var name = FormatStageName(stage.Name);
        return $"{name} tagging started ({stage.TagCount} tags)";
    }

    private static string BuildStageFinishedLog(AutoTagStageConfig stage, int stageIndex, int stageCount)
    {
        _ = stageIndex;
        _ = stageCount;
        var name = FormatStageName(stage.Name);
        return $"{name} tagging finished";
    }

    private static string FormatStageName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Stage";
        }

        var trimmed = name.Trim();
        if (trimmed.Length == 1)
        {
            return trimmed.ToUpperInvariant();
        }

        return char.ToUpperInvariant(trimmed[0]) + trimmed[1..];
    }
}
