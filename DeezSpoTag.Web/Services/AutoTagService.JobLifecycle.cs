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

    public bool HasRunningJobs()
    {
        return !_activeJobIds.IsEmpty;
    }

    private bool IsResumableExistingJob(AutoTagJob job)
    {
        var status = job.Status?.Trim();
        if (string.Equals(status, AutoTagLiterals.PausedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.InterruptedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.FailedStatus, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(status, AutoTagLiterals.RunningStatus, StringComparison.OrdinalIgnoreCase)
            && !_activeJobIds.ContainsKey(job.Id);
    }

    public async Task<AutoTagJob?> StartJob(
        string path,
        string configJson,
        StartJobOptions? options = null)
    {
        options ??= new StartJobOptions();
        var requestedJobId = string.IsNullOrWhiteSpace(options.JobId) ? null : options.JobId.Trim();
        if (requestedJobId != null)
        {
            // Idempotent admission: a retry with the same intended job id finds
            // the already-admitted job instead of starting a duplicate. A
            // resumable (interrupted/paused/failed/stale-running) record with
            // the same id is instead re-admitted below under that id.
            var existingJob = GetJob(requestedJobId);
            if (existingJob != null && !IsResumableExistingJob(existingJob))
            {
                // Idempotent admission returns the existing job, but never
                // silently pretends it covers different work: when both the
                // admitted job's stored targets and this request's targets
                // are known and the request is not covered, log the mismatch
                // (callers that need exact ownership must verify, as the
                // Review return does) and still return the existing job
                // without launching a duplicate.
                if (TryParseConfigTargetFiles(configJson, out var requestedTargets)
                    && TryParseConfigTargetFiles(existingJob.ResumeConfigJson, out var admittedTargets)
                    && !requestedTargets.IsSubsetOf(admittedTargets))
                {
                    _logger.LogWarning(
                        "StartJob with existing job id {JobId}: its admitted targets do not cover the requested targets; returning the existing job without launching a duplicate.",
                        requestedJobId);
                }

                return existingJob;
            }
        }

        var normalizedPath = NormalizePathForJob(path);
        var normalizedTrigger = NormalizeRunTrigger(options.Trigger);
        var normalizedRunIntent = NormalizeRunIntent(options.RunIntent);
        ResumeCheckpointSeed? resumeSeed;
        AutoTagJob? resumeSourceJob;
        if (!string.IsNullOrWhiteSpace(options.ResumeFromJobId))
        {
            // Explicit resume: seed from the named source job instead of the scope lookup,
            // so the exact requested job's checkpoint is used even if newer interrupted
            // jobs exist in the same scope.
            var resumeSource = GetJob(options.ResumeFromJobId) ?? LoadJob(options.ResumeFromJobId);
            if (resumeSource == null || resumeSource.ResumeCheckpoint == null)
            {
                _logger.LogWarning(
                    "Explicit resume seed failed: job {JobId} not found or has no resume checkpoint.",
                    options.ResumeFromJobId);
                resumeSeed = null;
                resumeSourceJob = null;
            }
            else
            {
                resumeSeed = BuildResumeCheckpointSeed(resumeSource);
                resumeSourceJob = resumeSource;
            }
        }
        else
        {
            resumeSeed = TryResolveResumeCheckpointSeed(normalizedPath, normalizedRunIntent, options.ProfileId);
            resumeSourceJob = resumeSeed == null ? null : GetJob(resumeSeed.SourceJobId) ?? LoadJob(resumeSeed.SourceJobId);
        }
        if (resumeSeed != null
            && resumeSourceJob != null
            && JsonNode.Parse(configJson) is JsonObject resumeConfigRoot
            && ShouldRewindLegacyCombinedFolderUniformityJob(resumeSourceJob, resumeConfigRoot))
        {
            resumeSeed.Checkpoint.PlatformIndex = 0;
            resumeSeed.Checkpoint.FileIndex = 0;
            resumeSeed.Checkpoint.LastPath = null;
            resumeSeed.Checkpoint.UpdatedAt = DateTimeOffset.UtcNow;
            AppendLog(resumeSourceJob, "resume compatibility: rewound legacy combined enhancement checkpoint because Folder Uniformity had no recorded execution evidence.");
        }
        var resumedJobId = requestedJobId ?? resumeSeed?.ResumeJobId ?? Guid.NewGuid().ToString("N");
        var resumedStartedAt = resumeSeed?.StartedAt ?? DateTimeOffset.UtcNow;

        var blockedByTriggerPolicy = TryCreateBlockedJobForTriggerPolicy(
            normalizedPath,
            normalizedTrigger,
            normalizedRunIntent,
            options.ProfileId,
            options.ProfileName);
        if (blockedByTriggerPolicy != null)
        {
            return blockedByTriggerPolicy;
        }

        if (await ShouldSkipForActiveDownloadsAsync(normalizedRunIntent)
            && !string.Equals(normalizedRunIntent, AutoTagLiterals.RunIntentAliasMerge, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(normalizedRunIntent, AutoTagLiterals.RunIntentAlbumMerge, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("AutoTag skipped: downloads active.");
            return null;
        }

        var blockedByScope = await TryCreateBlockedJobForScopePolicyAsync(
            normalizedPath,
            normalizedTrigger,
            normalizedRunIntent,
            options.ProfileId,
            options.ProfileName);
        if (blockedByScope != null)
        {
            return blockedByScope;
        }

        var blockedByActiveJob = TryCreateBlockedJobForActiveJobPolicy(
            normalizedPath,
            normalizedTrigger,
            normalizedRunIntent,
            options.ProfileId,
            options.ProfileName);
        if (blockedByActiveJob != null)
        {
            return blockedByActiveJob;
        }

        if (!HasEligibleInputFiles(normalizedPath, configJson))
        {
            return CreateSkippedJob(
                "No eligible audio files were found for this run.",
                normalizedPath,
                normalizedTrigger,
                normalizedRunIntent,
                options.ProfileId,
                options.ProfileName);
        }

        var selectedEnhancementFeatures = EnhancementWorkflowSelection
            .OrderSelectedFeatures(options.SelectedEnhancementFeatures)
            .ToList();
        var folderUniformityRunMode = EnhancementWorkflowSelection.ResolveFolderUniformityRunMode(selectedEnhancementFeatures);
        var isWorkflowOnlyRun = selectedEnhancementFeatures.Count > 0
            && !selectedEnhancementFeatures.Contains(EnhancementWorkflowSelection.GapFill, StringComparer.OrdinalIgnoreCase);
        var job = new AutoTagJob
        {
            Id = resumedJobId,
            Status = AutoTagLiterals.RunningStatus,
            StartedAt = resumedStartedAt,
            RootPath = normalizedPath,
            Trigger = normalizedTrigger,
            RunIntent = normalizedRunIntent,
            ProfileId = string.IsNullOrWhiteSpace(options.ProfileId) ? null : options.ProfileId.Trim(),
            ProfileName = string.IsNullOrWhiteSpace(options.ProfileName) ? null : options.ProfileName.Trim(),
            DestinationFolderId = options.DestinationFolderId is > 0
                ? options.DestinationFolderId
                : ParseDestinationFolderId(configJson),
            ManualReleasePreference = !string.IsNullOrWhiteSpace(options.ManualReleasePreference)
                ? options.ManualReleasePreference.Trim()
                : ParseManualReleasePreference(configJson),
            EnhancementFeature = NormalizeEnhancementFeature(options.EnhancementFeature),
            SelectedEnhancementFeatures = selectedEnhancementFeatures,
            FolderUniformityRunMode = folderUniformityRunMode,
            EnhancementGroupId = string.IsNullOrWhiteSpace(options.EnhancementGroupId) ? null : options.EnhancementGroupId.Trim(),
            ResumeCheckpoint = resumeSeed?.Checkpoint ?? (isWorkflowOnlyRun
                ? new AutoTagResumeCheckpoint
                {
                    StageName = "enhancement-workflows",
                    StageConfigHash = string.Empty,
                    UpdatedAt = DateTimeOffset.UtcNow
                }
                : null),
            ResumeFromJobId = null,
            LastActivityAt = DateTimeOffset.UtcNow
        };
        if (resumeSourceJob != null)
        {
            HydrateResumeJob(job, resumeSourceJob);
        }

        if (requestedJobId != null)
        {
            // Persist enough of the config to recover this exact job if the
            // process stops after admission but before runtime preparation.
            // A caller-supplied id is a durability contract: without a stored
            // config the admitted job could not be restarted exactly, so the
            // admission fails instead of starting an unrecoverable job.
            if (string.IsNullOrWhiteSpace(job.ResumeConfigJson))
            {
                try
                {
                    job.ResumeConfigJson = RedactSensitiveConfigJson(SanitizeConfigJson(configJson));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Could not capture resume config for job {JobId} at admission.", job.Id);
                }
            }

            if (string.IsNullOrWhiteSpace(job.ResumeConfigJson))
            {
                job.Status = AutoTagLiterals.FailedStatus;
                job.Error = "The enrichment job's configuration could not be captured for durable recovery; the request was not admitted.";
                return job;
            }

            // Durable-first admission: claim the id, persist the job, and only
            // then expose it in _jobs/_activeJobIds. Concurrent callers with
            // the same id wait for the winner's outcome and receive the
            // admitted job; nobody observes or launches a duplicate of a job
            // that was never saved.
            AutoTagJob? durableExisting = null;
            var claimedAdmission = false;
            while (!claimedAdmission && durableExisting == null)
            {
                if (_jobs.TryGetValue(job.Id, out var alreadyAdmitted)
                    && !IsResumableExistingJob(alreadyAdmitted))
                {
                    durableExisting = alreadyAdmitted;
                    break;
                }

                if (_admissionClaims.TryAdd(job.Id, 0))
                {
                    claimedAdmission = true;
                    break;
                }

                for (var wait = 0; wait < 500 && _admissionClaims.ContainsKey(job.Id); wait++)
                {
                    if (_jobs.TryGetValue(job.Id, out var admitted)
                        && !IsResumableExistingJob(admitted))
                    {
                        durableExisting = admitted;
                        break;
                    }

                    await Task.Delay(10).ConfigureAwait(false);
                }
            }

            if (durableExisting != null)
            {
                return durableExisting;
            }

            try
            {
                if (!SaveJob(job))
                {
                    // Durable admission is required for a caller-supplied job
                    // id: never start a job whose existence could be lost on
                    // restart, and never expose it in memory either.
                    job.Status = AutoTagLiterals.FailedStatus;
                    job.Error = "The enrichment job could not be durably recorded; the request was not admitted.";
                    return job;
                }

                while (true)
                {
                    if (_jobs.TryAdd(job.Id, job))
                    {
                        break;
                    }

                    var current = _jobs.TryGetValue(job.Id, out var winner) ? winner : null;
                    if (current == null)
                    {
                        continue;
                    }

                    if (!IsResumableExistingJob(current))
                    {
                        return current;
                    }

                    if (_jobs.TryUpdate(job.Id, job, current))
                    {
                        break;
                    }
                }

                _activeJobIds.TryAdd(job.Id, 0);
            }
            finally
            {
                _admissionClaims.TryRemove(job.Id, out _);
            }
        }
        else
        {
            _jobs[job.Id] = job;
            _activeJobIds.TryAdd(job.Id, 0);
            SaveJob(job);
        }

        TrySaveLastJobId(job.Id);
        AppendActivityLog(job.Id, $"autotag started: {normalizedPath}");
        if (resumeSeed != null)
        {
            AppendLog(
                job,
                $"resume checkpoint loaded from job {resumeSeed.SourceJobId}: stage={resumeSeed.Checkpoint.StageName}, platformIndex={resumeSeed.Checkpoint.PlatformIndex}, fileIndex={resumeSeed.Checkpoint.FileIndex}");
        }

        InitializeRunArchive(job);
        _ = PrepareRuntimeConfigAndRunJobAsync(job, normalizedPath, configJson, options);

        return job;
    }

    /// <summary>
    /// Reads the destination folder id out of the caller-supplied config before stage
    /// filtering strips the destination keys. Manual enrichment carries it as
    /// <c>manualDestinationFolderId</c>, download enrichment as <c>destinationFolderId</c>
    /// plus scopes; any of the three shapes is accepted.
    /// </summary>
    internal static long? ParseDestinationFolderId(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(configJson) is not JsonObject root)
            {
                return null;
            }

            if (TryReadPositiveInt64(root, AutoTagLiterals.ManualDestinationFolderIdKey, out var manualId))
            {
                return manualId;
            }

            if (TryReadPositiveInt64(root, AutoTagLiterals.DestinationFolderIdKey, out var destinationId))
            {
                return destinationId;
            }

            if (root[AutoTagLiterals.DestinationFolderScopesKey] is JsonArray scopes)
            {
                foreach (var scope in scopes)
                {
                    if (scope is JsonObject scopeRoot
                        && TryReadPositiveInt64(scopeRoot, "id", out var scopeId))
                    {
                        return scopeId;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The runner validates the config itself; a malformed node must not stop a run.
            _ = ex;
        }

        return null;
    }

    /// <summary>
    /// The normalized targetFiles of a config, when it carries a non-empty
    /// list. Used to verify that a job admitted under a caller-supplied id
    /// targets the work a retry intends.
    /// </summary>
    private static bool TryParseConfigTargetFiles(string? configJson, out HashSet<string> targets)
    {
        targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return false;
        }

        try
        {
            if (!TryParseAutoTagConfig(configJson, out var root))
            {
                return false;
            }

            foreach (var value in ReadStringList(root, AutoTagLiterals.TargetFilesKey))
            {
                targets.Add(NormalizePathForJob(value));
            }

            return targets.Count > 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _ = ex;
            targets.Clear();
            return false;
        }
    }

    private static string? ParseManualReleasePreference(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(configJson) is JsonObject root
                && root[AutoTagLiterals.ManualReleasePreferenceKey]?.GetValue<string>() is { } preference
                && !string.IsNullOrWhiteSpace(preference))
            {
                return preference.Trim();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _ = ex;
        }

        return null;
    }

    private static bool TryReadPositiveInt64(JsonObject root, string key, out long value)
    {
        value = 0;
        var node = root[key];
        if (node == null)
        {
            return false;
        }

        try
        {
            var raw = node.GetValue<long>();
            if (raw > 0)
            {
                value = raw;
                return true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _ = ex;
        }

        return false;
    }

    private async Task RunJobAsync(
        AutoTagJob job,
        string path,
        string configPath)
    {
        var fileOutcomes = new Dictionary<string, FileTagOutcome>(StringComparer.OrdinalIgnoreCase);
        var runtimeConfigPaths = InitializeRuntimeConfigPaths(configPath);
        using var jobCancellation = new CancellationTokenSource();
        _jobCancellationSources[job.Id] = jobCancellation;

        try
        {
            await RunJobCoreAsync(job, path, configPath, fileOutcomes, runtimeConfigPaths, jobCancellation.Token);
            NotifyCompleted(job);
        }
        catch (OperationCanceledException)
        {
            await HandleRunJobCanceled(job);
            NotifyCompleted(job);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await HandleRunJobFailureAsync(job, ex, path, configPath, fileOutcomes);
        }
        finally
        {
            if (!ShouldPreserveRuntimeConfigFilesForResume(job))
            {
                CleanupRuntimeConfigFiles(runtimeConfigPaths);
            }
            _activeJobStages.TryRemove(job.Id, out _);
            _activeJobIds.TryRemove(job.Id, out _);
            _jobCancellationSources.TryRemove(job.Id, out _);
            if (!IsActiveJobStatus(job.Status))
            {
                SaveArchivedTagDiffs(job.Id, job.TagDiffs);
                Volatile.Write(ref _latestTerminalJob, CreateCompactTerminalJob(job));
            }
            _jobs.TryRemove(job.Id, out _);
            _lastActivityLines.TryRemove(job.Id, out _);
            _archiveLocks.TryRemove(job.Id, out _);
            _lastRunIndexUpdateUtc.TryRemove(job.Id, out _);
        }
    }

    private static bool IsActiveJobStatus(string? status)
        => string.Equals(status, AutoTagLiterals.QueuedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.RunningStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.TaggingStatus, StringComparison.OrdinalIgnoreCase);

    private static bool IsPausedOrInterruptedRunStatus(string? status)
        => string.Equals(status, AutoTagLiterals.PausedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.InterruptedStatus, StringComparison.OrdinalIgnoreCase);

    private bool HasOtherActiveJobs(string jobId)
    {
        return _activeJobIds.Keys.Any(activeJobId => !string.Equals(activeJobId, jobId, StringComparison.Ordinal));
    }

    private async Task RunJobCoreAsync(
        AutoTagJob job,
        string path,
        string configPath,
        Dictionary<string, FileTagOutcome> fileOutcomes,
        HashSet<string> runtimeConfigPaths,
        CancellationToken cancellationToken)
    {
        await PrepareEnhancementRunAsync(job, configPath, cancellationToken);
        var stages = await BuildStageConfigsAsync(job, configPath);
        var includesEnrichmentStage = stages.Any(stage =>
            string.Equals(stage.Name, AutoTagLiterals.EnrichmentStage, StringComparison.OrdinalIgnoreCase));
        var includesEnhancementStage = stages.Any(stage =>
            string.Equals(stage.Name, AutoTagLiterals.EnhancementStage, StringComparison.OrdinalIgnoreCase));
        var includesEnhancementWorkflows = ShouldRunIntegratedEnhancementWorkflows(job, configPath);
        RegisterStageRuntimeConfigPaths(runtimeConfigPaths, stages);
        if (await TryMarkNoStagesConfigured(job, stages, includesEnhancementWorkflows))
        {
            return;
        }
        var initialEnrichmentCheckpointSeededForThisRun = EnsureInitialEnrichmentResumeCheckpoint(job, stages);

        var execution = await ExecuteStagesAsync(job, stages, path, configPath, fileOutcomes, cancellationToken, initialEnrichmentCheckpointSeededForThisRun);
        if (!execution.Success || IsTerminalStopStatus(job.Status))
        {
            await FinalizeStageExecution(job, execution.Success);
            return;
        }

        await RunSuccessPostProcessingAsync(
            job,
            path,
            new SuccessPostProcessingContext
            {
                ConfigPath = configPath,
                IncludesEnrichmentStage = includesEnrichmentStage,
                IncludesEnhancementStage = includesEnhancementStage,
                IncludesEnhancementWorkflows = includesEnhancementWorkflows,
                FileOutcomes = fileOutcomes
            },
            cancellationToken);
        await FinalizeStageExecution(job, success: true);
    }

    private async Task RunSuccessPostProcessingAsync(
        AutoTagJob job,
        string path,
        SuccessPostProcessingContext context,
        CancellationToken cancellationToken)
    {
        var isExternalFileEnrichment = IsExternalFileEnrichmentRunIntent(job.RunIntent);

        // Sidecars run BEFORE the move for both external-file operations. They are written beside the
        // staged audio and travel with it into the library, which is what lets them be resolved from the
        // provider identity the tagging chain just wrote. Running them afterwards meant ingesting the moved
        // files into the library purely to obtain track ids to look lyrics up by - staging a file into the
        // library in order to ask about it, and leaving the library carrying rows for files that are still
        // in the middle of being enriched.
        if (isExternalFileEnrichment)
        {
            await RunExternalFileStagedSidecarsAsync(
                job,
                path,
                context.ConfigPath,
                context.FileOutcomes,
                cancellationToken);
        }

        var autoMove = await RunFinalAutoMoveAsync(job, path, context.ConfigPath, context.FileOutcomes, cancellationToken);
        if (isExternalFileEnrichment && !autoMove.Completed)
        {
            throw new InvalidOperationException(
                autoMove.Summary.Error ?? $"{DescribeExternalFileEnrichment(job.RunIntent)} finalization did not move every fully enriched file.");
        }
        await RunIntegratedEnhancementWorkflowsAsync(
            job,
            path,
            context.ConfigPath,
            context.IncludesEnhancementWorkflows,
            cancellationToken,
            autoMove.Summary,
            sidecarsAlreadyRunStaged: isExternalFileEnrichment);
        var hasEnhancementWork = context.IncludesEnhancementStage
            || context.IncludesEnhancementWorkflows
            || isExternalFileEnrichment;
        if (!isExternalFileEnrichment)
        {
            // External-file enrichment already ingested the moved paths before its sidecar
            // lookup; the lookup resolves track identities at the moved paths.
            await IngestKnownFilesAfterAutoMoveAsync(
                job,
                autoMove.Summary,
                cancellationToken);
        }
        await TriggerConfiguredMediaServerRefreshAfterEnhancementAsync(
            job,
            hasEnhancementWork,
            cancellationToken);
        if (hasEnhancementWork)
        {
            await IngestInPlaceEnhancedFilesAsync(job, cancellationToken);
        }
    }

    private static bool IsTerminalRunStatus(string? status)
    {
        return string.Equals(status, AutoTagLiterals.CompletedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.FailedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.CanceledStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.InterruptedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.PausedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.ResumedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.SkippedStatus, StringComparison.OrdinalIgnoreCase);
    }

    private void PruneOrphanedHistoryDirectories(string root, HashSet<string> retainedIds, DateTimeOffset cutoffUtc)
    {
        try
        {
            if (!Directory.Exists(root))
            {
                return;
            }

            foreach (var directory in Directory.EnumerateDirectories(root))
            {
                var jobId = Path.GetFileName(directory);
                if (string.IsNullOrWhiteSpace(jobId)
                    || _activeJobIds.ContainsKey(jobId)
                    || retainedIds.Contains(jobId))
                {
                    continue;
                }

                if (GetFileSystemTimestampUtc(directory) < cutoffUtc)
                {
                    DeleteArchivedRunFiles(jobId);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Failed to prune orphaned AutoTag history directories from {Root}.", root);
            }
        }
    }

    private static bool IsRunningStatus(string? status)
        => string.Equals(status?.Trim(), AutoTagLiterals.RunningStatus, StringComparison.OrdinalIgnoreCase);
}
