using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services.AutoTag;
using DeezSpoTag.Web.Services.CoverPort;

namespace DeezSpoTag.Web.Services;

public partial class AutoTagService
{
    private const string EnabledField = "enabled";
    private const int EnhancementBatchSize = 40;
    private static readonly string[] MissingCoreMetadataTags =
    {
        "title", "artist", "album", "albumArtist", "trackNumber"
    };
    private readonly record struct EnhancementWorkflowOutcome(string Status, string Message)
    {
        public static EnhancementWorkflowOutcome Completed(string message) => new(AutoTagLiterals.CompletedStatus, message);
        public static EnhancementWorkflowOutcome Skipped(string message) => new("skipped", message);
    }
    private sealed record EnhancementBatchContext(
        IReadOnlyList<string> OriginalFiles,
        IReadOnlyList<string> CurrentFiles,
        IReadOnlyDictionary<long, List<string>> FilesByFolder);
    private sealed record FolderUniformityIdentity(string? Title, string? Artist, string? Album);
    private sealed record FolderUniformityOperation(string ItemKind, string OperationKind, string SourcePath, string? DestinationPath);

    private sealed record QualityCheckOptions(
        bool FlagMissingTags,
        bool FlagMismatchedMetadata,
        bool FlagDuplicates,
        bool UseDuplicatesFolder,
        bool UseShazamForDedupe,
        string? DuplicatesFolderName,
        bool QueueAtmosAlternatives,
        bool QueueTechnicalProfileUpgrades,
        bool RunQualityUpgradeStage,
        bool RunQualityScanner,
        IReadOnlyList<string> TechnicalProfiles)
    {
        public bool ShouldRunAnyWorkflow => FlagMissingTags
            || FlagMismatchedMetadata
            || RunQualityScanner
            || FlagDuplicates;
    }

    private sealed record SidecarLyricsOptions(
        bool QueueLyricsRefresh,
        bool RemoveLineSyncedTtml,
        bool RewriteLineSyncedTtml)
    {
        public bool ShouldRun => QueueLyricsRefresh || RemoveLineSyncedTtml || RewriteLineSyncedTtml;
    }

    private async Task PrepareEnhancementRunAsync(
        AutoTagJob job,
        string configPath,
        CancellationToken cancellationToken)
    {
        if (!IsEnhancementRunIntent(job.RunIntent))
        {
            return;
        }

        var root = LoadConfigRoot(configPath);
        if (root?[AutoTagLiterals.EnhancementStage] is not JsonObject enhancementRoot)
        {
            return;
        }

        var existingTargets = ReadStringList(root, AutoTagLiterals.TargetFilesKey);
        var requestedCount = existingTargets.Count;
        var reason = existingTargets.Count > 0
            ? (string.Equals(job.RunIntent, AutoTagLiterals.RunIntentEnhancementRecentDownloads, StringComparison.OrdinalIgnoreCase)
                ? EnhancementTargetReasons.RecentDownloads
                : EnhancementTargetReasons.ExplicitTarget)
            : EnhancementTargetReasons.FolderEnumeration;

        // A checks run with the missing-metadata audit on narrows the run's targets to the
        // audited files, whatever else the profile has switched on: gap filling, sidecars and
        // folder tidy-up then repair exactly those files. The gate is the job's checks marker
        // plus the audit toggle — never the legacy enabled flag, and no longer "nothing else
        // selected" — so ticking a second check cannot silently widen the run back to the
        // whole library.
        if (ShouldNarrowToMissingCoreMetadata(IsChecksRun(job), enhancementRoot) && existingTargets.Count == 0)
        {
            var enabledFolders = await ResolveEnabledMusicFoldersAsync(cancellationToken);
            var scopedFolders = ResolveEnhancementJobFolders(
                job,
                enhancementRoot,
                enabledFolders,
                AutoTagLiterals.EnhancementFeatureQualityChecks);
            if (scopedFolders.Count == 0)
            {
                throw new InvalidOperationException("Enhancement could not resolve an enabled music folder scope.");
            }

            SetEnhancementPhase(job, "missing-core-metadata-db-audit", 0, 1);
            AppendLog(job, $"enhancement missing core metadata DB audit starting for {scopedFolders.Count} indexed folder scope(s).");
            var missingFiles = await _libraryRepository.GetMissingCoreMetadataFilesAsync(
                scopedFolders.Select(folder => folder.Id).ToList(),
                cancellationToken);
            var (repairableFiles, unofficialCount) = await PartitionUnofficialMashupsAsync(missingFiles, IsMashupCandidateIdentifiedAsync, cancellationToken);
            if (unofficialCount > 0)
            {
                AppendLog(
                    job,
                    $"enhancement missing core metadata DB audit: {unofficialCount} mashup/unofficial file(s) classified as unofficial and left out of the repair targets.");
            }

            var missingTargets = repairableFiles
                .Select(file => file.FilePath)
                .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            AppendLog(job, $"enhancement missing core metadata DB audit finished: {missingFiles.Count} indexed file(s)");
            SetEnhancementPhase(job, "missing-core-metadata-db-audit", 1, 1);
            if (missingTargets.Count > 0)
            {
                requestedCount = repairableFiles.Count;
                reason = EnhancementTargetReasons.MissingCoreMetadata;
                existingTargets = missingTargets;
                WriteStringList(root, AutoTagLiterals.TargetFilesKey, existingTargets);
                root[AutoTagLiterals.EnhancementUntrustedTargetsKey] = true;
                File.WriteAllText(configPath, root.ToJsonString(_jsonOptions), new System.Text.UTF8Encoding(false));
            }
            else
            {
                requestedCount = 0;
                reason = EnhancementTargetReasons.FolderEnumeration;
                existingTargets = new List<string>();
                root.Remove(AutoTagLiterals.TargetFilesKey);
                root.Remove(AutoTagLiterals.EnhancementUntrustedTargetsKey);
                File.WriteAllText(configPath, root.ToJsonString(_jsonOptions), new System.Text.UTF8Encoding(false));
                AppendLog(job, "enhancement missing core metadata DB audit found no files; gap-fill will use the selected folder.");
            }
        }

        var manifest = await BuildEnhancementRunManifestAsync(
            job,
            root,
            existingTargets,
            reason,
            requestedCount,
            cancellationToken);
        PersistEnhancementRunManifest(job, manifest);
        ApplyManifestTarget(job, manifest);
        var stale = Math.Max(0, manifest.RequestedCount - manifest.UsableCount);
        AppendLog(
            job,
            $"enhancement target: reason={manifest.Reason} requested={manifest.RequestedCount} usable={manifest.UsableCount} stale={stale}");
    }

    /// <summary>
    /// True when a checks run has the missing-core-metadata audit switched on. The audit's file
    /// list then becomes the run's target set, so the profile's repair sections work on exactly
    /// the files the audit found. The gate is the job's checks marker plus the audit toggle; the
    /// legacy <c>qualityChecks.enabled</c> flag is still written as the run marker but is no
    /// longer consulted here, and a second ticked check no longer disables the narrowing.
    /// </summary>
    private static bool IsChecksRun(AutoTagJob job)
        => IsQualityChecksOnlyRun(job)
           || job.SelectedEnhancementFeatures.Contains(
               EnhancementWorkflowSelection.QualityChecks,
               StringComparer.OrdinalIgnoreCase);

    internal static bool ShouldNarrowToMissingCoreMetadata(bool isChecksRun, JsonObject enhancementRoot)
    {
        return isChecksRun
            && EnhancementWorkflowSelection.HasConfiguredQualityChecks(enhancementRoot)
            && enhancementRoot["qualityChecks"] is JsonObject qualityChecks
            && ReadBool(qualityChecks, "flagMissingTags") == true;
    }

    /// <summary>
    /// Splits the missing-metadata audit into files the run can repair and mashup/unofficial files
    /// it should not aim at. A pattern-matched mashup candidate is only unofficial when the
    /// fingerprint → platform chain (including MusicBrainz) cannot identify it; a confidently
    /// identified candidate is taggable and is repaired like any other file.
    /// </summary>
    internal static async Task<(List<MissingCoreMetadataFileDto> Repairable, int Unofficial)> PartitionUnofficialMashupsAsync(
        IReadOnlyList<MissingCoreMetadataFileDto> files,
        Func<MissingCoreMetadataFileDto, CancellationToken, Task<bool>> isIdentifiedAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(isIdentifiedAsync);

        var repairable = new List<MissingCoreMetadataFileDto>(files.Count);
        var unofficial = 0;
        foreach (var file in files)
        {
            if (!MashupClassifier.IsMashupFile(file.FilePath)
                && !MashupClassifier.IsMashupTitle(file.Title))
            {
                repairable.Add(file);
                continue;
            }

            if (await isIdentifiedAsync(file, cancellationToken))
            {
                repairable.Add(file);
                continue;
            }

            unofficial++;
        }

        return (repairable, unofficial);
    }

    /// <summary>
    /// Production identification chain for a mashup candidate: an identity already stored by the
    /// scanner is enough, otherwise fingerprint first and then look on the platforms including
    /// MusicBrainz.
    /// </summary>
    private Task<bool> IsMashupCandidateIdentifiedAsync(
        MissingCoreMetadataFileDto file,
        CancellationToken cancellationToken)
        => file.HasProviderIdentity
            ? Task.FromResult(true)
            : _quickTagService.IsConfidentlyIdentifiedAsync(file.FilePath, file.Title, file.Artist, cancellationToken);

    private async Task<EnhancementRunManifest> BuildEnhancementRunManifestAsync(
        AutoTagJob job,
        JsonObject root,
        IReadOnlyList<string> configuredTargets,
        string reason,
        int requestedCount,
        CancellationToken cancellationToken)
    {
        var manifestRoot = job.RootPath ?? root["path"]?.GetValue<string>();
        var paths = configuredTargets.Count > 0
            ? configuredTargets
                .Select(NormalizePathForJob)
                .Where(path => !string.IsNullOrWhiteSpace(path)
                    && File.Exists(path)
                    && (string.IsNullOrWhiteSpace(manifestRoot)
                        || !DownloadPathResolver.IsUnderTopLevelIncompleteDirectory(manifestRoot, path)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
            : EnumerateEnhancementRootAudioFiles(manifestRoot, root);
        if (requestedCount <= 0)
        {
            requestedCount = paths.Count;
        }

        var trackIdsByPath = paths.Count == 0
            ? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
            : await _libraryRepository.GetTrackIdsByFilePathsAsync(paths, cancellationToken);
        var items = paths
            .Select(path => new EnhancementRunManifestItem
            {
                TrackId = trackIdsByPath.TryGetValue(path, out var trackId) ? trackId : null,
                OriginalPath = path,
                CurrentPath = path
            })
            .ToList();
        return new EnhancementRunManifest
        {
            Reason = reason,
            RequestedCount = requestedCount,
            UsableCount = items.Count,
            Items = items
        };
    }

    private static List<string> EnumerateEnhancementRootAudioFiles(string? rootPath, JsonObject root)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return new List<string>();
        }

        var includeSubfolders = ReadBool(root, AutoTagLiterals.IncludeSubfoldersKey) ?? true;
        var option = includeSubfolders ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        return Directory.EnumerateFiles(rootPath, "*.*", option)
            .Where(path => !DownloadPathResolver.IsUnderTopLevelIncompleteDirectory(rootPath, path))
            .Where(path => EligibleAudioExtensions.Contains(Path.GetExtension(path)))
            .Select(NormalizePathForJob)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void PersistEnhancementRunManifest(AutoTagJob job, EnhancementRunManifest manifest)
    {
        Directory.CreateDirectory(_runtimeConfigDir);
        var path = GetEnhancementManifestPath(job.Id);
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(manifest, _jsonOptions),
            new System.Text.UTF8Encoding(false));
        job.EnhancementManifestPath = path;
    }

    private EnhancementRunManifest? LoadEnhancementRunManifest(AutoTagJob job)
    {
        var path = string.IsNullOrWhiteSpace(job.EnhancementManifestPath)
            ? GetEnhancementManifestPath(job.Id)
            : job.EnhancementManifestPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<EnhancementRunManifest>(File.ReadAllText(path), _jsonOptions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Enhancement manifest could not be read for job {JobId}.", job.Id);
            return null;
        }
    }

    private void SaveEnhancementRunManifest(AutoTagJob job, EnhancementRunManifest manifest)
    {
        ApplyManifestTarget(job, manifest);
        PersistEnhancementRunManifest(job, manifest);
        SaveJob(job);
    }

    private static void ApplyManifestTarget(AutoTagJob job, EnhancementRunManifest manifest)
    {
        job.TargetReason = manifest.Reason;
        job.TargetRequested = manifest.RequestedCount;
        job.TargetUsable = manifest.UsableCount;
        job.EnhancementFoundCount = manifest.RequestedCount;
        job.TotalItems = manifest.UsableCount;
    }

    private string GetEnhancementManifestPath(string jobId)
        => Path.Join(_runtimeConfigDir, $"autotag-{jobId}-manifest.json");

    /// <summary>
    /// Folder uniformity physically relocates files after gap filling recorded their enhanced
    /// paths. Post-processing ingests the paths on the job, so a moved file has to be retargeted
    /// here or its final path would never reach known-file ingestion.
    /// </summary>
    private static void RetargetEnhancedFilePaths(
        AutoTagJob job,
        IReadOnlyDictionary<string, string> moves)
    {
        if (moves.Count == 0)
        {
            return;
        }

        for (var index = 0; index < job.EnhancedFilePaths.Count; index++)
        {
            var current = NormalizePathForJob(job.EnhancedFilePaths[index]);
            if (!moves.TryGetValue(current, out var destination)
                || string.Equals(current, destination, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            job.EnhancedFilePaths[index] = NormalizePathForJob(destination);
        }
    }

    private void UpdateManifestPathsFromReports(
        AutoTagJob job,
        IReadOnlyList<AutoTagLibraryOrganizer.AutoTagOrganizerReport> reports)
    {
        var manifest = LoadEnhancementRunManifest(job);
        if (manifest == null || manifest.Items.Count == 0)
        {
            return;
        }

        var moves = reports
            .SelectMany(static report => report.Entries)
            .Select(TryParseMoveFileEntry)
            .Where(static move => move.Source != null && move.Destination != null)
            .ToDictionary(
                static move => NormalizePathForJob(move.Source!),
                static move => NormalizePathForJob(move.Destination!),
                StringComparer.OrdinalIgnoreCase);
        if (moves.Count == 0)
        {
            return;
        }

        var changed = false;
        foreach (var item in manifest.Items)
        {
            if (!moves.TryGetValue(item.CurrentPath, out var destination)
                && !moves.TryGetValue(item.OriginalPath, out destination))
            {
                continue;
            }

            if (string.Equals(item.CurrentPath, destination, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            AppendLog(job, $"enhancement path updated: {item.CurrentPath} -> {destination}");
            item.CurrentPath = destination;
            changed = true;
        }

        if (changed)
        {
            SaveEnhancementRunManifest(job, manifest);
        }
    }

    private void UpdateManifestPathsFromDuplicateModifications(
        AutoTagJob job,
        IReadOnlyList<DuplicateCleanModification> modifications)
    {
        var manifest = LoadEnhancementRunManifest(job);
        if (manifest == null || modifications.Count == 0)
        {
            return;
        }

        var bySource = modifications.ToDictionary(
            modification => NormalizePathForJob(modification.SourcePath),
            modification => NormalizePathForJob(modification.DestinationPath ?? modification.SourcePath),
            StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var item in manifest.Items)
        {
            if (!bySource.TryGetValue(NormalizePathForJob(item.CurrentPath), out var destination))
            {
                continue;
            }

            item.CurrentPath = destination;
            changed = true;
        }

        if (changed)
        {
            SaveEnhancementRunManifest(job, manifest);
        }
    }

    private static List<FolderDto> ResolveEnhancementJobFolders(
        AutoTagJob job,
        JsonObject enhancementRoot,
        IReadOnlyList<FolderDto> enabledFolders,
        string? featureOverride = null)
    {
        var feature = string.IsNullOrWhiteSpace(featureOverride) ? job.EnhancementFeature : featureOverride;
        JsonObject? section = feature switch
        {
            AutoTagLiterals.EnhancementFeatureGapFill => enhancementRoot["gapFilling"] as JsonObject,
            AutoTagLiterals.EnhancementFeatureFolderUniformity => enhancementRoot["folderUniformity"] as JsonObject,
            AutoTagLiterals.EnhancementFeatureQualityChecks => enhancementRoot["qualityChecks"] as JsonObject,
            AutoTagLiterals.EnhancementFeatureSidecars
                or AutoTagLiterals.EnhancementPhaseSidecarsLyrics
                or AutoTagLiterals.EnhancementPhaseSidecarsCovers
                or AutoTagLiterals.EnhancementFeatureCoverMaintenance
                => ResolveSidecarFolderSection(enhancementRoot),
            _ => null
        };
        var requestedIds = section == null
            ? enhancementRoot
                .SelectMany(pair => pair.Value is JsonObject value ? ParseFolderIds(value, "folderIds") : [])
                .Distinct()
                .ToList()
            : ParseFolderIds(section, "folderIds");
        if (requestedIds.Count > 0)
        {
            var selected = requestedIds.ToHashSet();
            return enabledFolders.Where(folder => selected.Contains(folder.Id)).ToList();
        }

        return enabledFolders
            .Where(folder => !string.IsNullOrWhiteSpace(job.RootPath) && PathsOverlap(job.RootPath, folder.RootPath))
            .ToList();
    }

    private void SetEnhancementPhase(
        AutoTagJob job,
        string phase,
        int processed,
        int total,
        int currentBatch = 0,
        int batchCount = 0,
        int batchProcessed = 0,
        int batchSize = 0)
    {
        lock (job)
        {
            job.CurrentPhase = phase;
            job.CurrentBatch = Math.Max(0, currentBatch);
            job.BatchCount = Math.Max(0, batchCount);
            job.BatchProcessed = Math.Max(0, batchProcessed);
            job.BatchSize = Math.Max(0, batchSize);
            job.ProcessedItems = Math.Max(job.ProcessedItems, Math.Max(0, processed));
            job.TotalItems = job.TargetUsable > 0
                ? job.TargetUsable
                : Math.Max(0, total);
            if (job.TotalItems > 0)
            {
                job.Progress = Math.Clamp(job.ProcessedItems / (double)job.TotalItems, 0d, 1d);
            }

            job.CurrentPlatform = string.IsNullOrWhiteSpace(job.EnhancementFeature)
                ? AutoTagLiterals.EnhancementStage
                : job.EnhancementFeature;
            SaveJob(job);
        }
    }

    private void PublishEnhancementPhaseHeartbeat(AutoTagJob job, string feature, string message)
    {
        SetEnhancementPhase(
            job,
            feature,
            job.ProcessedItems,
            job.TotalItems,
            job.CurrentBatch,
            job.BatchCount,
            job.BatchProcessed,
            job.BatchSize);
        var update = new TaggingStatusWrap
        {
            Platform = feature,
            Progress = job.Progress,
            Status = new TaggingStatus
            {
                Status = AutoTagLiterals.TaggingStatus,
                Path = job.RootPath ?? string.Empty,
                Message = message
            }
        };
        job.LastStatus = update;
        AppendStatusHistory(job, update);
        SaveJob(job);
    }

    private string? BuildLyricsCoverUrl(string? coverPath)
    {
        if (string.IsNullOrWhiteSpace(coverPath) || string.IsNullOrWhiteSpace(_runtimeConfigDir) || !File.Exists(coverPath)) return null;
        try
        {
            byte[]? bytes;
            if (new[] { ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif" }
                .Contains(Path.GetExtension(coverPath), StringComparer.OrdinalIgnoreCase))
                bytes = File.ReadAllBytes(coverPath);
            else
            {
                using var audio = TagLib.File.Create(coverPath);
                bytes = audio.Tag.Pictures?.FirstOrDefault(picture => picture.Type == TagLib.PictureType.FrontCover)?.Data?.Data
                    ?? audio.Tag.Pictures?.FirstOrDefault()?.Data?.Data;
            }
            if (bytes is not { Length: > 0 }) return null;
            // History outlives staging paths. Reuse the existing image cache and authorized image endpoint.
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            var cached = Path.Join(Path.GetDirectoryName(Path.GetDirectoryName(_runtimeConfigDir)!)!, "library-thumbs", "autotag-" + hash + ".jpg");
            if (!File.Exists(cached))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
                using var image = Image.Load(bytes);
                image.Mutate(operation => operation.Resize(new ResizeOptions { Mode = ResizeMode.Max, Size = new Size(240, 240) }));
                image.SaveAsJpeg(cached);
            }
            return $"/api/library/image?path={Uri.EscapeDataString(cached)}&size=240";
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex)
            || ex is SixLabors.ImageSharp.ImageFormatException)
        {
            _logger?.LogDebug(ex, "Could not cache the sidecar history thumbnail.");
            return null;
        }
    }

    private void RecordEnhancementItemStatus(
        AutoTagJob job,
        string feature,
        string path,
        string status,
        string? message,
        int processed,
        int total,
        int currentBatch,
        int batchCount,
        int batchProcessed,
        int batchSize,
        LyricsRefreshTrackResult? lyrics = null,
        IReadOnlyList<string>? artworkBadges = null,
        IReadOnlyList<string>? lyricsBadges = null,
        string? sourceTitle = null,
        string? sourceArtist = null,
        string? coverPath = null,
        bool countOutcome = true,
        long? trackId = null,
        string? activityState = null,
        string? itemKind = null,
        string? operationKind = null,
        string? sourcePath = null,
        string? destinationPath = null,
        string? sourceAlbum = null,
        string? artistImageUrl = null,
        string? albumImageUrl = null)
    {
        lock (job)
        {
            SetEnhancementPhase(job, feature, processed, total, currentBatch, batchCount, batchProcessed, batchSize);
            var update = new TaggingStatusWrap
            {
                Platform = feature,
                Progress = total > 0 ? Math.Clamp(processed / (double)total, 0d, 1d) : 0d,
                FileIndex = Math.Max(0, processed - 1),
                FileCount = total,
                Status = new TaggingStatus
                {
                    Status = status,
                    ActivityState = activityState,
                    Path = path,
                    Message = message,
                    ItemKind = itemKind,
                    OperationKind = operationKind,
                    SourcePath = sourcePath,
                    DestinationPath = destinationPath,
                    SourceAlbum = sourceAlbum,
                    ArtistImageUrl = artistImageUrl,
                    AlbumImageUrl = albumImageUrl,
                    SourceTitle = FirstNonEmpty(lyrics?.Title, sourceTitle),
                    SourceArtist = FirstNonEmpty(lyrics?.ArtistName, sourceArtist),
                    LyricsTrackId = lyrics?.TrackId ?? trackId,
                    LyricsCoverUrl = BuildLyricsCoverUrl(lyrics?.CoverPath ?? coverPath ?? path),
                    LyricsBadges = MergeSidecarBadges(lyrics?.TimingBadges, lyricsBadges),
                    ArtworkBadges = MergeSidecarBadges(artworkBadges, null)
                }
            };
            job.LastStatus = update;
            AppendStatusHistory(job, update);
            if (countOutcome)
            {
                switch (status)
                {
                    case AutoTagLiterals.OkStatus:
                    case AutoTagLiterals.TaggedStatus:
                        job.OkCount++;
                        break;
                    case AutoTagLiterals.ErrorStatus:
                        job.ErrorCount++;
                        break;
                    case AutoTagLiterals.ReviewStatus:
                        job.ReviewCount++;
                        break;
                    case AutoTagLiterals.SkippedStatus:
                        job.SkippedCount++;
                        break;
                }
            }
            SaveJob(job);
        }
    }

    private async Task RunIntegratedEnhancementWorkflowsAsync(
        AutoTagJob job,
        string rootPath,
        string configPath,
        bool includesEnhancementWorkflows,
        CancellationToken cancellationToken,
        AutoTagMoveSummary? autoMoveSummary = null,
        bool sidecarsAlreadyRunStaged = false)
    {
        // Soulseek enrichment reaches this workflow on the same terms as manual enrichment: it has no
        // enhancement stage of its own, so this is where its shared behaviour lives.
        var isExternalFileEnrichment = IsExternalFileEnrichmentRunIntent(job.RunIntent);
        if ((!includesEnhancementWorkflows && !isExternalFileEnrichment)
            || !ShouldRunIntegratedWorkflowsForIntent(job.RunIntent)
            || !IsWorkflowTriggerAllowedForIntent(job.RunIntent, job.Trigger))
        {
            return;
        }

        var root = LoadConfigRoot(configPath);
        if (root == null)
        {
            return;
        }
        var enhancementRoot = root[AutoTagLiterals.EnhancementStage] as JsonObject ?? new JsonObject();

        // The staged sidecar phase already ran before the move, writing beside the audio so the files
        // travelled into the library together. Running it again here would resolve every file a second
        // time, against library ids that now exist only because the move ingested them.
        if (isExternalFileEnrichment && sidecarsAlreadyRunStaged)
        {
            return;
        }

        // Manual enrichment just moved its fully enriched files to the destination
        // library folder. Sidecar lookups run on those moved files with their library
        // track identity, after the library has ingested the moved paths.
        var movedFiles = IsExternalFileEnrichmentRunIntent(job.RunIntent) && autoMoveSummary is { MovedCount: > 0 }
            ? autoMoveSummary.ChangedFilePaths
            : null;
        if (movedFiles != null)
        {
            await IngestKnownFilesAfterAutoMoveAsync(job, autoMoveSummary!, cancellationToken);
        }

        if (isExternalFileEnrichment && movedFiles != null)
        {
            var enabledFolders = await ResolveEnabledMusicFoldersAsync(cancellationToken);
            await RunManualEnrichmentBatchSidecarsAsync(
                job,
                configPath,
                root,
                enhancementRoot,
                enabledFolders,
                autoMoveSummary!,
                movedFiles,
                cancellationToken);
            return;
        }

        // Quality checks and folder uniformity keep the enhancement-intent gate: their
        // folder scoping is built for enhancement runs. Manual enrichment gets the
        // sidecar lookup only; download enrichment gets neither (its sidecars are
        // produced by the download prefetch).
        if (!ShouldRunEnhancementForIntent(job.RunIntent))
        {
            return;
        }

        // Quality Checks is deliberately NOT part of the combined run. It only inspects
        // and flags; it does not tag or move files, so it runs as its own job triggered
        // from its own section. See RunQualityChecksOnlyAsync.
        if (IsQualityChecksOnlyRun(job))
        {
            var enabledFolders = await ResolveEnabledMusicFoldersAsync(cancellationToken);
            await RunQualityChecksOnlyAsync(
                job,
                rootPath,
                enhancementRoot,
                enabledFolders,
                configPath,
                cancellationToken);
            return;
        }

        var selected = ResolveSelectedEnhancementFeatures(job, root, enhancementRoot);
        PersistResolvedEnhancementSelection(job, selected);
        if (!selected.Contains(EnhancementWorkflowSelection.GapFill, StringComparer.OrdinalIgnoreCase)
            && (selected.Contains(EnhancementWorkflowSelection.Sidecars, StringComparer.OrdinalIgnoreCase)
                || string.Equals(job.FolderUniformityRunMode, EnhancementWorkflowSelection.FolderUniformityModeBatchScoped, StringComparison.OrdinalIgnoreCase)))
        {
            await RunWorkflowOnlyEnhancementBatchesAsync(job, configPath, cancellationToken);
            return;
        }

        if (string.Equals(job.FolderUniformityRunMode, EnhancementWorkflowSelection.FolderUniformityModeLibraryWide, StringComparison.OrdinalIgnoreCase))
        {
            var enabledFolders = await ResolveEnabledMusicFoldersAsync(cancellationToken);
            await RunEnhancementWorkflowAsync(
                job,
                AutoTagLiterals.EnhancementFeatureFolderUniformity,
                token => RunConfiguredFolderUniformityAsync(job, rootPath, enhancementRoot, enabledFolders, configPath, token),
                cancellationToken);
        }
    }

    /// <summary>
    /// True when the job was started for Quality Checks alone — either from the section's own
    /// "Run Selected Checks" action or any other single-feature trigger. A combined run never
    /// carries a single feature, so this cannot match one.
    /// </summary>
    private static bool IsQualityChecksOnlyRun(AutoTagJob job)
        => string.Equals(
            job.EnhancementFeature,
            AutoTagLiterals.EnhancementFeatureQualityChecks,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The Quality Checks executor. The run's repair work (gap filling, sidecars, folder tidy-up)
    /// has already been applied over the narrowed target list by the stage pipeline, so this only
    /// runs the checks themselves — the missing-metadata audit, duplicate scan, Atmos and
    /// technical-profile queues — against the single scoped library.
    /// </summary>
    private async Task RunQualityChecksOnlyAsync(
        AutoTagJob job,
        string rootPath,
        JsonObject enhancementRoot,
        IReadOnlyList<DeezSpoTag.Services.Library.FolderDto> enabledFolders,
        string configPath,
        CancellationToken cancellationToken)
    {
        // Quality Checks is manual-only: it runs on demand from its own section and never as part
        // of a scheduled or combined run. Because it has no schedule tick, its runnability comes
        // from the checks being configured rather than from the legacy "enabled" flag.
        if (!EnhancementWorkflowSelection.HasConfiguredQualityChecks(enhancementRoot))
        {
            return;
        }

        // The profile decides whether the run can repair the files it finds. When gap filling,
        // sidecars and folder tidy-up are all off it can only report, so warn up front rather than
        // letting the user believe files were repaired.
        var checksConfigRoot = LoadConfigRoot(configPath);
        if (checksConfigRoot == null || !EnhancementWorkflowSelection.HasAnyRepairSectionsEnabled(checksConfigRoot))
        {
            AppendLog(
                job,
                "warning: quality checks run: this library's profile has gap filling, sidecars and folder tidy-up all off, so files will only be reported on, not repaired.");
        }

        await RunEnhancementWorkflowAsync(
            job,
            AutoTagLiterals.EnhancementFeatureQualityChecks,
            token => RunConfiguredQualityChecksAsync(
                job,
                rootPath,
                enhancementRoot,
                enabledFolders,
                configPath,
                token),
            cancellationToken);
    }

    /// <summary>
    /// Persists a finding as soon as genre resolution records it, into the existing pending
    /// batch state. A forced save makes the signature durable before the file's resume
    /// checkpoint can advance.
    /// </summary>
    private void RecordEnhancementBatchFindings(
        AutoTagJob job,
        int batchNumber,
        int batchCount,
        IReadOnlyList<string> signatures,
        IReadOnlyList<string>? batchFiles)
    {
        if (signatures.Count == 0) return;
        var pending = job.EnhancementBatchState.Pending;
        if (pending == null || pending.BatchNumber != batchNumber || pending.BatchCount != batchCount)
        {
            pending = new AutoTagPendingEnhancementBatch
            {
                BatchNumber = batchNumber,
                BatchCount = batchCount
            };
            job.EnhancementBatchState.Pending = pending;
            job.EnhancementBatchState.BatchCount = batchCount;
        }

        var changed = false;
        if (batchFiles is { Count: > 0 } && pending.OriginalPaths.Count == 0)
        {
            var paths = batchFiles.Select(NormalizePathForJob)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            pending.OriginalPaths = paths.ToList();
            pending.CurrentPaths = paths.ToList();
            changed = true;
        }

        foreach (var signature in signatures)
        {
            if (string.IsNullOrWhiteSpace(signature)
                || pending.FindingSignatures.Contains(signature, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            pending.FindingSignatures.Add(signature);
            changed = true;
        }

        // File processing is still in progress here. Never let replay treat this batch as
        // completed just because a finding (and its paths) have been persisted.
        pending.FileProcessingComplete = false;
        if (changed) pending.NeedsPersistence = true;
        // A previous save attempt may have failed after mutating these in-memory values;
        // NeedsPersistence makes the retry attempt the write again instead of silently
        // treating the already-current object as saved.
        if (pending.NeedsPersistence && !SaveJob(job))
        {
            throw new AutoTagJobPersistenceException(
                "Could not durably persist enhancement batch findings; the file checkpoint was not advanced.");
        }
    }

    private async Task RunCoordinatedEnhancementBatchAsync(
        AutoTagJob job,
        string configPath,
        AutoTagCompletedBatch batch,
        CancellationToken cancellationToken)
    {
        var root = LoadConfigRoot(configPath);
        if (root?[AutoTagLiterals.EnhancementStage] is not JsonObject enhancementRoot)
        {
            return;
        }

        var selected = ResolveSelectedEnhancementFeatures(job, root, enhancementRoot);
        PersistResolvedEnhancementSelection(job, selected);
        var pending = job.EnhancementBatchState.Pending;
        if (pending == null || pending.BatchNumber != batch.BatchNumber || pending.BatchCount != batch.BatchCount)
        {
            pending = new AutoTagPendingEnhancementBatch
            {
                BatchNumber = batch.BatchNumber,
                BatchCount = batch.BatchCount
            };
        }

        // Findings recorded during file processing may already be persisted on this pending
        // state (including after a restart); keep them and fill in the paths when the batch
        // reaches its coordinated completion boundary.
        var paths = batch.Files.Select(NormalizePathForJob).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (pending.OriginalPaths.Count == 0) pending.OriginalPaths = paths.ToList();
        if (pending.CurrentPaths.Count == 0) pending.CurrentPaths = paths.ToList();
        if (selected.Contains(EnhancementWorkflowSelection.GapFill, StringComparer.OrdinalIgnoreCase)
            && !pending.CompletedFeatures.Contains(EnhancementWorkflowSelection.GapFill, StringComparer.OrdinalIgnoreCase))
        {
            pending.CompletedFeatures.Add(EnhancementWorkflowSelection.GapFill);
        }
        // The coordinated completion boundary is only reached after the file pass. Replay
        // uses this flag to avoid announcing a batch whose files are still being processed.
        pending.FileProcessingComplete = true;
        pending.NeedsPersistence = true;
        job.EnhancementBatchState.Pending = pending;
        job.EnhancementBatchState.BatchCount = batch.BatchCount;
        if (!SaveJob(job))
        {
            throw new AutoTagJobPersistenceException(
                "Could not durably persist the completed enhancement batch state.");
        }

        var currentFiles = pending.CurrentPaths
            .Select(NormalizePathForJob)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (currentFiles.Count == 0)
        {
            AppendLog(job, "enhancement batch skipped: no existing audio files remained after gap-fill.");
            job.EnhancementBatchState.NextBatchIndex = Math.Max(job.EnhancementBatchState.NextBatchIndex, batch.BatchNumber);
            job.EnhancementBatchState.Pending = null;
            SaveJob(job);
            return;
        }

        job.EnhancementGapFilledCount += currentFiles.Count;

        var enabledFolders = await ResolveEnabledMusicFoldersAsync(cancellationToken);
        if (selected.Contains(EnhancementWorkflowSelection.Sidecars, StringComparer.OrdinalIgnoreCase)
            && !pending.CompletedFeatures.Contains(EnhancementWorkflowSelection.Sidecars, StringComparer.OrdinalIgnoreCase))
        {
            AppendLog(job, $"enhancement batch {batch.BatchNumber}/{batch.BatchCount}: running Sidecars for {currentFiles.Count} file(s).");
            await RunEnhancementWorkflowAsync(
                job,
                AutoTagLiterals.EnhancementFeatureSidecars,
                token => RunConfiguredSidecarsAsync(
                    job,
                    job.RootPath ?? string.Empty,
                    root,
                    enhancementRoot,
                    enabledFolders,
                    configPath,
                    token,
                    currentFiles),
                cancellationToken);
            pending.CompletedFeatures.Add(EnhancementWorkflowSelection.Sidecars);
            job.EnhancementSidecarredCount += currentFiles.Count;
            SaveJob(job);
        }

        if (string.Equals(job.FolderUniformityRunMode, EnhancementWorkflowSelection.FolderUniformityModeBatchScoped, StringComparison.OrdinalIgnoreCase)
            && !pending.CompletedFeatures.Contains(EnhancementWorkflowSelection.FolderUniformity, StringComparer.OrdinalIgnoreCase))
        {
            AppendLog(job, $"enhancement batch {batch.BatchNumber}/{batch.BatchCount}: running Folder Uniformity for {currentFiles.Count} file(s).");
            var context = BuildEnhancementBatchContext(pending.OriginalPaths, currentFiles, enabledFolders);
            context = await RunFolderUniformityForBatchAsync(
                job,
                configPath,
                context,
                requireSuccessfulEnhancement: false,
                batch.BatchNumber,
                batch.BatchCount,
                cancellationToken);
            pending.CurrentPaths = context.CurrentFiles.ToList();
            pending.CompletedFeatures.Add(EnhancementWorkflowSelection.FolderUniformity);
            job.EnhancementTidiedCount += context.CurrentFiles.Count;
            SaveJob(job);
        }

        // Only a fully completed coordinated batch announces its own findings. The signatures
        // were persisted into this pending batch as files were processed, so they survive a
        // restart without reprocessing; the stable job/batch identity keeps the durable outbox
        // from sending the same summary twice on a replayed callback.
        var findings = pending.FindingSignatures
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(signature => signature, StringComparer.Ordinal)
            .ToArray();
        if (findings.Length > 0)
        {
            // Keep the findings on disk until notification creation is durably recorded.
            SaveJob(job);
            await _notifications.RaiseGenreBatchAsync(
                job.Id, batch.BatchNumber, batch.BatchCount, findings, cancellationToken).ConfigureAwait(false);
        }

        job.EnhancementBatchState.NextBatchIndex = Math.Max(job.EnhancementBatchState.NextBatchIndex, batch.BatchNumber);
        job.EnhancementBatchState.Pending = null;
        SaveJob(job);
    }

    private async Task ReplayPendingEnhancementBatchAsync(AutoTagJob job, string configPath, CancellationToken cancellationToken)
    {
        var pending = job.EnhancementBatchState.Pending;
        if (pending == null || !pending.FileProcessingComplete)
        {
            // Findings may already be durable while files are still unprocessed. Leave the
            // pending state untouched and let the runner resume from its file checkpoint;
            // only the coordinated completion path may announce or advance this batch.
            return;
        }

        AppendLog(job, $"resume: replaying completed enhancement batch {pending.BatchNumber}/{pending.BatchCount}.");
        await RunCoordinatedEnhancementBatchAsync(
            job,
            configPath,
            new AutoTagCompletedBatch(pending.BatchNumber, pending.BatchCount, pending.OriginalPaths),
            cancellationToken);
    }

    private async Task RunWorkflowOnlyEnhancementBatchesAsync(AutoTagJob job, string configPath, CancellationToken cancellationToken)
    {
        var root = LoadConfigRoot(configPath);
        if (root == null)
        {
            return;
        }

        var manifest = LoadEnhancementRunManifest(job);
        var files = (manifest?.CurrentPaths ?? EnumerateEnhancementRootAudioFiles(job.RootPath, root))
            .Where(File.Exists)
            .OrderBy(path => Path.GetDirectoryName(path), StringComparer.OrdinalIgnoreCase)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var ranges = EnhancementBatchPlanner.BuildRanges(files, files.Count, EnhancementBatchSize);
        job.EnhancementBatchState.BatchCount = ranges.Count;
        SaveJob(job);
        for (var index = job.EnhancementBatchState.NextBatchIndex; index < ranges.Count; index++)
        {
            var (start, end) = ranges[index];
            await RunCoordinatedEnhancementBatchAsync(
                job,
                configPath,
                new AutoTagCompletedBatch(index + 1, ranges.Count, files.GetRange(start, end - start)),
                cancellationToken);
        }
    }

    private static IReadOnlyList<string> ResolveSelectedEnhancementFeatures(
        AutoTagJob job,
        JsonObject configRoot,
        JsonObject enhancementRoot)
    {
        // A checks run carries the profile's configuration rather than a feature list: its
        // stored selection is the checks run marker, so the sections come from the profile.
        if (job.SelectedEnhancementFeatures.Count > 0 && !IsQualityChecksOnlyRun(job))
        {
            return EnhancementWorkflowSelection.OrderSelectedFeatures(job.SelectedEnhancementFeatures);
        }

        var selected = new List<string>();
        if (EnhancementWorkflowSelection.IsGapFillRunnable(configRoot)) selected.Add(EnhancementWorkflowSelection.GapFill);
        if (EnhancementWorkflowSelection.IsSidecarsRunnable(enhancementRoot)) selected.Add(EnhancementWorkflowSelection.Sidecars);
        if (EnhancementWorkflowSelection.IsFolderUniformityRunnable(enhancementRoot)) selected.Add(EnhancementWorkflowSelection.FolderUniformity);
        return EnhancementWorkflowSelection.OrderSelectedFeatures(selected);
    }

    private void PersistResolvedEnhancementSelection(AutoTagJob job, IReadOnlyList<string> selected)
    {
        if (job.SelectedEnhancementFeatures.Count == 0)
        {
            job.SelectedEnhancementFeatures = selected.ToList();
        }
        job.FolderUniformityRunMode ??= EnhancementWorkflowSelection.ResolveFolderUniformityRunMode(selected);
        SaveJob(job);
    }

    /// <summary>
    ///     Runs the enabled sidecar categories against staged audio, before it moves into the library.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The staged files are the ones the tagging chain just finished with, at their already-materialized
    ///         template paths. Running here means the lyrics and cover are written beside the audio and travel
    ///         with it, and it means the provider ids and final tags the chain wrote are the identity the
    ///         lookup uses.
    ///     </para>
    ///     <para>
    ///         Deliberately no library ingestion. The previous arrangement moved first and ingested the moved
    ///         paths in order to obtain track ids, which meant staging a file into the library purely to ask a
    ///         question about it. A staged file has no library identity and does not need one.
    ///     </para>
    ///     <para>
    ///         A category with nothing enabled does no work at all - no plan, no network call, no outcome -
    ///         which is the same rule the enhancement-run path follows and what keeps a lyrics-only profile
    ///         from touching artwork.
    ///     </para>
    /// </remarks>
    private async Task RunExternalFileStagedSidecarsAsync(
        AutoTagJob job,
        string rootPath,
        string configPath,
        IReadOnlyDictionary<string, FileTagOutcome> fileOutcomes,
        CancellationToken cancellationToken)
    {
        var root = LoadConfigRoot(configPath);
        if (root is null)
        {
            return;
        }

        var enhancementRoot = root[AutoTagLiterals.EnhancementStage] as JsonObject ?? new JsonObject();

        // Nothing enabled means nothing to do. Checked before any path is enumerated so a disabled profile
        // costs no filesystem work either.
        var stagedSidecarEnabled = enhancementRoot["sidecars"] is JsonObject sidecarNode
            && ReadBool(sidecarNode, EnabledField) == true;
        var runLyrics = EnhancementWorkflowSelection.HasSidecarLyricsActions(enhancementRoot);
        var runCovers = EnhancementWorkflowSelection.HasExplicitCoverActions(enhancementRoot);
        if (!stagedSidecarEnabled || (!runLyrics && !runCovers))
        {
            AppendLog(job, $"{DescribeExternalFileEnrichment(job.RunIntent)}: no sidecar actions are enabled.");
            return;
        }

        var stagedFiles = fileOutcomes
            .Where(entry => entry.Value is { Tagged: true } || entry.Value is { CompletedWithoutChanges: true })
            .Select(entry => NormalizePathForJob(entry.Key))
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (stagedFiles.Count == 0)
        {
            AppendLog(job, $"{DescribeExternalFileEnrichment(job.RunIntent)}: no enriched staged file remained for sidecars.");
            return;
        }

        var enabledFolders = await ResolveEnabledMusicFoldersAsync(cancellationToken);
        AppendLog(
            job,
            $"{DescribeExternalFileEnrichment(job.RunIntent)}: running sidecars on {stagedFiles.Count} staged file(s) before the move "
            + $"(lyrics={runLyrics}, covers={runCovers}).");

        await RunEnhancementWorkflowAsync(
            job,
            AutoTagLiterals.EnhancementFeatureSidecars,
            token => RunConfiguredSidecarsAsync(
                job,
                rootPath,
                root,
                enhancementRoot,
                enabledFolders,
                configPath,
                token,
                stagedFiles,
                // Not forced: the gate above has already established which categories are enabled, and
                // forcing lyrics here would run a lookup the profile never asked for. Forcing also silently
                // suppressed the artwork pass, so an artwork-enabled profile resolved no cover at all.
                forceProfileLyrics: false,
                resolveFileIdentityFromTags: true),
            cancellationToken);

        SaveJob(job);
    }

    /// <summary>
    /// Manual enrichment sidecars run on the files at their moved destination paths.
    /// The destination library folder is the containment root for the cover pass, and
    /// the library has already ingested the moved paths, so the lyrics lookup resolves
    /// each file's track identity the same way the enhancement-run batch flow does.
    /// </summary>
    private async Task RunManualEnrichmentBatchSidecarsAsync(
        AutoTagJob job,
        string configPath,
        JsonObject root,
        JsonObject enhancementRoot,
        IReadOnlyList<FolderDto> enabledFolders,
        AutoTagMoveSummary autoMoveSummary,
        IReadOnlyList<string> movedFiles,
        CancellationToken cancellationToken)
    {
        var currentFiles = movedFiles
            .Select(NormalizePathForJob)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (currentFiles.Count == 0)
        {
            AppendLog(job, "manual enrichment sidecars skipped: no existing audio files remained after the move.");
            return;
        }

        var destinationRoot = autoMoveSummary.DestinationRoots.FirstOrDefault(rootPath => !string.IsNullOrWhiteSpace(rootPath))
            ?? job.RootPath
            ?? string.Empty;

        AppendLog(job, $"manual enrichment: running opted-in sidecars for {currentFiles.Count} moved file(s).");
        await RunEnhancementWorkflowAsync(
            job,
            AutoTagLiterals.EnhancementFeatureSidecars,
            token => RunConfiguredSidecarsAsync(
                job,
                destinationRoot,
                root,
                enhancementRoot,
                enabledFolders,
                configPath,
                token,
                currentFiles,
                forceProfileLyrics: true),
            cancellationToken);

        SaveJob(job);
    }

    private async Task<EnhancementWorkflowOutcome> RunConfiguredSidecarsAsync(
        AutoTagJob job,
        string rootPath,
        JsonObject configRoot,
        JsonObject enhancementRoot,
        IReadOnlyList<FolderDto> enabledFolders,
        string configPath,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? batchFiles = null,
        bool forceProfileLyrics = false,
        bool resolveFileIdentityFromTags = false)
    {
        var sidecarEnabled = enhancementRoot["sidecars"] is JsonObject sidecars
            && ReadBool(sidecars, EnabledField) == true;
        var runLyrics = forceProfileLyrics
            || (sidecarEnabled && EnhancementWorkflowSelection.HasSidecarLyricsActions(enhancementRoot));

        // Forcing the profile's lyrics must not switch the album artwork off. These flags answer two
        // independent questions - "should lyrics run" and "should artwork run" - and coupling them meant an
        // artwork-enabled profile did no cover work at all on a forced-lyrics run, which is every external-file
        // operation. The reader asked for artwork and got a silent pass over it.
        var runCovers = sidecarEnabled
            && EnhancementWorkflowSelection.HasExplicitCoverActions(enhancementRoot);
        if (!runLyrics && !runCovers)
        {
            return EnhancementWorkflowOutcome.Skipped("no sidecar actions are enabled.");
        }

        if (batchFiles is not null && batchFiles.Count == 0)
        {
            return EnhancementWorkflowOutcome.Skipped("no existing audio files remained for sidecars.");
        }

        // Sidecars run as a single per-file pass, the way downloads are processed: every
        // file is visited in album order, its lyrics are handled, and the album's artwork
        // is fetched once by the first file of that album. The message each file shows
        // names exactly what that file is about to fetch, so a lyrics-only run never
        // claims artwork work and an artwork-only run never claims lyrics work.
        // Settings come from both places and the split is deliberate: the enhancement tab's
        // sidecars and coverMaintenance sections decide *which* actions run, while the assigned
        // profile supplies *how* they run (artwork sidecar / embedded cover, cover template,
        // animated-artwork file names and formats, local artwork format, and the technical
        // lyrics block). Neither source overrides the other; they answer different questions.
        var lyricsOptions = forceProfileLyrics
            ? new SidecarLyricsOptions(QueueLyricsRefresh: true, RemoveLineSyncedTtml: false, RewriteLineSyncedTtml: false)
            : BuildSidecarLyricsOptions(enhancementRoot);
        var orderedFiles = resolveFileIdentityFromTags
            ? ResolveStagedSidecarFiles(batchFiles)
            : await ResolveSidecarRunFilesAsync(
                job,
                configRoot,
                enabledFolders,
                batchFiles,
                cancellationToken);
        if (orderedFiles.Count == 0)
        {
            return EnhancementWorkflowOutcome.Skipped("no existing audio files were found for sidecars.");
        }

        AppendLog(
            job,
            batchFiles is not null
                ? $"enhancement batch: sidecars for {orderedFiles.Count} file(s) (lyrics={runLyrics}, covers={runCovers})."
                : $"enhancement workflow: sidecars starting (lyrics={runLyrics}, covers={runCovers}).");

        var trackIdsByPath = await _libraryRepository.GetTrackIdsByFilePathsAsync(
            orderedFiles,
            cancellationToken);
        if (runLyrics)
        {
            var indexedCount = orderedFiles.Count(path => trackIdsByPath.ContainsKey(path));
            var unindexed = orderedFiles.Count - indexedCount;
            if (unindexed > 0)
            {
                AppendLog(job, $"enhancement batch: sidecars lyrics skipped {unindexed} file(s) with no library track id.");
            }

            if (indexedCount > 0)
            {
                AppendLog(job, $"enhancement batch: sidecars lyrics lookup starting ({indexedCount} track(s)).");
            }
        }

        var orderedRun = OrderSidecarRunFilesByAlbum(orderedFiles);
        var sidecarRunPlan = new SidecarFetchPlan(runCovers, runLyrics);

        // Held across the loop so the profile's technical block is applied once.
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings? stagedSettings = null;
        var outcomes = new List<EnhancementWorkflowOutcome>();
        var counters = new SidecarFetchCounters();
        foreach (var filePath in orderedRun)
        {
            cancellationToken.ThrowIfCancellationRequested();
            counters.Processed++;

            var trackId = trackIdsByPath.TryGetValue(filePath, out var resolvedTrackId) ? resolvedTrackId : 0;
            var fetchScope = sidecarRunPlan.Resolve(filePath, trackId, resolveFileIdentityFromTags);
            var ownsAlbumArtwork = fetchScope.OwnsAlbumArtwork;
            var handlesLyrics = fetchScope.HandlesLyrics;

            // Detection first, cheaply and without any network work: judge the file on what
            // it actually still needs, so a fully-populated file is skipped immediately
            // instead of paying a budget sized for files that still need work.
            var coverPlan = ownsAlbumArtwork
                ? await PlanConfiguredCoverMaintenanceAsync(
                    filePath,
                    rootPath,
                    configRoot,
                    enhancementRoot,
                    enabledFolders,
                    cancellationToken)
                : null;
            var lyricsRefreshOptions = handlesLyrics ? BuildLyricsRefreshOptions(lyricsOptions) : null;

            // A staged file has no library row to plan against, so it is planned from the file itself. The
            // computation is the same one - what is on disk against what the profile asks for - which is why
            // the existing public planner takes a path. Resolved once per pass, not per file: the settings
            // loader takes a lock and reads from disk, and doing that for every track in an album would
            // serialise the whole batch behind it.
            var stagedProfileSettings = resolveFileIdentityFromTags
                ? stagedSettings ??= BuildStagedSidecarSettings(configRoot)
                : null;
            var lyricsPlan = handlesLyrics
                ? resolveFileIdentityFromTags && stagedProfileSettings is not null
                    ? _lyricsRefreshQueueService.PlanStagedFileRefresh(filePath, stagedProfileSettings, lyricsRefreshOptions!)
                    : await _lyricsRefreshQueueService.PlanTrackRefreshAsync(
                        trackId,
                        lyricsRefreshOptions!,
                        cancellationToken)
                : null;

            var needs = ResolveSidecarFileNeeds(ownsAlbumArtwork, coverPlan, handlesLyrics, lyricsPlan);
            var card = await ResolveSidecarCardStateAsync(filePath, trackId, cancellationToken);
            if (needs.IsAlreadyComplete)
            {
                counters.SkippedAlreadyComplete++;
                RecordSidecarFetchSkipped(job, card, counters.Processed, orderedRun.Count);
                continue;
            }

            RecordSidecarRemainingWork(
                job,
                card,
                needs.NeedsStillArtwork,
                needs.NeedsAnimatedArtwork,
                needs.LyricsWork,
                counters.Processed,
                orderedRun.Count);

            if (needs.RequiresArtworkStep)
            {
                // The network wait is bounded; the disk write (animated-artwork conversion and
                // embedding) switches to its own much larger budget, so a write in progress is
                // never aborted by the fetch timeout.
                using var artworkBudget = new SidecarFetchBudget(
                    SidecarArtworkNetworkTimeout,
                    SidecarArtworkWriteTimeout,
                    cancellationToken);
                var artworkStep = await RunSidecarFetchStepAsync(
                    token => RunConfiguredCoverMaintenanceAsync(
                        job,
                        rootPath,
                        configRoot,
                        enhancementRoot,
                        enabledFolders,
                        configPath,
                        token,
                        [filePath],
                        suppressFetchActivity: true,
                        onWritePhaseStarted: artworkBudget.BeginWrite),
                    artworkBudget,
                    cancellationToken);
                if (!artworkStep.Succeeded)
                {
                    counters.Unverified++;
                    RecordSidecarFetchFailure(job, card, artworkStep.FailureMessage, counters.Processed, orderedRun.Count);
                    continue;
                }

                outcomes.Add(artworkStep.Result);
                if (needs.NeedsStillArtwork || needs.NeedsAnimatedArtwork)
                {
                    counters.ArtworkFetched++;
                }
                else
                {
                    // Local-only artwork work (renaming or removing existing animated artwork).
                    counters.ArtworkLocalOnly++;
                }

                card = card.RefreshDiskBadges();
                if (needs.RequiresLyricsStep)
                {
                    RecordSidecarRemainingWork(
                        job,
                        card,
                        false,
                        false,
                        needs.LyricsWork,
                        counters.Processed,
                        orderedRun.Count);
                }
                else
                {
                    RecordSidecarFetchSettled(job, card, artworkStep.Result, counters.Processed, orderedRun.Count);
                }
            }

            if (needs.RequiresLyricsStep)
            {
                LyricsRefreshTrackResult? lyricsResult = null;
                using var lyricsBudget = new SidecarFetchBudget(
                    SidecarLyricsVerificationTimeout,
                    SidecarLyricsWriteTimeout,
                    cancellationToken);
                var lyricsStep = await RunSidecarFetchStepAsync(
                    async token =>
                    {
                        // A staged file is written to beside itself rather than through the library-batch
                        // path, which needs a library track id. Same resolution, same save rules, same
                        // outcome wording - only where the identity came from differs.
                        if (resolveFileIdentityFromTags && stagedProfileSettings is not null && lyricsRefreshOptions is not null)
                        {
                            lyricsResult = await _lyricsRefreshQueueService.RefreshStagedFileNowAsync(
                                filePath,
                                stagedProfileSettings,
                                lyricsRefreshOptions,
                                token,
                                lyricsBudget.BeginWrite);
                            return true;
                        }

                        await RunLyricsRefreshForBatchAsync(
                            job,
                            [trackId],
                            lyricsOptions,
                            token,
                            suppressFetchActivity: true,
                            onWritePhaseStarted: lyricsBudget.BeginWrite,
                            onTrackResult: result => lyricsResult = result,
                            onLookupProgress: (progress, _) =>
                            {
                                var provider = string.IsNullOrWhiteSpace(progress.Provider)
                                    ? "lyrics providers"
                                    : progress.Provider;
                                var remaining = progress.RemainingOutputs.Count == 0
                                    ? "finalizing lyrics"
                                    : $"seeking {string.Join(", ", progress.RemainingOutputs)}";
                                RecordSidecarFetchStatus(
                                    job,
                                    card,
                                    $"Lyrics: {provider} — {remaining}",
                                    counters.Processed,
                                    orderedRun.Count,
                                    !string.Equals(progress.Phase, "completed", StringComparison.OrdinalIgnoreCase));
                                return ValueTask.CompletedTask;
                            });
                        return true;
                    },
                    lyricsBudget,
                    cancellationToken);

                var verdict = ClassifyLyricsOutcome(
                    lyricsStep.Succeeded ? lyricsResult : null,
                    lyricsStep.TimedOut);
                switch (verdict)
                {
                    case SidecarLyricsOutcome.Found:
                        counters.LyricsFound++;
                        RecordSidecarFetchSettled(
                            job,
                            card,
                            new EnhancementWorkflowOutcome(
                                AutoTagLiterals.OkStatus,
                                lyricsResult?.Message ?? "Lyrics updated."),
                            counters.Processed,
                            orderedRun.Count,
                            lyricsResult);
                        break;
                    case SidecarLyricsOutcome.Absent:
                        counters.LyricsAbsent++;
                        await RecordSidecarNoLyricsAsync(
                            job,
                            card,
                            counters.Processed,
                            orderedRun.Count,
                            cancellationToken);
                        break;
                    case SidecarLyricsOutcome.Unverified:
                        counters.Unverified++;
                        RecordSidecarLyricsUnverified(
                            job,
                            card,
                            lyricsStep.FailureMessage ?? lyricsResult?.Message ?? "the lyrics check did not finish",
                            counters.Processed,
                            orderedRun.Count);
                        break;
                    default:
                        counters.LyricsAlreadyPresent++;
                        RecordSidecarFetchSettled(
                            job,
                            card,
                            EnhancementWorkflowOutcome.Skipped(lyricsResult?.Message ?? "Existing lyrics kept."),
                            counters.Processed,
                            orderedRun.Count,
                            lyricsResult);
                        break;
                }
            }
        }

        var failed = outcomes.FirstOrDefault(outcome =>
            string.Equals(outcome.Status, AutoTagLiterals.FailedStatus, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(failed.Status))
        {
            return failed;
        }

        var completionMessage = DescribeSidecarCompletion(counters);
        AppendLog(job, $"enhancement workflow: {completionMessage}");
        RecordSidecarFetchCompletion(job, completionMessage, counters.Processed, orderedRun.Count);
        return EnhancementWorkflowOutcome.Completed(
            batchFiles is not null
                ? $"{completionMessage} (batch of {batchFiles.Count})"
                : completionMessage);
    }

    // Timeout budgets, chosen per file from what cheap detection says is actually missing.
    //
    // Network wait: bounded, so a hung provider cannot freeze the strictly per-file pass.
    // Artwork write: the animated-artwork conversion and the embedded/sidecar writes get a
    //   much larger budget because that is legitimate disk work - a write in progress must
    //   never be aborted by the fetch timeout. (The ffmpeg conversion also keeps its own
    //   internal five-minute bound inside AppleQueueHelpers.)
    // Lyrics verification: bounded, because a lyrics check that never completes must be
    //   reported as unverified rather than mistaken for "no lyrics".
    private static readonly TimeSpan SidecarArtworkNetworkTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan SidecarArtworkWriteTimeout = TimeSpan.FromMinutes(12);
    private static readonly TimeSpan SidecarLyricsVerificationTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan SidecarLyricsWriteTimeout = TimeSpan.FromMinutes(12);
    internal static readonly TimeSpan SidecarNoLyricsPause = TimeSpan.FromMilliseconds(700);

    /// <summary>
    /// A two-phase deadline for one sidecar fetch/write step: the network wait is bounded by
    /// <see cref="NetworkTimeout"/>, and once the service reports that the local write has
    /// begun (<see cref="BeginWrite"/>) the deadline is re-armed with the much larger
    /// <see cref="WriteTimeout"/>. A write that is legitimately in progress is therefore
    /// never aborted by the fetch timeout.
    /// </summary>
    internal sealed class SidecarFetchBudget : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private int _writePhaseStarted;

        public SidecarFetchBudget(TimeSpan networkTimeout, TimeSpan writeTimeout, CancellationToken cancellationToken)
        {
            NetworkTimeout = networkTimeout;
            WriteTimeout = writeTimeout;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _cts.CancelAfter(networkTimeout);
        }

        public TimeSpan NetworkTimeout { get; }

        public TimeSpan WriteTimeout { get; }

        public CancellationToken Token => _cts.Token;

        public bool WritePhaseStarted => Volatile.Read(ref _writePhaseStarted) == 1;

        /// <summary>
        /// Write-phase hook handed to the fetch/write service. Called when the network wait is
        /// over and only local writes remain; it extends the deadline from now rather than
        /// letting the network budget abort the write.
        /// </summary>
        public ValueTask BeginWrite(CancellationToken cancellationToken)
        {
            Interlocked.Exchange(ref _writePhaseStarted, 1);
            if (!_cts.IsCancellationRequested)
            {
                _cts.CancelAfter(WriteTimeout);
            }

            return ValueTask.CompletedTask;
        }

        public void Dispose() => _cts.Dispose();
    }

    internal readonly record struct SidecarFetchStepResult<T>(
        bool Succeeded,
        bool TimedOut,
        string? FailureMessage,
        T Result)
    {
        public static SidecarFetchStepResult<T> Completed(T result) => new(true, false, null, result);

        public static SidecarFetchStepResult<T> Failed(string message) => new(false, false, message, default!);

        public static SidecarFetchStepResult<T> Expired(SidecarFetchBudget budget, bool duringWrite)
            => new(
                false,
                true,
                duringWrite
                    ? $"the local write did not finish within {budget.WriteTimeout.TotalSeconds:0}s"
                    : $"the fetch did not finish within {budget.NetworkTimeout.TotalSeconds:0}s",
                default!);
    }

    internal static async Task<SidecarFetchStepResult<T>> RunSidecarFetchStepAsync<T>(
        Func<CancellationToken, Task<T>> step,
        SidecarFetchBudget budget,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await step(budget.Token).WaitAsync(budget.Token);
            return SidecarFetchStepResult<T>.Completed(result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A real pause/stop must still propagate; only the budget expiry is swallowed.
            throw;
        }
        catch (OperationCanceledException)
        {
            return SidecarFetchStepResult<T>.Expired(budget, budget.WritePhaseStarted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A provider failure on one file must not abort the whole pass: it is recorded as
            // that file's failure (metadata untouched) and the run continues to the next file.
            return SidecarFetchStepResult<T>.Failed($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// What one file actually still needs, decided by cheap local detection before any fetch.
    /// A file with no fetch work and no local-only work is complete and is skipped at once.
    /// </summary>
    internal readonly record struct SidecarFileNeeds(
        bool NeedsStillArtwork,
        bool NeedsAnimatedArtwork,
        bool NeedsLyrics,
        bool HasLocalOnlyWork,
        bool HasLocalOnlyLyricsWork = false,
        LyricsSidecarWorkKinds LyricsWork = LyricsSidecarWorkKinds.None)
    {
        public bool RequiresFetch => NeedsStillArtwork || NeedsAnimatedArtwork || NeedsLyrics;

        public bool RequiresArtworkStep => NeedsStillArtwork || NeedsAnimatedArtwork || HasLocalOnlyWork;

        public bool RequiresLyricsStep => NeedsLyrics || HasLocalOnlyLyricsWork;

        public bool IsAlreadyComplete => !RequiresFetch && !HasLocalOnlyWork && !HasLocalOnlyLyricsWork;
    }

    internal static SidecarFileNeeds ResolveSidecarFileNeeds(
        bool ownsAlbumArtwork,
        CoverAlbumMaintenancePlan? coverPlan,
        bool handlesLyrics,
        LyricsRefreshPlan? lyricsPlan)
        => new(
            NeedsStillArtwork: ownsAlbumArtwork && coverPlan?.FetchStillArtwork == true,
            NeedsAnimatedArtwork: ownsAlbumArtwork && coverPlan?.FetchAnimatedArtwork == true,
            NeedsLyrics: handlesLyrics && lyricsPlan?.NeedsNetwork == true,
            HasLocalOnlyWork: ownsAlbumArtwork && coverPlan?.HasLocalOnlyWork == true,
            HasLocalOnlyLyricsWork: handlesLyrics && lyricsPlan?.NeedsLocalOnly == true,
            LyricsWork: handlesLyrics ? lyricsPlan?.Work ?? LyricsSidecarWorkKinds.None : LyricsSidecarWorkKinds.None);

    /// <summary>
    /// Lyrics verdicts stay separate: only a real negative from the configured sources is
    /// <see cref="Absent"/>. A timeout - or an error with no file - is
    /// <see cref="Unverified"/>: elapsed time is never treated as "no lyrics".
    /// </summary>
    internal enum SidecarLyricsOutcome
    {
        LyricsAlreadyPresent,
        Found,
        Absent,
        Unverified
    }

    internal static SidecarLyricsOutcome ClassifyLyricsOutcome(
        LyricsRefreshTrackResult? result,
        bool timedOut)
    {
        if (timedOut || result is null || result.LookupFailed)
        {
            return SidecarLyricsOutcome.Unverified;
        }

        if (result.Success)
        {
            return SidecarLyricsOutcome.Found;
        }

        if (result.LyricsConfirmedAbsent)
        {
            return SidecarLyricsOutcome.Absent;
        }

        // A non-success result with no file is an error path; anything else means existing
        // lyrics were kept or there was no cleanup to do.
        return string.IsNullOrWhiteSpace(result.FilePath)
            ? SidecarLyricsOutcome.Unverified
            : SidecarLyricsOutcome.LyricsAlreadyPresent;
    }

    /// <summary>
    /// How a lyrics verdict is recorded. Only a real negative confirms absence; an unverified
    /// file is flagged for review and is deliberately never recorded as ok/completed.
    /// </summary>
    internal readonly record struct SidecarLyricsVerdict(
        SidecarLyricsOutcome Outcome,
        string Status,
        bool ConfirmsAbsence,
        bool MarksFileUnverified);

    internal static SidecarLyricsVerdict ResolveSidecarLyricsVerdict(SidecarLyricsOutcome outcome)
        => outcome switch
        {
            SidecarLyricsOutcome.Found => new(outcome, AutoTagLiterals.OkStatus, false, false),
            SidecarLyricsOutcome.Absent => new(outcome, AutoTagLiterals.SkippedStatus, true, false),
            SidecarLyricsOutcome.Unverified => new(outcome, AutoTagLiterals.ReviewStatus, false, true),
            _ => new(outcome, AutoTagLiterals.SkippedStatus, false, false)
        };

    /// <summary>
    /// Per-file and per-verdict counters for the pass. Skipped/already-complete, lyrics found,
    /// lyrics confirmed absent and unverified are reported separately and never collapsed.
    /// </summary>
    internal sealed class SidecarFetchCounters
    {
        public int Processed { get; set; }

        public int SkippedAlreadyComplete { get; set; }

        public int ArtworkFetched { get; set; }

        public int ArtworkLocalOnly { get; set; }

        public int LyricsFound { get; set; }

        public int LyricsAlreadyPresent { get; set; }

        public int LyricsAbsent { get; set; }

        public int Unverified { get; set; }
    }

    /// <summary>
    /// Visible sidecar activity names only the remaining work. File index and filename stay
    /// off this line: the card already shows title and artist.
    /// </summary>
    internal static string DescribeSidecarFetchProgress(string? fetchMessage)
        => string.IsNullOrWhiteSpace(fetchMessage) ? "No sidecar fetch needed" : fetchMessage;

    private static List<string> MergeSidecarBadges(IEnumerable<string>? first, IEnumerable<string>? second)
        => (first ?? Array.Empty<string>())
            .Concat(second ?? Array.Empty<string>())
            .Where(badge => !string.IsNullOrWhiteSpace(badge))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static IReadOnlyList<string> ResolveSidecarArtworkBadges(string filePath)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return Array.Empty<string>();
        }

        return Directory.EnumerateFiles(directory)
            .Any(path => AnimatedArtworkNaming.IsAlbumAnimatedArtworkSidecar(path))
            ? new[] { "animated-artwork" }
            : Array.Empty<string>();
    }

    private static (string? Title, string? Artist) TryReadSidecarAudioIdentity(string filePath)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            var title = file.Tag.Title;
            var artist = file.Tag.Performers.FirstOrDefault() ?? file.Tag.AlbumArtists.FirstOrDefault();
            return (
                string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
                string.IsNullOrWhiteSpace(artist) ? null : artist.Trim());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, null);
        }
    }

    private async Task<SidecarCardState> ResolveSidecarCardStateAsync(
        string filePath,
        long trackId,
        CancellationToken cancellationToken)
    {
        string? title = null;
        string? artist = null;
        string? coverPath = null;
        if (trackId > 0)
        {
            try
            {
                var identity = await _libraryRepository.GetLocalTrackIdentityAsync(trackId, cancellationToken);
                title = string.IsNullOrWhiteSpace(identity?.Title) ? null : identity.Title.Trim();
                artist = string.IsNullOrWhiteSpace(identity?.Artist) ? null : identity.Artist.Trim();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Identity metadata is optional enrichment; a failed lookup leaves title/artist
                // null so the caller falls back to whatever the file's own tags already carry.
            }
        }

        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
        {
            var tagged = TryReadSidecarAudioIdentity(filePath);
            title ??= tagged.Title;
            artist ??= tagged.Artist;
        }

        return new SidecarCardState(
            filePath,
            trackId,
            title,
            artist,
            coverPath,
            LyricsSidecarTimingBadges.FromAudioPath(filePath),
            ResolveSidecarArtworkBadges(filePath));
    }

    private readonly record struct SidecarCardState(
        string FilePath,
        long TrackId,
        string? Title,
        string? Artist,
        string? CoverPath,
        IReadOnlyList<string> LyricsBadges,
        IReadOnlyList<string> ArtworkBadges)
    {
        public SidecarCardState WithLyricsResult(LyricsRefreshTrackResult? lyrics)
        {
            if (lyrics is null)
            {
                return RefreshDiskBadges();
            }

            return new(
                FilePath,
                lyrics.TrackId > 0 ? lyrics.TrackId : TrackId,
                string.IsNullOrWhiteSpace(lyrics.Title) ? Title : lyrics.Title,
                string.IsNullOrWhiteSpace(lyrics.ArtistName) ? Artist : lyrics.ArtistName,
                string.IsNullOrWhiteSpace(lyrics.CoverPath) ? CoverPath : lyrics.CoverPath,
                MergeSidecarBadges(lyrics.TimingBadges, LyricsSidecarTimingBadges.FromAudioPath(FilePath)),
                ResolveSidecarArtworkBadges(FilePath));
        }

        public SidecarCardState RefreshDiskBadges()
            => this with
            {
                LyricsBadges = LyricsSidecarTimingBadges.FromAudioPath(FilePath),
                ArtworkBadges = ResolveSidecarArtworkBadges(FilePath)
            };
    }

    internal static string DescribeSidecarFetchFailure(
        string filePath,
        string? failureMessage,
        int processed,
        int total)
    {
        var reason = string.IsNullOrWhiteSpace(failureMessage) ? "did not finish" : failureMessage;
        return $"Sidecar fetch failed for {SidecarFileName(filePath)} (file {Math.Max(1, processed)}/{Math.Max(0, total)}): "
               + $"{reason}; existing artwork and lyrics were kept.";
    }

    /// <summary>
    /// The pass reports its distinctions separately: skipped/already-complete is not a failure,
    /// and lyrics confirmed absent is never collapsed with unverified/timed-out.
    /// </summary>
    internal static string DescribeSidecarCompletion(SidecarFetchCounters counters)
        => $"Sidecars finished: {counters.Processed} file(s) processed, "
           + $"{counters.SkippedAlreadyComplete} already complete (skipped), "
           + $"{counters.ArtworkFetched} artwork fetch(es), "
           + $"{counters.ArtworkLocalOnly} artwork local-only (skipped), "
           + $"{counters.LyricsFound} lyrics found, "
           + $"{counters.LyricsAlreadyPresent} lyrics already present, "
           + $"{counters.LyricsAbsent} lyrics confirmed absent, "
           + $"{counters.Unverified} unverified/timed-out.";

    internal static string DescribeSidecarSkip(string filePath, int processed, int total)
        => $"Sidecars already complete (file {Math.Max(1, processed)}/{Math.Max(0, total)}: {SidecarFileName(filePath)})";

    /// <summary>
    /// Deliberately distinct from the confirmed-absent wording: a check that did not finish is
    /// "could not be verified", never "no lyrics".
    /// </summary>
    internal static string DescribeSidecarLyricsUnverified(
        string filePath,
        string? reason,
        int processed,
        int total)
    {
        var detail = string.IsNullOrWhiteSpace(reason) ? "the lyrics check did not finish" : reason;
        return $"Lyrics could not be verified for {SidecarFileName(filePath)} "
               + $"(file {Math.Max(1, processed)}/{Math.Max(0, total)}): {detail}; existing lyrics were kept.";
    }

    private static string SidecarFileName(string filePath)
    {
        var name = Path.GetFileName(filePath);
        return string.IsNullOrWhiteSpace(name) ? filePath : name;
    }

    /// <summary>
    /// Per-file scope of the sidecar pass: the album's artwork is fetched once, by the first
    /// file of that album in the run, while every file handles its own lyrics. Kept as an
    /// explicit stateful plan so the message sequence can be pinned by a test instead of
    /// relying on the loop's local state.
    /// </summary>
    internal sealed class SidecarFetchPlan
    {
        private readonly HashSet<string> _artworkAlbums = new(StringComparer.OrdinalIgnoreCase);
        private readonly bool _runCovers;
        private readonly bool _runLyrics;

        public SidecarFetchPlan(bool runCovers, bool runLyrics)
        {
            _runCovers = runCovers;
            _runLyrics = runLyrics;
        }

        /// <summary>
        /// Assigns this file's sidecar work: album artwork is fetched by the first file to claim
        /// the album key, and a file fetches its own lyrics when its track id or tagged identity
        /// was resolvable. Ownership is per pass, so a rerun reclaims instead of inheriting.
        /// </summary>
        /// <param name="filePath">The file whose album may own the artwork.</param>
        /// <param name="trackId">
        ///     The library track, or 0 for a staged file. A staged file has no library row, and refusing
        ///     lyrics for it meant the entire staged pass silently did nothing for the one sidecar category
        ///     a reader is most likely to want.
        /// </param>
        /// <param name="identityResolvedFromTags">
        ///     Whether the file's identity came from its own tags rather than a library row. When it did, the
        ///     absence of a track id says nothing about whether lyrics can be resolved - the provider ids the
        ///     tagging chain wrote onto the file are what the lookup uses.
        /// </param>
        public SidecarFetchScope Resolve(string filePath, long trackId, bool identityResolvedFromTags = false)
        {
            var ownsAlbumArtwork = _runCovers && _artworkAlbums.Add(ResolveSidecarAlbumKey(filePath));
            var handlesLyrics = _runLyrics && (trackId > 0 || identityResolvedFromTags);
            return new SidecarFetchScope(ownsAlbumArtwork, handlesLyrics);
        }
    }

    internal readonly record struct SidecarFetchScope(bool OwnsAlbumArtwork, bool HandlesLyrics);

    private void RecordSidecarRemainingWork(
        AutoTagJob job,
        SidecarCardState card,
        bool albumArtwork,
        bool animatedArtwork,
        LyricsSidecarWorkKinds lyricsWork,
        int processed,
        int total)
    {
        var fetchMessage = DescribeSidecarFetchProgress(
            SidecarFetchActivity.DescribeEnhancement(albumArtwork, animatedArtwork, lyricsWork));
        RecordSidecarFetchStatus(job, card, fetchMessage, processed, total, true);
    }

    private async Task RecordSidecarNoLyricsAsync(
        AutoTagJob job,
        SidecarCardState card,
        int processed,
        int total,
        CancellationToken cancellationToken)
    {
        RecordSidecarFetchStatus(job, card, "No lyrics", processed, total, true);
        await Task.Delay(SidecarNoLyricsPause, cancellationToken);
        RecordSidecarFetchSettled(
            job,
            card.RefreshDiskBadges(),
            EnhancementWorkflowOutcome.Skipped("No lyrics"),
            processed,
            total);
    }

    private void RecordSidecarFetchStatus(
        AutoTagJob job,
        SidecarCardState card,
        string? fetchMessage,
        int processed,
        int total,
        bool isFetching)
    {
        if (fetchMessage == null)
        {
            return;
        }

        RecordEnhancementItemStatus(
            job,
            AutoTagLiterals.EnhancementFeatureSidecars,
            card.FilePath,
            AutoTagLiterals.TaggingStatus,
            fetchMessage,
            processed,
            total,
            1,
            1,
            processed,
            total,
            artworkBadges: card.ArtworkBadges,
            lyricsBadges: card.LyricsBadges,
            sourceTitle: card.Title,
            sourceArtist: card.Artist,
            coverPath: card.CoverPath,
            countOutcome: false,
            trackId: card.TrackId > 0 ? card.TrackId : null,
            activityState: isFetching ? "fetchingSidecars" : null);
    }

    private void RecordSidecarFetchSettled(
        AutoTagJob job,
        SidecarCardState card,
        EnhancementWorkflowOutcome outcome,
        int processed,
        int total,
        LyricsRefreshTrackResult? lyrics = null)
    {
        var settled = card.WithLyricsResult(lyrics);
        RecordEnhancementItemStatus(
            job,
            AutoTagLiterals.EnhancementFeatureSidecars,
            settled.FilePath,
            string.IsNullOrWhiteSpace(outcome.Status) ? AutoTagLiterals.SkippedStatus : outcome.Status,
            outcome.Message,
            processed,
            total,
            1,
            1,
            processed,
            total,
            lyrics,
            artworkBadges: settled.ArtworkBadges,
            lyricsBadges: settled.LyricsBadges,
            sourceTitle: settled.Title,
            sourceArtist: settled.Artist,
            coverPath: settled.CoverPath,
            countOutcome: false,
            trackId: settled.TrackId > 0 ? settled.TrackId : null);
    }

    private void RecordSidecarFetchFailure(
        AutoTagJob job,
        SidecarCardState card,
        string? failureMessage,
        int processed,
        int total)
    {
        var message = DescribeSidecarFetchFailure(card.FilePath, failureMessage, processed, total);
        AppendLog(job, $"enhancement workflow: {message}");
        RecordEnhancementItemStatus(
            job,
            AutoTagLiterals.EnhancementFeatureSidecars,
            card.FilePath,
            AutoTagLiterals.ErrorStatus,
            message,
            processed,
            total,
            1,
            1,
            processed,
            total,
            artworkBadges: card.ArtworkBadges,
            lyricsBadges: card.LyricsBadges,
            sourceTitle: card.Title,
            sourceArtist: card.Artist,
            coverPath: card.CoverPath,
            countOutcome: false,
            trackId: card.TrackId > 0 ? card.TrackId : null);
    }

    private void RecordSidecarFetchCompletion(AutoTagJob job, string message, int processed, int total)
    {
        // Run-level totals, not a sidecar card. Emitting this against RootPath previously
        // showed up as an empty "Unknown title" row when the next batch started.
        SetEnhancementPhase(
            job,
            AutoTagLiterals.EnhancementFeatureSidecars,
            processed,
            Math.Max(processed, total),
            job.CurrentBatch,
            job.BatchCount,
            job.BatchProcessed,
            job.BatchSize);
        PublishEnhancementPhaseHeartbeat(job, AutoTagLiterals.EnhancementFeatureSidecars, message);
    }

    /// <summary>
    /// A fully-populated file is reported as skipped, not as a failure, and never waits on a
    /// fetch budget.
    /// </summary>
    private void RecordSidecarFetchSkipped(
        AutoTagJob job,
        SidecarCardState card,
        int processed,
        int total)
    {
        RecordEnhancementItemStatus(
            job,
            AutoTagLiterals.EnhancementFeatureSidecars,
            card.FilePath,
            AutoTagLiterals.SkippedStatus,
            DescribeSidecarSkip(card.FilePath, processed, total),
            processed,
            total,
            1,
            1,
            processed,
            total,
            artworkBadges: card.ArtworkBadges,
            lyricsBadges: card.LyricsBadges,
            sourceTitle: card.Title,
            sourceArtist: card.Artist,
            coverPath: card.CoverPath,
            countOutcome: false,
            trackId: card.TrackId > 0 ? card.TrackId : null);
    }

    /// <summary>
    /// Records "could not be verified" for lyrics - deliberately never the confirmed-absent
    /// wording, and never an "ok"/"completed" outcome, so the file stays flagged for review.
    /// </summary>
    private void RecordSidecarLyricsUnverified(
        AutoTagJob job,
        SidecarCardState card,
        string? reason,
        int processed,
        int total)
    {
        // Logged explicitly so "could not be verified" is greppable in the run log and can
        // never be read as "no lyrics".
        var message = DescribeSidecarLyricsUnverified(card.FilePath, reason, processed, total);
        AppendLog(job, $"enhancement workflow: {message}");
        RecordEnhancementItemStatus(
            job,
            AutoTagLiterals.EnhancementFeatureSidecars,
            card.FilePath,
            ResolveSidecarLyricsVerdict(SidecarLyricsOutcome.Unverified).Status,
            message,
            processed,
            total,
            1,
            1,
            processed,
            total,
            artworkBadges: card.ArtworkBadges,
            lyricsBadges: card.LyricsBadges,
            sourceTitle: card.Title,
            sourceArtist: card.Artist,
            coverPath: card.CoverPath,
            countOutcome: false,
            trackId: card.TrackId > 0 ? card.TrackId : null);
    }

    private static string ResolveSidecarAlbumKey(string filePath)
        => Path.GetDirectoryName(NormalizePathForJob(filePath)) ?? string.Empty;

    private static List<string> OrderSidecarRunFilesByAlbum(IReadOnlyList<string> files)
        => files
            .OrderBy(ResolveSidecarAlbumKey, StringComparer.OrdinalIgnoreCase)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    ///     The staged files a sidecar pass runs against, with no library ingestion.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Staged audio has no library track id, and manufacturing one means ingesting the file into the
    ///         library in order to ask a question about it. That leaves library rows behind for files that are
    ///         still mid-enrichment, and it makes the answer depend on an ingest that may not have completed.
    ///     </para>
    ///     <para>
    ///         Identity instead comes from the file itself: the provider ids and final tags the tagging chain
    ///         wrote are on disk at this point, which is exactly the information the lookup needs.
    ///     </para>
    /// </remarks>
    /// <summary>
    ///     The settings a staged file's sidecar work runs under, from the job's injected profile block.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A staged file belongs to no library folder yet, so the library path cannot resolve a profile for
    ///         it by folder id. The runtime config already carries that profile's technical block - it was
    ///         injected when the job started - so it is applied here directly, through the same applier the
    ///         library path uses.
    ///     </para>
    ///     <para>
    ///         That is what makes the formats, naming and technical lyrics settings the same ones the file
    ///         will keep once it is a library track, rather than whatever the global defaults happen to be at
    ///         the moment the lookup runs.
    ///     </para>
    /// </remarks>
    private DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings? BuildStagedSidecarSettings(JsonObject configRoot)
    {
        if (configRoot["technical"] is not JsonObject technicalNode)
        {
            return null;
        }

        var technical = technicalNode.Deserialize<DeezSpoTag.Core.Models.Settings.TechnicalTagSettings>(_jsonOptions);
        if (technical is null)
        {
            return null;
        }

        var settings = _settingsService.LoadSettings();
        DeezSpoTag.Services.Download.Shared.TechnicalLyricsSettingsApplier.Apply(settings, technical);

        return settings;
    }

    private static IReadOnlyList<string> ResolveStagedSidecarFiles(IReadOnlyList<string>? stagedFiles)
    {
        if (stagedFiles is null || stagedFiles.Count == 0)
        {
            return Array.Empty<string>();
        }

        return stagedFiles
            .Select(NormalizePathForJob)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<IReadOnlyList<string>> ResolveSidecarRunFilesAsync(
        AutoTagJob job,
        JsonObject configRoot,
        IReadOnlyList<FolderDto> enabledFolders,
        IReadOnlyList<string>? batchFiles,
        CancellationToken cancellationToken)
    {
        if (batchFiles is { Count: > 0 })
        {
            var context = BuildEnhancementBatchContext(batchFiles, batchFiles, enabledFolders);
            if (context.FilesByFolder.Count > 0)
            {
                var ingestion = await _knownFileIngestionService.IngestAndVerifyAsync(
                    context.FilesByFolder, cancellationToken, origin: KnownLibraryFileIngestionOrigin.AutoTagMove);
                if (!ingestion.IsComplete)
                {
                    // Auxiliary ingestion for sidecar identity resolution: log the
                    // distinction instead of discarding it silently. Retention is
                    // the outbox reconciliation sweep on its next pass.
                    _logger.LogWarning(
                        "Enhancement batch ingestion incomplete before sidecar resolution (missing={MissingCount}, housekeepingIncomplete={HousekeepingIncomplete}).",
                        ingestion.MissingFilePaths.Count,
                        ingestion.HousekeepingIncomplete);
                }
            }

            return context.CurrentFiles
                .Select(NormalizePathForJob)
                .Where(File.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var manifest = LoadEnhancementRunManifest(job);
        var files = manifest is { Items.Count: > 0 }
            ? manifest.CurrentPaths
            : EnumerateEnhancementRootAudioFiles(job.RootPath, configRoot);
        return files
            .Select(NormalizePathForJob)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static JsonObject? ResolveSidecarFolderSection(JsonObject enhancementRoot)
    {
        var sidecars = enhancementRoot["sidecars"] as JsonObject;
        var covers = enhancementRoot["coverMaintenance"] as JsonObject;
        if (sidecars != null && ParseFolderIds(sidecars, "folderIds").Count > 0)
        {
            return sidecars;
        }

        return covers ?? sidecars;
    }

    private bool ShouldRunIntegratedEnhancementWorkflows(AutoTagJob job, string configPath)
    {
        if (!ShouldRunIntegratedWorkflowsForIntent(job.RunIntent)
            || !IsWorkflowTriggerAllowedForIntent(job.RunIntent, job.Trigger))
        {
            return false;
        }

        var root = LoadConfigRoot(configPath);
        if (root == null || root[AutoTagLiterals.EnhancementStage] is not JsonObject enhancementRoot)
        {
            return false;
        }

        // Quality Checks is manual-only, so it does not join the combined run. When the job was
        // started for the checks alone (its own "Run Selected Checks" action), it gets the
        // dedicated path below.
        if (IsQualityChecksOnlyRun(job))
        {
            return EnhancementWorkflowSelection.HasConfiguredQualityChecks(enhancementRoot);
        }

        return EnhancementWorkflowSelection.IsFolderUniformityRunnable(enhancementRoot)
            || EnhancementWorkflowSelection.IsSidecarsRunnable(enhancementRoot);
    }

    private static bool HasConfiguredEnhancementWorkflows(JsonObject root)
        => EnhancementWorkflowSelection.HasConfiguredEnhancementWorkflows(root);

    private async Task RunEnhancementWorkflowAsync(
        AutoTagJob job,
        string name,
        Func<CancellationToken, Task<EnhancementWorkflowOutcome>> run,
        CancellationToken cancellationToken)
    {
        var result = new EnhancementWorkflowResult
        {
            Name = name,
            Status = AutoTagLiterals.RunningStatus,
            StartedAt = DateTimeOffset.UtcNow
        };
        job.EnhancementWorkflows.Add(result);
        SaveJob(job);

        try
        {
            var outcome = await run(cancellationToken);
            result.Status = outcome.Status;
            result.Message = outcome.Message;
        }
        catch (OperationCanceledException)
        {
            result.Status = string.Equals(job.Status, AutoTagLiterals.PausedStatus, StringComparison.OrdinalIgnoreCase)
                ? AutoTagLiterals.PausedStatus
                : AutoTagLiterals.InterruptedStatus;
            result.Message = string.Equals(result.Status, AutoTagLiterals.PausedStatus, StringComparison.OrdinalIgnoreCase)
                ? "paused"
                : "interrupted";
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            result.Status = AutoTagLiterals.FailedStatus;
            result.Message = ex.Message;
            AppendLog(job, $"enhancement workflow: {name} failed ({ex.Message})");
            throw;
        }
        finally
        {
            result.FinishedAt = DateTimeOffset.UtcNow;
            SaveJob(job);
        }
    }

    private static bool IsEnhancementWorkflowTrigger(string? trigger)
    {
        if (string.IsNullOrWhiteSpace(trigger))
        {
            return true;
        }

        return string.Equals(trigger, AutoTagLiterals.ManualTrigger, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trigger, AutoTagLiterals.ScheduleTrigger, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trigger, AutoTagLiterals.RecoveryTrigger, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Whether this run may enter the integrated sidecar/folder/quality workflows.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         An ordinary enhancement run keeps its existing trigger set. <c>automation</c> is excluded there
    ///         on purpose: download orchestration drives its own enrichment and must not double-run the
    ///         enhancement workflows behind it.
    ///     </para>
    ///     <para>
    ///         External-file enrichment is the opposite case. A Soulseek enrichment run is started by
    ///         download orchestration, so it always carries <c>automation</c>, and its sidecar phase is the
    ///         only place that work happens at all - it has no enhancement stage of its own. Excluding
    ///         <c>automation</c> here made every automatic Soulseek run tag, move and finalize without ever
    ///         resolving lyrics or artwork.
    ///     </para>
    /// </remarks>
    private static bool IsWorkflowTriggerAllowedForIntent(string? runIntent, string? trigger)
    {
        if (IsEnhancementWorkflowTrigger(trigger))
        {
            return true;
        }

        return IsExternalFileEnrichmentRunIntent(runIntent)
            && string.Equals(trigger, AutoTagLiterals.AutomationTrigger, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<EnhancementWorkflowOutcome> RunConfiguredFolderUniformityAsync(
        AutoTagJob job,
        string rootPath,
        JsonObject enhancementRoot,
        IReadOnlyList<FolderDto> enabledFolders,
        string configPath,
        CancellationToken cancellationToken)
    {
        if (!TryGetFolderUniformityConfig(enhancementRoot, out var folderUniformity))
        {
            return EnhancementWorkflowOutcome.Skipped("folder uniformity is not configured.");
        }

        var scopedFolders = ResolveScopedFolders(rootPath, folderUniformity!, enabledFolders);
        var rootPaths = ResolveFolderUniformityRootPaths(rootPath, folderUniformity!, enabledFolders, scopedFolders);
        if (rootPaths.Count == 0)
        {
            AppendLog(job, "enhancement workflow: folder uniformity skipped (no eligible folders/paths).");
            return EnhancementWorkflowOutcome.Skipped("no eligible folders or paths.");
        }

        var profileState = scopedFolders.Count > 0
            ? await _profileResolutionService.LoadNormalizedStateAsync(includeFolders: true, cancellationToken)
            : null;
        var scopedFoldersByPath = BuildScopedFoldersByPath(scopedFolders);

        AppendLog(job, $"enhancement workflow: folder uniformity starting ({rootPaths.Count} path(s)).");
        PublishEnhancementPhaseHeartbeat(
            job,
            AutoTagLiterals.EnhancementFeatureFolderUniformity,
            $"folder uniformity starting ({rootPaths.Count} path(s)).");
        if (ReadBool(folderUniformity!, "enforceFolderStructure") != false)
        {
            await RunFolderUniformityForPathsAsync(job, folderUniformity!, rootPaths, profileState, scopedFoldersByPath, cancellationToken);
        }
        else
        {
            AppendLog(job, "enhancement workflow: folder structure skipped (enforceFolderStructure is disabled).");
        }

        await RunFolderUniformityDedupeAsync(job, folderUniformity!, scopedFolders, rootPaths, enabledFolders, cancellationToken);

        AppendLog(job, "enhancement workflow: folder uniformity completed.");
        return EnhancementWorkflowOutcome.Completed($"processed {rootPaths.Count} path(s).");
    }

    private static EnhancementBatchContext BuildEnhancementBatchContext(
        IReadOnlyList<string> originalFiles,
        IReadOnlyList<string> currentFiles,
        IReadOnlyList<FolderDto> enabledFolders)
    {
        var filesByFolder = new Dictionary<long, List<string>>();
        foreach (var folder in enabledFolders)
        {
            if (string.IsNullOrWhiteSpace(folder.RootPath))
            {
                continue;
            }

            var folderRoot = Path.GetFullPath(folder.RootPath);
            var folderFiles = currentFiles
                .Where(path => LibraryFolderPathSafety.IsSameOrDescendantPath(path, folderRoot))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (folderFiles.Count == 0)
            {
                continue;
            }

            filesByFolder[folder.Id] = folderFiles;
        }

        return new EnhancementBatchContext(
            originalFiles
                .Select(NormalizePathForJob)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            currentFiles
                .Select(NormalizePathForJob)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            filesByFolder);
    }

    private async Task<EnhancementBatchContext> RunFolderUniformityForBatchAsync(
        AutoTagJob job,
        string configPath,
        EnhancementBatchContext context,
        bool requireSuccessfulEnhancement,
        int batchNumber,
        int batchCount,
        CancellationToken cancellationToken)
    {
        var root = LoadConfigRoot(configPath);
        if (root?[AutoTagLiterals.EnhancementStage] is not JsonObject enhancementRoot)
        {
            return context;
        }
        if (!EnhancementWorkflowSelection.IsFolderUniformityRunnable(enhancementRoot)
            || enhancementRoot["folderUniformity"] is not JsonObject folderUniformity
            || ReadBool(folderUniformity, "enforceFolderStructure") == false)
        {
            return context;
        }

        var successfulBatchFiles = context.CurrentFiles
            .Select(NormalizePathForJob)
            .Where(path => (!requireSuccessfulEnhancement
                    || job.EnhancedFilePaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                && File.Exists(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (successfulBatchFiles.Count == 0)
        {
            AppendLog(job, "enhancement batch folder uniformity skipped: no eligible files remained in this batch.");
            return context with { CurrentFiles = [] };
        }

        var identities = successfulBatchFiles.ToDictionary(
            NormalizePathForJob,
            CaptureFolderUniformityIdentity,
            StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < successfulBatchFiles.Count; index++)
        {
            var source = NormalizePathForJob(successfulBatchFiles[index]);
            identities.TryGetValue(source, out var identity);
            RecordEnhancementItemStatus(
                job,
                AutoTagLiterals.EnhancementFeatureFolderUniformity,
                source,
                AutoTagLiterals.TaggingStatus,
                "Applying the configured file and folder templates.",
                index,
                successfulBatchFiles.Count,
                batchNumber,
                batchCount,
                index,
                successfulBatchFiles.Count,
                sourceTitle: identity?.Title,
                sourceArtist: identity?.Artist,
                countOutcome: false,
                itemKind: "file",
                operationKind: "processing",
                sourcePath: source,
                destinationPath: source,
                sourceAlbum: identity?.Album,
                artistImageUrl: ResolveIdentityArtworkUrl(source, identity?.Artist, true),
                albumImageUrl: ResolveIdentityArtworkUrl(source, identity?.Album, false));
        }

        var enabledFolders = await ResolveEnabledMusicFoldersAsync(cancellationToken);
        var profileState = await _profileResolutionService.LoadNormalizedStateAsync(includeFolders: true, cancellationToken);
        var organizedCount = 0;
        var folderReports = new List<AutoTagLibraryOrganizer.AutoTagOrganizerReport>();
        foreach (var folder in enabledFolders)
        {
            var folderRoot = Path.GetFullPath(folder.RootPath);
            var folderFiles = successfulBatchFiles
                .Where(path => LibraryFolderPathSafety.IsSameOrDescendantPath(path, folderRoot))
                .ToList();
            if (folderFiles.Count == 0)
            {
                continue;
            }

            var profile = AutoTagProfileResolutionService.ResolveFolderProfile(
                profileState,
                folder.Id,
                folder.AutoTagProfileId);
            if (profile == null)
            {
                throw new InvalidOperationException($"Library folder '{folderRoot}' has no valid AutoTag profile for template application.");
            }

            var options = folderUniformity == null
                ? new AutoTagOrganizerOptions()
                : BuildFolderUniformityOptions(folderUniformity);
            options.MoveMisplacedFiles = true;
            options.RenameFilesToTemplate = true;
            options.BatchScopedFilesOnly = true;
            AutoTagOrganizerProfileOverlay.ApplyTaggingProfileOverrides(options, profile);
            if (options.RenameFilesToTemplate && string.IsNullOrWhiteSpace(options.TracknameTemplateOverride))
            {
                throw new InvalidOperationException($"Library folder '{folderRoot}' has no valid file template.");
            }

            var report = await _libraryOrganizer.OrganizeFilesWithReportAsync(
                folderRoot,
                folderFiles,
                options,
                line => AppendLog(job, $"enhancement batch folder uniformity: {line}"),
                cancellationToken);
            folderReports.Add(report);
            organizedCount += folderFiles.Count;
        }

        if (organizedCount != successfulBatchFiles.Count)
        {
            throw new InvalidOperationException(
                $"Template application resolved {organizedCount} of {successfulBatchFiles.Count} successfully enhanced batch files to enabled library folders.");
        }

        var currentFiles = ResolveCurrentBatchFiles(successfulBatchFiles, folderReports);
        UpdateManifestPathsFromReports(job, folderReports);
        var moveMap = folderReports
            .SelectMany(static report => report.Entries)
            .Select(TryParseMoveFileEntry)
            .Where(static move => move.Source != null && move.Destination != null)
            .ToDictionary(
                static move => NormalizePathForJob(move.Source!),
                static move => NormalizePathForJob(move.Destination!),
                StringComparer.OrdinalIgnoreCase);
        RetargetEnhancedFilePaths(job, moveMap);
        var processedInBatch = 0;
        foreach (var normalizedSource in successfulBatchFiles.Select(NormalizePathForJob))
        {
            var destination = moveMap.TryGetValue(normalizedSource, out var moved) ? moved : normalizedSource;
            identities.TryGetValue(normalizedSource, out var identity);
            processedInBatch++;
            RecordEnhancementItemStatus(
                job,
                AutoTagLiterals.EnhancementFeatureFolderUniformity,
                destination,
                AutoTagLiterals.OkStatus,
                moveMap.ContainsKey(normalizedSource) ? "File moved to match the configured templates." : "File already matched the configured templates.",
                processedInBatch,
                successfulBatchFiles.Count,
                batchNumber,
                batchCount,
                processedInBatch,
                successfulBatchFiles.Count,
                sourceTitle: identity?.Title,
                sourceArtist: identity?.Artist,
                itemKind: "file",
                operationKind: moveMap.ContainsKey(normalizedSource) ? "moved" : "unchanged",
                sourcePath: normalizedSource,
                destinationPath: destination,
                sourceAlbum: identity?.Album,
                artistImageUrl: ResolveIdentityArtworkUrl(destination, identity?.Artist, true),
                albumImageUrl: ResolveIdentityArtworkUrl(destination, identity?.Album, false));
        }
        foreach (var parsed in folderReports
                     .SelectMany(static report => report.Entries)
                     .Select(TryParseFolderUniformityOperation)
                     .Where(static operation => operation != null
                         && (operation.ItemKind == "folder" || operation.OperationKind is "quarantined" or "replaced" or "reconciled"))
                     .Select(static operation => operation!))
        {
            RecordEnhancementItemStatus(
                job,
                AutoTagLiterals.EnhancementFeatureFolderUniformity,
                parsed.DestinationPath ?? parsed.SourcePath,
                parsed.OperationKind == "skipped" ? AutoTagLiterals.SkippedStatus : AutoTagLiterals.OkStatus,
                $"{parsed.ItemKind} {parsed.OperationKind}",
                Math.Min(Math.Max(1, processedInBatch), successfulBatchFiles.Count),
                successfulBatchFiles.Count,
                batchNumber,
                batchCount,
                Math.Min(Math.Max(1, processedInBatch), successfulBatchFiles.Count),
                successfulBatchFiles.Count,
                itemKind: parsed.ItemKind,
                operationKind: parsed.OperationKind,
                sourcePath: parsed.SourcePath,
                destinationPath: parsed.DestinationPath,
                albumImageUrl: ResolveFolderArtworkUrl(Path.GetDirectoryName(parsed.DestinationPath ?? parsed.SourcePath), false));
        }
        if (ReadBool(folderUniformity, "runDedupe") != false)
        {
            var duplicateResult = await _duplicateCleanerService.ScanFilesAsync(
                enabledFolders,
                currentFiles,
                new DuplicateCleanerOptions
                {
                    UseDuplicatesFolder = true,
                    DuplicatesFolderName = folderUniformity!["duplicatesFolderName"]?.GetValue<string>() ?? DuplicateCleanerService.DuplicatesFolderName,
                    UseShazamForIdentity = ReadBool(folderUniformity, "useShazamForDedupe") == true,
                    ConflictPolicy = folderUniformity["duplicateConflictPolicy"]?.GetValue<string>() ?? AutoTagOrganizerOptions.DuplicateConflictKeepBest
                },
                cancellationToken);
            var removed = duplicateResult.Modifications
                .Select(modification => NormalizePathForJob(modification.SourcePath))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            UpdateManifestPathsFromDuplicateModifications(job, duplicateResult.Modifications);
            currentFiles = currentFiles.Where(path => !removed.Contains(NormalizePathForJob(path))).ToList();
            foreach (var modification in duplicateResult.Modifications)
            {
                processedInBatch++;
                RecordEnhancementItemStatus(
                    job,
                    AutoTagLiterals.EnhancementFeatureFolderUniformity,
                    modification.DestinationPath ?? modification.SourcePath,
                    AutoTagLiterals.OkStatus,
                    $"Duplicate {modification.OperationKind}.",
                    Math.Min(processedInBatch, Math.Max(1, successfulBatchFiles.Count)),
                    successfulBatchFiles.Count,
                    batchNumber,
                    batchCount,
                    Math.Min(processedInBatch, Math.Max(1, successfulBatchFiles.Count)),
                    successfulBatchFiles.Count,
                    itemKind: modification.ItemKind,
                    operationKind: modification.OperationKind,
                    sourcePath: modification.SourcePath,
                    destinationPath: modification.DestinationPath,
                    albumImageUrl: ResolveFolderArtworkUrl(Path.GetDirectoryName(modification.DestinationPath ?? modification.SourcePath), false));
            }
            AppendLog(job, $"enhancement batch folder uniformity dedupe completed: scanned={duplicateResult.FilesScanned}, duplicates={duplicateResult.DuplicatesFound}, changed={duplicateResult.Modifications.Count}.");
        }
        AppendLog(job, $"enhancement batch folder uniformity completed: {organizedCount} file(s).");
        return BuildEnhancementBatchContext(context.OriginalFiles, currentFiles, enabledFolders);
    }

    private static FolderUniformityIdentity CaptureFolderUniformityIdentity(string path)
    {
        try
        {
            using var file = TagLib.File.Create(path);
            return new FolderUniformityIdentity(
                file.Tag.Title,
                file.Tag.AlbumArtists.FirstOrDefault() ?? file.Tag.Performers.FirstOrDefault(),
                file.Tag.Album);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new FolderUniformityIdentity(null, null, null);
        }
    }

    private static FolderUniformityOperation? TryParseFolderUniformityOperation(string entry)
    {
        var separator = entry.IndexOf(':');
        if (separator <= 0)
        {
            return null;
        }

        var rawKind = entry[..separator].Trim().ToLowerInvariant();
        var payload = entry[(separator + 1)..].Trim();
        var arrow = payload.IndexOf(" -> ", StringComparison.Ordinal);
        var reverseArrow = payload.IndexOf(" <= ", StringComparison.Ordinal);
        string source;
        string? destination = null;
        if (arrow >= 0)
        {
            source = payload[..arrow].Trim();
            destination = payload[(arrow + 4)..].Trim();
        }
        else if (reverseArrow >= 0)
        {
            destination = payload[..reverseArrow].Trim();
            source = payload[(reverseArrow + 4)..].Trim();
        }
        else
        {
            source = payload.Split(" (", 2, StringSplitOptions.None)[0].Trim();
        }

        if (string.IsNullOrWhiteSpace(source) || !Path.IsPathRooted(source))
        {
            return null;
        }

        var operationKind = rawKind.StartsWith("move", StringComparison.Ordinal) ? "moved"
            : rawKind.StartsWith("quarantine", StringComparison.Ordinal) ? "quarantined"
            : rawKind.StartsWith("replace", StringComparison.Ordinal) ? "replaced"
            : rawKind.StartsWith("reconcile", StringComparison.Ordinal) ? "reconciled"
            : rawKind.StartsWith("merge", StringComparison.Ordinal) ? "merged"
            : rawKind.StartsWith("delete", StringComparison.Ordinal) || rawKind.StartsWith("discard", StringComparison.Ordinal) ? "deleted"
            : rawKind.StartsWith("skip", StringComparison.Ordinal) || rawKind.StartsWith("preserve", StringComparison.Ordinal) ? "skipped"
            : rawKind.StartsWith("noop", StringComparison.Ordinal) ? "unchanged"
            : rawKind;
        var itemKind = rawKind.Contains("folder", StringComparison.Ordinal) ? "folder" : "file";
        return new FolderUniformityOperation(itemKind, operationKind, source, destination);
    }

    private static string? ResolveFolderArtworkUrl(string? folderPath, bool artist)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return null;
        }

        var names = artist
            ? new[] { "artist.jpg", "folder.jpg", "cover.jpg", "artist.png", "folder.png" }
            : new[] { "cover.jpg", "folder.jpg", "front.jpg", "cover.png", "folder.png", "front.png" };
        var artworkPath = names.Select(name => Path.Join(folderPath, name)).FirstOrDefault(System.IO.File.Exists);
        return string.IsNullOrWhiteSpace(artworkPath)
            ? null
            : $"/api/library/image?path={Uri.EscapeDataString(artworkPath)}&size=240";
    }

    private static string? ResolveIdentityArtworkUrl(string filePath, string? identity, bool artist)
    {
        var directories = new List<string>();
        var current = Path.GetDirectoryName(filePath);
        for (var depth = 0; depth < 5 && !string.IsNullOrWhiteSpace(current); depth++)
        {
            directories.Add(current);
            current = Path.GetDirectoryName(current);
        }

        if (!string.IsNullOrWhiteSpace(identity))
        {
            var matched = directories.FirstOrDefault(directory => string.Equals(
                Path.GetFileName(directory),
                identity,
                StringComparison.OrdinalIgnoreCase));
            var matchedUrl = ResolveFolderArtworkUrl(matched, artist);
            if (!string.IsNullOrWhiteSpace(matchedUrl))
            {
                return matchedUrl;
            }
        }

        if (artist)
        {
            return null;
        }

        return directories
            .Take(2)
            .Select(directory => ResolveFolderArtworkUrl(directory, false))
            .FirstOrDefault(url => !string.IsNullOrWhiteSpace(url));
    }

    private static List<string> ResolveCurrentBatchFiles(
        IReadOnlyList<string> files,
        IReadOnlyList<AutoTagLibraryOrganizer.AutoTagOrganizerReport> reports)
    {
        var moves = reports
            .SelectMany(static report => report.Entries)
            .Select(TryParseMoveFileEntry)
            .Where(static move => move.Source != null && move.Destination != null)
            .ToDictionary(
                static move => NormalizePathForJob(move.Source!),
                static move => NormalizePathForJob(move.Destination!),
                StringComparer.OrdinalIgnoreCase);
        var current = new List<string>();
        foreach (var candidate in files.Select(NormalizePathForJob).Distinct(StringComparer.OrdinalIgnoreCase)
                     .Select(file => moves.TryGetValue(file, out var moved) ? moved : file)
                     .Where(path => File.Exists(path) && !current.Contains(path, StringComparer.OrdinalIgnoreCase)))
        {
            current.Add(candidate);
        }

        return current;
    }

    private static (string? Source, string? Destination) TryParseMoveFileEntry(string entry)
    {
        const string prefix = AutoTagProtocol.MoveFileEntryPrefix;
        const string separator = AutoTagProtocol.MoveFileEntrySeparator;
        if (!entry.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }

        var value = entry[prefix.Length..];
        var separatorIndex = value.IndexOf(separator, StringComparison.Ordinal);
        if (separatorIndex <= 0)
        {
            return (null, null);
        }

        var source = value[..separatorIndex].Trim();
        var destination = value[(separatorIndex + separator.Length)..].Trim();
        return string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(destination)
            ? (null, null)
            : (source, destination);
    }

    private static bool TryGetFolderUniformityConfig(JsonObject enhancementRoot, out JsonObject? folderUniformity)
    {
        if (enhancementRoot["folderUniformity"] is not JsonObject config
            || !EnhancementWorkflowSelection.IsFolderUniformityRunnable(enhancementRoot))
        {
            folderUniformity = null;
            return false;
        }

        folderUniformity = config;
        return true;
    }

    private static List<string> ResolveFolderUniformityRootPaths(
        string rootPath,
        JsonObject folderUniformity,
        IReadOnlyList<FolderDto> enabledFolders,
        List<FolderDto> scopedFolders)
    {
        return scopedFolders.Count > 0
            ? scopedFolders
                .Select(folder => folder.RootPath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
            : ResolveRootPathsForWorkflow(rootPath, folderUniformity, enabledFolders);
    }

    private static Dictionary<string, FolderDto> BuildScopedFoldersByPath(IReadOnlyList<FolderDto> scopedFolders)
    {
        return scopedFolders
            .Where(folder => !string.IsNullOrWhiteSpace(folder.RootPath))
            .GroupBy(folder => Path.GetFullPath(folder.RootPath.Trim()), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
    }

    private async Task RunFolderUniformityForPathsAsync(
        AutoTagJob job,
        JsonObject folderUniformity,
        IReadOnlyList<string> rootPaths,
        AutoTagProfileResolutionService.ResolvedState? profileState,
        Dictionary<string, FolderDto> scopedFoldersByPath,
        CancellationToken cancellationToken)
    {
        var searchOption = ReadBool(folderUniformity, AutoTagLiterals.IncludeSubfoldersKey) != false
            ? SearchOption.AllDirectories
            : SearchOption.TopDirectoryOnly;
        var totalFiles = rootPaths
            .Where(Directory.Exists)
            .SelectMany(path => Directory.EnumerateFiles(path, "*", searchOption))
            .Count(file => EligibleAudioExtensions.Contains(Path.GetExtension(file)));
        var processedFiles = 0;
        foreach (var path in rootPaths)
        {
            if (!Directory.Exists(path))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var options = BuildFolderUniformityOptions(folderUniformity);
            if (!TryApplyFolderUniformityProfile(job, path, options, profileState, scopedFoldersByPath))
            {
                continue;
            }

            var identities = Directory.EnumerateFiles(path, "*", searchOption)
                .Where(file => EligibleAudioExtensions.Contains(Path.GetExtension(file)))
                .Select(NormalizePathForJob)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(file => file, CaptureFolderUniformityIdentity, StringComparer.OrdinalIgnoreCase);

            await _libraryOrganizer.OrganizePathInBatchesAsync(
                path,
                options,
                EnhancementBatchSize,
                line => AppendLog(job, $"folder uniformity: {line}"),
                cancellationToken,
                async (batch, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    var summary = BuildFolderUniformityBatchSummary(batch.Report);
                    UpdateManifestPathsFromReports(job, [batch.Report]);
                    var resolvedBySource = batch.Report.Entries
                        .Select(TryParseMoveFileEntry)
                        .Where(static move => move.Source != null && move.Destination != null)
                        .ToDictionary(
                            static move => NormalizePathForJob(move.Source!),
                            static move => NormalizePathForJob(move.Destination!),
                            StringComparer.OrdinalIgnoreCase);
                    RetargetEnhancedFilePaths(job, resolvedBySource);
                    if (options.GenerateReconciliationReport)
                    {
                        foreach (var entry in batch.Report.Entries)
                        {
                            AppendLog(job, $"folder uniformity reconciliation: {entry}");
                        }
                    }
                    for (var index = 0; index < batch.Files.Count; index++)
                    {
                        processedFiles++;
                        var source = NormalizePathForJob(batch.Files[index]);
                        var destination = resolvedBySource.TryGetValue(source, out var moved) ? moved : source;
                        identities.TryGetValue(source, out var identity);
                        RecordEnhancementItemStatus(
                            job,
                            AutoTagLiterals.EnhancementFeatureFolderUniformity,
                            destination,
                            AutoTagLiterals.OkStatus,
                            summary,
                            processedFiles,
                            totalFiles,
                            batch.BatchNumber,
                            batch.BatchCount,
                            index + 1,
                            batch.Files.Count,
                            sourceTitle: identity?.Title,
                            sourceArtist: identity?.Artist,
                            itemKind: "file",
                            operationKind: string.Equals(source, destination, StringComparison.OrdinalIgnoreCase) ? "unchanged" : "moved",
                            sourcePath: source,
                            destinationPath: destination,
                            sourceAlbum: identity?.Album,
                            artistImageUrl: ResolveIdentityArtworkUrl(destination, identity?.Artist, true),
                            albumImageUrl: ResolveIdentityArtworkUrl(destination, identity?.Album, false));
                    }

                    foreach (var parsed in batch.Report.Entries
                                 .Select(TryParseFolderUniformityOperation)
                                 .Where(static operation => operation?.ItemKind == "folder"))
                    {
                        RecordEnhancementItemStatus(
                            job,
                            AutoTagLiterals.EnhancementFeatureFolderUniformity,
                            parsed!.DestinationPath ?? parsed.SourcePath,
                            parsed.OperationKind == "skipped" ? AutoTagLiterals.SkippedStatus : AutoTagLiterals.OkStatus,
                            $"folder {parsed.OperationKind}",
                            processedFiles,
                            totalFiles,
                            batch.BatchNumber,
                            batch.BatchCount,
                            batch.Files.Count,
                            batch.Files.Count,
                            itemKind: "folder",
                            operationKind: parsed.OperationKind,
                            sourcePath: parsed.SourcePath,
                            destinationPath: parsed.DestinationPath);
                    }

                    await Task.CompletedTask;
                });
        }
    }

    private static string BuildFolderUniformityBatchSummary(AutoTagLibraryOrganizer.AutoTagOrganizerReport report)
    {
        return $"moved files {report.MovedFiles}; "
            + $"moved sidecars {report.MovedSidecars}; replaced duplicates {report.ReplacedDuplicates}; "
            + $"quarantined duplicates {report.QuarantinedDuplicates}; conflicts {report.SkippedConflicts}";
    }

    private bool TryApplyFolderUniformityProfile(
        AutoTagJob job,
        string path,
        AutoTagOrganizerOptions options,
        AutoTagProfileResolutionService.ResolvedState? profileState,
        Dictionary<string, FolderDto> scopedFoldersByPath)
    {
        if (profileState == null || !scopedFoldersByPath.TryGetValue(path, out var folder))
        {
            return true;
        }

        var profile = AutoTagProfileResolutionService.ResolveFolderProfile(
            profileState,
            folder.Id,
            folder.AutoTagProfileId);
        if (profile == null)
        {
            AppendLog(job, $"enhancement workflow: folder uniformity skipped for '{path}' (missing AutoTag profile).");
            return false;
        }

        AutoTagOrganizerProfileOverlay.ApplyTaggingProfileOverrides(options, profile);
        if (!options.RenameFilesToTemplate || !string.IsNullOrWhiteSpace(options.TracknameTemplateOverride))
        {
            return true;
        }

        AppendLog(job, $"enhancement workflow: folder uniformity skipped for '{path}' (profile tracknameTemplate is required when renameFilesToTemplate is enabled).");
        return false;
    }

    private async Task RunFolderUniformityDedupeAsync(
        AutoTagJob job,
        JsonObject folderUniformity,
        List<FolderDto> scopedFolders,
        IReadOnlyList<string> rootPaths,
        IReadOnlyList<FolderDto> enabledFolders,
        CancellationToken cancellationToken)
    {
        if (ReadBool(folderUniformity, "runDedupe") == false)
        {
            return;
        }

        var dedupeFolders = scopedFolders.Count > 0
            ? scopedFolders
            : enabledFolders
                .Where(folder => !string.IsNullOrWhiteSpace(folder.RootPath)
                    && rootPaths.Any(path => PathsOverlap(path, folder.RootPath)))
                .ToList();
        if (dedupeFolders.Count == 0)
        {
            return;
        }

        AppendLog(
            job,
            $"enhancement workflow: folder-uniformity dedupe starting (folders={dedupeFolders.Count}, shazam={ReadBool(folderUniformity, "useShazamForDedupe") == true}).");
        var duplicateResult = await _duplicateCleanerService.ScanAsync(
            dedupeFolders,
            new DuplicateCleanerOptions
            {
                UseDuplicatesFolder = true,
                DuplicatesFolderName = folderUniformity["duplicatesFolderName"]?.GetValue<string>() ?? DuplicateCleanerService.DuplicatesFolderName,
                UseShazamForIdentity = ReadBool(folderUniformity, "useShazamForDedupe") == true,
                ConflictPolicy = folderUniformity["duplicateConflictPolicy"]?.GetValue<string>() ?? AutoTagOrganizerOptions.DuplicateConflictKeepBest
            },
            cancellationToken);
        UpdateManifestPathsFromDuplicateModifications(job, duplicateResult.Modifications);
        foreach (var modification in duplicateResult.Modifications)
        {
            RecordEnhancementItemStatus(
                job,
                AutoTagLiterals.EnhancementFeatureFolderUniformity,
                modification.DestinationPath ?? modification.SourcePath,
                AutoTagLiterals.OkStatus,
                $"Duplicate {modification.OperationKind}.",
                job.ProcessedItems,
                job.TotalItems,
                Math.Max(1, job.CurrentBatch),
                Math.Max(1, job.BatchCount),
                job.BatchProcessed,
                Math.Max(1, job.BatchSize),
                itemKind: modification.ItemKind,
                operationKind: modification.OperationKind,
                sourcePath: modification.SourcePath,
                destinationPath: modification.DestinationPath);
        }
        AppendLog(job,
            $"enhancement workflow: folder-uniformity dedupe finished (found={duplicateResult.DuplicatesFound}, moved={duplicateResult.Deleted}, folder={duplicateResult.DuplicatesFolderName}).");
    }

    private async Task<EnhancementWorkflowOutcome> RunConfiguredCoverMaintenanceAsync(
        AutoTagJob job,
        string rootPath,
        JsonObject configRoot,
        JsonObject enhancementRoot,
        IReadOnlyList<FolderDto> enabledFolders,
        string configPath,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? targetFiles = null,
        bool suppressFetchActivity = false,
        Func<CancellationToken, ValueTask>? onWritePhaseStarted = null)
    {
        if (!CoverMaintenanceOptions.TryRead(enhancementRoot, out var options)
            || options is null
            || enhancementRoot["coverMaintenance"] is not JsonObject coverMaintenance)
        {
            return EnhancementWorkflowOutcome.Skipped("cover maintenance is not configured.");
        }

        var rootPaths = ResolveRootPathsForWorkflow(rootPath, coverMaintenance, enabledFolders);
        if (rootPaths.Count == 0)
        {
            AppendLog(job, "enhancement workflow: cover maintenance skipped (no eligible folders/paths).");
            return EnhancementWorkflowOutcome.Skipped("no eligible folders or paths.");
        }

        var minResolution = ReadBoundedInt(coverMaintenance, "minResolution", 500, 100, 5000);
        var settings = BuildEnhancementLyricsSettings(configRoot);
        ApplyProfileArtworkExtras(configRoot, settings);
        var enabledSources = ResolveProfileCoverSources(settings);
        if (ShouldSkipCoverMaintenanceForMissingStillArtworkSource(
                options.ReplaceMissingEmbedded,
                options.SyncExternalCovers,
                options.UpgradeLowResolution,
                enabledSources.Count))
        {
            AppendLog(job, "enhancement workflow: cover maintenance skipped (assigned profile has no compatible still-artwork source enabled).");
            return EnhancementWorkflowOutcome.Skipped("assigned profile has no compatible still-artwork source enabled.");
        }
        var targetResolution = ResolveProfileCoverResolution(configRoot, settings, Math.Max(minResolution, 1200));
        var manifest = LoadEnhancementRunManifest(job);
        var sourceFiles = targetFiles is { Count: > 0 }
            ? targetFiles.Select(NormalizePathForJob).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : manifest is { Items.Count: > 0 }
                ? manifest.CurrentPaths.Where(File.Exists).ToList()
                : rootPaths
                    .Where(Directory.Exists)
                    .SelectMany(path => Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories))
                    .Where(path => EligibleAudioExtensions.Contains(Path.GetExtension(path)))
                    .ToList();
        var albumRepresentatives = sourceFiles
            .GroupBy(path => Path.GetDirectoryName(path) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .First())
            .OrderBy(path => File.GetLastWriteTimeUtc(path))
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (albumRepresentatives.Count == 0)
        {
            return EnhancementWorkflowOutcome.Skipped("no eligible audio files were found.");
        }

        // One unified sidecar pass: attribute each album's artwork outcome to a
        // single representative track so the sidecar tab shows one per-track
        // card per album (merged with that track's lyrics card) instead of a
        // separate album-titled artwork run.
        var representativeTracks = await ResolveAlbumRepresentativeTracksAsync(
            albumRepresentatives,
            cancellationToken);

        var batchCount = (int)Math.Ceiling(albumRepresentatives.Count / (double)EnhancementBatchSize);
        var totalUpdated = 0;
        var totalSkipped = 0;
        var totalErrors = 0;
        if (!suppressFetchActivity)
        {
            AppendLog(job, $"enhancement workflow: cover maintenance starting ({albumRepresentatives.Count} unique album(s), {batchCount} batch(es)).");
            PublishEnhancementPhaseHeartbeat(
                job,
                AutoTagLiterals.EnhancementFeatureSidecars,
                $"cover maintenance starting ({albumRepresentatives.Count} album(s)).");
        }

        for (var batchIndex = 0; batchIndex < batchCount; batchIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = albumRepresentatives
                .Skip(batchIndex * EnhancementBatchSize)
                .Take(EnhancementBatchSize)
                .ToList();
            if (!suppressFetchActivity)
            {
                PublishEnhancementPhaseHeartbeat(
                    job,
                    AutoTagLiterals.EnhancementFeatureSidecars,
                    $"Fetching cover artwork for batch {batchIndex + 1} of {batchCount}.");
                SetEnhancementPhase(
                    job,
                    AutoTagLiterals.EnhancementFeatureSidecars,
                    batchIndex * EnhancementBatchSize,
                    albumRepresentatives.Count,
                    batchIndex + 1,
                    batchCount,
                    0,
                    batch.Count);
            }
            var request = BuildCoverMaintenanceRequest(
                rootPaths,
                batch,
                options.ReplaceMissingEmbedded,
                options.SyncExternalCovers,
                options.QueueAnimatedArtwork,
                options.RenameExistingAnimatedArtwork,
                options.OverwriteExistingAnimatedArtwork,
                options.RemoveOldAnimatedArtwork,
                options.UpgradeLowResolution,
                minResolution,
                targetResolution,
                enabledSources,
                ReadBool(coverMaintenance, "useShazamForUntaggedFiles") == true,
                settings);
            for (var itemIndex = 0; itemIndex < batch.Count; itemIndex++)
            {
                var filePath = batch[itemIndex];
                var representative = ResolveSidecarCoverRepresentative(
                    representativeTracks,
                    Path.GetDirectoryName(filePath) ?? string.Empty,
                    filePath);
                var coverPlan = await _coverMaintenanceService.PlanAsync(filePath, request, cancellationToken);
                // Artist artwork is deliberately absent here: it is processed and updated
                // on its own path, never as part of the sidecar pass.
                var fetchMessage = SidecarFetchActivity.Describe(new SidecarFetchWork(
                    coverPlan.FetchStillArtwork,
                    coverPlan.FetchAnimatedArtwork,
                    false,
                    false));
                if (!suppressFetchActivity && fetchMessage != null)
                {
                    RecordEnhancementItemStatus(
                        job,
                        AutoTagLiterals.EnhancementFeatureSidecars,
                        representative?.FilePath ?? filePath,
                        AutoTagLiterals.TaggingStatus,
                        fetchMessage,
                        Math.Min(albumRepresentatives.Count, (batchIndex * EnhancementBatchSize) + itemIndex + 1),
                        albumRepresentatives.Count,
                        batchIndex + 1,
                        batchCount,
                        itemIndex + 1,
                        batch.Count,
                        sourceTitle: representative?.Title,
                        sourceArtist: representative?.Artist,
                        countOutcome: false,
                        trackId: representative?.TrackId,
                        activityState: "fetchingSidecars");
                }
            }

            var result = await _coverMaintenanceService.RunAsync(
                request,
                cancellationToken,
                onAlbumCompleted: suppressFetchActivity
                    ? null
                    : (album, completed, albumCount, _) =>
                    {
                        var processed = Math.Min(albumRepresentatives.Count, (batchIndex * EnhancementBatchSize) + completed);
                        var status = album.Status.Equals("error", StringComparison.OrdinalIgnoreCase)
                            ? AutoTagLiterals.ErrorStatus
                            : album.Status.Equals("ok", StringComparison.OrdinalIgnoreCase)
                                ? AutoTagLiterals.OkStatus
                                : AutoTagLiterals.SkippedStatus;
                        var representative = ResolveSidecarCoverRepresentative(
                            representativeTracks,
                            album.AlbumDirectory,
                            album.RepresentativeFilePath);
                        var primaryPath = representative?.FilePath ?? album.RepresentativeFilePath ?? album.AlbumDirectory;
                        var animatedBadges = album.HasAnimatedArtwork ? new[] { "animated-artwork" } : null;
                        long? representativeTrackId = representative is { TrackId: > 0 } ? representative.TrackId : null;
                        lock (job)
                        {
                            // One card per album, carried by its representative track:
                            // the sidecar tab merges it with that track's lyrics card
                            // (unified lyrics + artwork pass, like the download flow).
                            RecordEnhancementItemStatus(
                                job,
                                AutoTagLiterals.EnhancementFeatureSidecars,
                                primaryPath,
                                status,
                                album.Message,
                                processed,
                                albumRepresentatives.Count,
                                batchIndex + 1,
                                batchCount,
                                completed,
                                albumCount,
                                artworkBadges: animatedBadges,
                                sourceTitle: representative?.Title,
                                sourceArtist: representative?.Artist,
                                coverPath: album.CoverPath,
                                trackId: representativeTrackId);
                        }

                        return ValueTask.CompletedTask;
                    },
                onWritePhaseStarted: onWritePhaseStarted);
            totalUpdated += result.AlbumsUpdated;
            totalSkipped += result.AlbumsSkipped;
            totalErrors += result.Errors;
            if (!result.Success)
            {
                throw new InvalidOperationException(result.Message);
            }
        }

        var message = $"Cover maintenance finished: {totalUpdated} updated, {totalSkipped} skipped, {totalErrors} errors.";
        AppendLog(job, $"enhancement workflow: cover maintenance finished ({message})");
        return totalErrors > 0
            ? throw new InvalidOperationException(message)
            : EnhancementWorkflowOutcome.Completed(message);
    }

    /// <summary>
    /// Single source of truth for the cover-maintenance request, shared by the fetch pass and
    /// by the cheap silent detection pass, so detection judges the file against exactly the
    /// same settings the fetch would use.
    /// </summary>
    private static CoverLibraryMaintenanceRequest BuildCoverMaintenanceRequest(
        IReadOnlyList<string> rootPaths,
        IReadOnlyList<string> targetFiles,
        bool replaceMissingEmbedded,
        bool syncExternalCovers,
        bool queueAnimatedArtwork,
        bool renameExistingAnimatedArtwork,
        bool overwriteExistingAnimatedArtwork,
        bool removeOldAnimatedArtwork,
        bool upgradeLowResolution,
        int minResolution,
        int targetResolution,
        IReadOnlyCollection<CoverSourceName> enabledSources,
        bool useShazamForUntaggedFiles,
        DeezSpoTagSettings settings)
        => new(
            RootPaths: rootPaths,
            IncludeSubfolders: true,
            WorkerCount: 1,
            UpgradeLowResolutionCovers: upgradeLowResolution,
            MinResolution: minResolution,
            TargetResolution: targetResolution,
            SizeTolerancePercent: 25,
            PreserveSourceFormat: string.Equals(settings.LocalArtworkFormat, "png", StringComparison.OrdinalIgnoreCase),
            ReplaceMissingEmbeddedCovers: replaceMissingEmbedded,
            SyncExternalCovers: syncExternalCovers,
            QueueAnimatedArtwork: queueAnimatedArtwork,
            AppleStorefront: string.IsNullOrWhiteSpace(settings.AppleMusic?.Storefront) ? "us" : settings.AppleMusic!.Storefront,
            AnimatedArtworkMaxResolution: settings.Video?.AppleMusicVideoMaxResolution ?? 2160,
            AnimatedArtworkFormats: AppleQueueHelpers.ResolveAnimatedArtworkFormats(settings),
            AnimatedArtworkMaxSizeMb: AppleQueueHelpers.ResolveAnimatedArtworkMaxSizeMb(settings),
            EnabledSources: enabledSources,
            CoverImageTemplate: settings.CoverImageTemplate,
            AnimatedArtworkSquareFileName: settings.AnimatedArtworkSquareFileName,
            AnimatedArtworkTallFileName: settings.AnimatedArtworkTallFileName,
            RenameExistingAnimatedArtwork: renameExistingAnimatedArtwork,
            OverwriteExistingAnimatedArtwork: overwriteExistingAnimatedArtwork,
            RemoveOldAnimatedArtwork: removeOldAnimatedArtwork,
            TargetFiles: targetFiles,
            WriteEmbeddedCover: settings.Tags?.Cover != false,
            WriteExternalSidecar: settings.SaveArtwork,
            LocalArtworkFormat: settings.LocalArtworkFormat,
            LocalArtworkSize: settings.LocalArtworkSize,
            EmbeddedArtworkSize: settings.EmbeddedArtworkSize,
            EmbedMaxQualityCover: settings.EmbedMaxQualityCover,
            JpegImageQuality: settings.JpegImageQuality,
            ArtworkOverwrite: settings.OverwriteFile,
            UseShazamForUntaggedFiles: useShazamForUntaggedFiles,
            Settings: settings);

    /// <summary>
    /// Cheap, silent, network-free detection for one file: what does this file's album still
    /// actually need? It mirrors the preflight of <see cref="RunConfiguredCoverMaintenanceAsync"/>
    /// but never fetches, never logs and never mutates anything. Returns null when cover
    /// maintenance does not apply at all, so the caller does no artwork work for the file.
    /// </summary>
    private async Task<CoverAlbumMaintenancePlan?> PlanConfiguredCoverMaintenanceAsync(
        string filePath,
        string rootPath,
        JsonObject configRoot,
        JsonObject enhancementRoot,
        IReadOnlyList<FolderDto> enabledFolders,
        CancellationToken cancellationToken)
    {
        if (!CoverMaintenanceOptions.TryRead(enhancementRoot, out var options)
            || options is null
            || enhancementRoot["coverMaintenance"] is not JsonObject coverMaintenance)
        {
            return null;
        }

        var rootPaths = ResolveRootPathsForWorkflow(rootPath, coverMaintenance, enabledFolders);
        if (rootPaths.Count == 0)
        {
            return null;
        }

        var minResolution = ReadBoundedInt(coverMaintenance, "minResolution", 500, 100, 5000);
        var settings = BuildEnhancementLyricsSettings(configRoot);
        ApplyProfileArtworkExtras(configRoot, settings);
        var enabledSources = ResolveProfileCoverSources(settings);
        if (ShouldSkipCoverMaintenanceForMissingStillArtworkSource(
                options.ReplaceMissingEmbedded,
                options.SyncExternalCovers,
                options.UpgradeLowResolution,
                enabledSources.Count))
        {
            return null;
        }

        var request = BuildCoverMaintenanceRequest(
            rootPaths,
            [filePath],
            options.ReplaceMissingEmbedded,
            options.SyncExternalCovers,
            options.QueueAnimatedArtwork,
            options.RenameExistingAnimatedArtwork,
            options.OverwriteExistingAnimatedArtwork,
            options.RemoveOldAnimatedArtwork,
            options.UpgradeLowResolution,
            minResolution,
            ResolveProfileCoverResolution(configRoot, settings, Math.Max(minResolution, 1200)),
            enabledSources,
            ReadBool(coverMaintenance, "useShazamForUntaggedFiles") == true,
            settings);

        return await _coverMaintenanceService.PlanAsync(filePath, request, cancellationToken);
    }

    internal static bool ShouldSkipCoverMaintenanceForMissingStillArtworkSource(
        bool replaceMissingEmbedded,
        bool syncExternalCovers,
        bool upgradeLowResolution,
        int enabledSourceCount)
        => (replaceMissingEmbedded || syncExternalCovers || upgradeLowResolution)
           && enabledSourceCount == 0;

    private sealed record SidecarAlbumRepresentative(string FilePath, long TrackId, string? Title, string? Artist);

    private async Task<IReadOnlyDictionary<string, SidecarAlbumRepresentative>> ResolveAlbumRepresentativeTracksAsync(
        IReadOnlyList<string> albumRepresentatives,
        CancellationToken cancellationToken)
    {
        var representatives = new Dictionary<string, SidecarAlbumRepresentative>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var trackIdsByPath = await _libraryRepository.GetTrackIdsByFilePathsAsync(
                albumRepresentatives,
                cancellationToken);
            foreach (var path in albumRepresentatives)
            {
                var directory = Path.GetDirectoryName(path) ?? string.Empty;
                if (representatives.ContainsKey(directory))
                {
                    continue;
                }

                var trackId = trackIdsByPath.TryGetValue(path, out var resolved) ? resolved : 0;
                string? title = null;
                string? artist = null;
                if (trackId > 0)
                {
                    try
                    {
                        var identity = await _libraryRepository.GetLocalTrackIdentityAsync(trackId, cancellationToken);
                        if (identity != null)
                        {
                            title = identity.Title;
                            artist = identity.Artist;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Identity enrichment is best-effort; artwork reporting proceeds.
                    }
                }

                representatives[directory] = new SidecarAlbumRepresentative(path, trackId, title, artist);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Track attribution is best-effort; fall back to file-level reporting.
        }

        return representatives;
    }

    private static SidecarAlbumRepresentative? ResolveSidecarCoverRepresentative(
        IReadOnlyDictionary<string, SidecarAlbumRepresentative> representativeTracks,
        string albumDirectory,
        string? representativeFilePath)
    {
        if (representativeTracks.TryGetValue(albumDirectory, out var representative))
        {
            return representative;
        }

        if (string.IsNullOrWhiteSpace(representativeFilePath))
        {
            return null;
        }

        representativeTracks.TryGetValue(
            Path.GetDirectoryName(representativeFilePath) ?? string.Empty,
            out representative);
        return representative;
    }

    private async Task<EnhancementWorkflowOutcome> RunConfiguredQualityChecksAsync(
        AutoTagJob job,
        string rootPath,
        JsonObject enhancementRoot,
        IReadOnlyList<FolderDto> enabledFolders,
        string configPath,
        CancellationToken cancellationToken)
    {
        if (enhancementRoot["qualityChecks"] is not JsonObject qualityChecks)
        {
            return EnhancementWorkflowOutcome.Skipped("quality checks are not configured.");
        }

        var options = BuildQualityCheckOptions(qualityChecks);
        if (!options.ShouldRunAnyWorkflow)
        {
            return EnhancementWorkflowOutcome.Skipped("no quality check actions are enabled.");
        }

        var scopedFolders = ResolveScopedFolders(rootPath, qualityChecks, enabledFolders);
        if (scopedFolders.Count == 0)
        {
            AppendLog(job, "enhancement workflow: quality checks skipped (no eligible library folders in scope).");
            return EnhancementWorkflowOutcome.Skipped("no eligible library folders in scope.");
        }

        var scopedFolderIds = scopedFolders
            .Select(folder => folder.Id)
            .Distinct()
            .ToList();

        PublishEnhancementPhaseHeartbeat(
            job,
            AutoTagLiterals.EnhancementFeatureQualityChecks,
            $"quality checks starting ({scopedFolderIds.Count} folder scope(s)).");
        AppendLog(
            job,
            $"enhancement workflow: quality checks per-stage counts: found={job.EnhancementFoundCount} "
            + $"gap-filled={job.EnhancementGapFilledCount} sidecarred={job.EnhancementSidecarredCount} "
            + $"tidied={job.EnhancementTidiedCount}.");
        await ReportMissingCoreMetadataAuditIfRequestedAsync(job, options, scopedFolderIds, cancellationToken);
        await RunFolderTagAlignmentIfRequestedAsync(job, configPath, options, scopedFolders, cancellationToken);
        await RunDuplicateCheckIfRequestedAsync(job, options, scopedFolders, cancellationToken);
        if (await RunQualityScannerIfRequestedAsync(job, qualityChecks, options, scopedFolderIds, cancellationToken))
        {
            return EnhancementWorkflowOutcome.Completed(
                $"staged {job.EnhancementDownloadItemCount} {job.EnhancementDownloadOperation} item(s); Enhancement stopped at the download batch boundary.");
        }
        return EnhancementWorkflowOutcome.Completed($"processed {scopedFolderIds.Count} folder scope(s).");
    }

    private async Task RunLyricsRefreshForBatchAsync(
        AutoTagJob job,
        IReadOnlyList<long> targetTrackIds,
        SidecarLyricsOptions options,
        CancellationToken cancellationToken,
        bool suppressFetchActivity = false,
        Func<CancellationToken, ValueTask>? onWritePhaseStarted = null,
        Action<LyricsRefreshTrackResult>? onTrackResult = null,
        Func<LyricsResolutionProgress, CancellationToken, ValueTask>? onLookupProgress = null)
    {
        var batchCount = targetTrackIds.Count == 0
            ? 0
            : (int)Math.Ceiling(targetTrackIds.Count / (double)EnhancementBatchSize);
        var processed = 0;
        for (var batchIndex = 0; batchIndex < batchCount; batchIndex++)
        {
            var batch = targetTrackIds
                .Skip(batchIndex * EnhancementBatchSize)
                .Take(EnhancementBatchSize)
                .ToList();
            for (var itemIndex = 0; itemIndex < batch.Count; itemIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var trackId = batch[itemIndex];

                // Resolve the track's real identity once so the sidecar
                // progress cards show the actual title/artist (and cover
                // fallback path) instead of a bare "track {id}" placeholder.
                string? trackFilePath = null;
                string? sourceTitle = null;
                string? sourceArtist = null;
                try
                {
                    trackFilePath = await _libraryRepository.GetTrackPrimaryFilePathAsync(trackId, cancellationToken);
                    var identity = await _libraryRepository.GetLocalTrackIdentityAsync(trackId, cancellationToken);
                    if (identity != null)
                    {
                        sourceTitle = identity.Title;
                        sourceArtist = identity.Artist;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Identity enrichment is best-effort; refresh proceeds.
                }

                var refreshOptions = BuildLyricsRefreshOptions(options);
                var refreshPlan = await _lyricsRefreshQueueService.PlanTrackRefreshAsync(
                    trackId,
                    refreshOptions,
                    cancellationToken);
                LyricsRefreshTrackResult result;
                if (!suppressFetchActivity && refreshPlan.ShouldFetchLyrics)
                {
                    RecordEnhancementItemStatus(
                        job,
                        AutoTagLiterals.EnhancementFeatureSidecars,
                        refreshPlan.FilePath ?? trackFilePath ?? $"track {trackId}",
                        AutoTagLiterals.TaggingStatus,
                        SidecarFetchActivity.Describe(new SidecarFetchWork(false, false, false, true)),
                        processed + 1,
                        targetTrackIds.Count,
                        batchIndex + 1,
                        batchCount,
                        itemIndex + 1,
                        batch.Count,
                        sourceTitle: sourceTitle,
                        sourceArtist: sourceArtist,
                        countOutcome: false,
                        trackId: trackId,
                        activityState: "fetchingSidecars");
                }
                try
                {
                    result = await _lyricsRefreshQueueService.RefreshTrackNowAsync(
                        trackId,
                        refreshOptions,
                        cancellationToken,
                        onWritePhaseStarted,
                        onLookupProgress);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result = LyricsRefreshTrackResult.Skipped(trackId, null, ex.Message);
                }

                onTrackResult?.Invoke(result);
                processed++;
                if (!suppressFetchActivity)
                {
                    RecordEnhancementItemStatus(
                        job,
                        AutoTagLiterals.EnhancementFeatureSidecars,
                        result.FilePath ?? trackFilePath ?? $"track {trackId}",
                        result.Success ? AutoTagLiterals.OkStatus : AutoTagLiterals.SkippedStatus,
                        result.Message,
                        processed,
                        targetTrackIds.Count,
                        batchIndex + 1,
                        batchCount,
                        itemIndex + 1,
                        batch.Count,
                        result,
                        sourceTitle: sourceTitle,
                        sourceArtist: sourceArtist);
                }
            }

        }

        AppendLog(job, $"enhancement batch: sidecars lyrics lookup completed ({targetTrackIds.Count} track(s)).");
    }

    private static QualityCheckOptions BuildQualityCheckOptions(JsonObject qualityChecks)
    {
        var flagDuplicates = ReadBool(qualityChecks, "flagDuplicates") == true;
        var flagMissingTags = ReadBool(qualityChecks, "flagMissingTags") == true;
        var flagMismatchedMetadata = ReadBool(qualityChecks, "flagMismatchedMetadata") == true;
        var queueAtmosAlternatives = ReadBool(qualityChecks, "queueAtmosAlternatives") == true;
        var queueTechnicalProfileUpgrades = ReadBool(qualityChecks, "queueTechnicalProfileUpgrades") == true;
        var technicalProfiles = ReadStringList(qualityChecks, "technicalProfiles")
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var runQualityUpgradeStage = queueTechnicalProfileUpgrades;
        var runQualityScanner = queueAtmosAlternatives || queueTechnicalProfileUpgrades;
        return new QualityCheckOptions(
            FlagMissingTags: flagMissingTags,
            FlagMismatchedMetadata: flagMismatchedMetadata,
            FlagDuplicates: flagDuplicates,
            UseDuplicatesFolder: ReadBool(qualityChecks, "useDuplicatesFolder") != false,
            UseShazamForDedupe: ReadBool(qualityChecks, "useShazamForDedupe") == true,
            DuplicatesFolderName: qualityChecks["duplicatesFolderName"]?.GetValue<string>(),
            QueueAtmosAlternatives: queueAtmosAlternatives,
            QueueTechnicalProfileUpgrades: queueTechnicalProfileUpgrades,
            RunQualityUpgradeStage: runQualityUpgradeStage,
            RunQualityScanner: runQualityScanner,
            TechnicalProfiles: technicalProfiles);
    }

    private static SidecarLyricsOptions BuildSidecarLyricsOptions(JsonObject enhancementRoot)
    {
        var sidecars = enhancementRoot["sidecars"] as JsonObject ?? new JsonObject();
        var removeLineSyncedTtml = ReadBool(sidecars, "removeLineSyncedTtml") == true;
        var rewriteLineSyncedTtml = ReadBool(sidecars, "rewriteLineSyncedTtml") == true;

        // Conflicting sidecar toggles are mutually exclusive. Canonicalization keeps
        // Rewrite and drops Remove; do the same here if both are still stored.
        if (removeLineSyncedTtml && rewriteLineSyncedTtml)
        {
            removeLineSyncedTtml = false;
        }

        return new SidecarLyricsOptions(
            QueueLyricsRefresh: ReadBool(sidecars, "queueLyricsRefresh") == true,
            RemoveLineSyncedTtml: removeLineSyncedTtml,
            RewriteLineSyncedTtml: rewriteLineSyncedTtml);
    }

    private static LyricsRefreshOptions BuildLyricsRefreshOptions(SidecarLyricsOptions options)
    {
        return new LyricsRefreshOptions(
            RefreshLyrics: options.QueueLyricsRefresh,
            RemoveLineSyncedTtml: options.RemoveLineSyncedTtml,
            RewriteLineSyncedTtml: options.RewriteLineSyncedTtml);
    }

    private async Task ReportMissingCoreMetadataAuditIfRequestedAsync(
        AutoTagJob job,
        QualityCheckOptions options,
        List<long> scopedFolderIds,
        CancellationToken cancellationToken)
    {
        if (!options.FlagMissingTags)
        {
            return;
        }

        var missingFiles = await _libraryRepository.GetMissingCoreMetadataFilesAsync(scopedFolderIds, cancellationToken);
        var (repairableFiles, unofficialCount) = await PartitionUnofficialMashupsAsync(missingFiles, IsMashupCandidateIdentifiedAsync, cancellationToken);
        var missingFieldSummary = repairableFiles
            .SelectMany(file => file.MissingFields)
            .GroupBy(field => field, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => $"{group.Key}={group.Count()}")
            .ToList();
        var summary = missingFieldSummary.Count == 0
            ? "none"
            : string.Join(", ", missingFieldSummary);
        AppendLog(job,
            $"enhancement workflow: missing core metadata DB audit finished (files={repairableFiles.Count}, unofficial={unofficialCount}, fields={summary}).");
    }

    private static long? ResolveAtmosDestinationFolderId(JsonObject qualityChecks)
        => qualityChecks["atmosDestinationFolderId"] is JsonValue value
           && value.TryGetValue<long>(out var folderId)
           && folderId > 0
            ? folderId
            : null;

    private async Task<bool> RunQualityScannerIfRequestedAsync(
        AutoTagJob job,
        JsonObject qualityChecks,
        QualityCheckOptions options,
        List<long> scopedFolderIds,
        CancellationToken cancellationToken)
    {
        if (!options.RunQualityScanner)
        {
            return false;
        }

        // The run's Atmos destination: the profile's picker when the user chose one, with the
        // global multi-quality destination staying as the fallback.
        var atmosDestinationFolderId = ResolveAtmosDestinationFolderId(qualityChecks);

        if (options.QueueTechnicalProfileUpgrades
            && await RunQualityScannerPassAsync(
                job,
                qualityChecks,
                scopedFolderIds,
                runQualityUpgradeStage: true,
                queueAtmosAlternatives: false,
                options.TechnicalProfiles,
                "technical-quality-upgrade",
                cancellationToken))
        {
            return true;
        }

        if (options.QueueAtmosAlternatives
            && await RunQualityScannerPassAsync(
                job,
                qualityChecks,
                scopedFolderIds,
                runQualityUpgradeStage: false,
                queueAtmosAlternatives: true,
                technicalProfiles: Array.Empty<string>(),
                "atmos-alternatives",
                cancellationToken,
                atmosDestinationFolderId: atmosDestinationFolderId))
        {
            return true;
        }

        return false;
    }

    private async Task<bool> RunQualityScannerPassAsync(
        AutoTagJob job,
        JsonObject qualityChecks,
        List<long> scopedFolderIds,
        bool runQualityUpgradeStage,
        bool queueAtmosAlternatives,
        IReadOnlyList<string> technicalProfiles,
        string phase,
        CancellationToken cancellationToken,
        IReadOnlyCollection<long>? targetTrackIds = null,
        long? atmosDestinationFolderId = null)
    {
        var tracks = await _libraryRepository.GetQualityScanTracksAsync(
            "all",
            scopedFolderIds.Count == 1 ? scopedFolderIds[0] : null,
            minFormat: null,
            minBitDepth: null,
            minSampleRateHz: null,
            cancellationToken);
        tracks = FilterTracksByScopedFolders(tracks, scopedFolderIds);
        if (targetTrackIds is { Count: > 0 })
        {
            var selectedTrackIds = targetTrackIds.ToHashSet();
            tracks = tracks
                .Where(track => selectedTrackIds.Contains(track.TrackId))
                .ToList();
        }
        if (technicalProfiles.Count > 0)
        {
            var selectedProfiles = technicalProfiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
            tracks = tracks
                .Where(track => selectedProfiles.Contains(QualityScanTrackFormatter.FormatTechnicalProfile(track)))
                .ToList();
        }

        var orderedTracks = tracks
            .GroupBy(track => track.TrackId)
            .Select(group => group.First())
            .OrderBy(track => ArtistOrderKey.ResolveMainArtistKey([track.ArtistName], null), StringComparer.Ordinal)
            .ThenBy(track => track.AlbumTitle, StringComparer.OrdinalIgnoreCase)
            .ThenBy(track => track.DiscNumber ?? 1)
            .ThenBy(track => track.TrackNumber ?? int.MaxValue)
            .ThenBy(track => track.TrackId)
            .ToList();
        if (orderedTracks.Count == 0)
        {
            return false;
        }

        var batchId = Guid.NewGuid().ToString("N");
        job.EnhancementDownloadBatchId = batchId;
        job.EnhancementDownloadOperation = phase;
        job.EnhancementDownloadItemCount = 0;
        SetEnhancementPhase(job, phase, 0, orderedTracks.Count, 1, 1, 0, EnhancementBatchSize);
        var runTask = _qualityScannerService.StartAndWaitAsync(
            new QualityScannerStartRequest
            {
                Scope = "all",
                FolderId = scopedFolderIds.Count == 1 ? scopedFolderIds[0] : null,
                RunQualityUpgradeStage = runQualityUpgradeStage,
                QueueAtmosAlternatives = queueAtmosAlternatives,
                AtmosDestinationFolderId = atmosDestinationFolderId,
                CooldownMinutes = ReadOptionalInt(qualityChecks, "cooldownMinutes"),
                Trigger = "enhancement",
                MarkAutomationWindow = false,
                TechnicalProfiles = technicalProfiles,
                FolderIds = scopedFolderIds,
                TargetTrackIds = orderedTracks.Select(track => track.TrackId).ToList(),
                EnhancementBatchId = batchId,
                EnhancementOperation = phase,
                EnhancementAdmissionLimit = EnhancementBatchSize,
                EnhancementDuplicatesFolderName = qualityChecks["duplicatesFolderName"]?.GetValue<string>()
            },
            cancellationToken);
        while (!runTask.IsCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = _qualityScannerService.GetState();
            SetEnhancementPhase(
                job,
                phase,
                Math.Clamp(state.Processed, 0, orderedTracks.Count),
                orderedTracks.Count,
                1,
                1,
                Math.Clamp(state.Processed, 0, orderedTracks.Count),
                EnhancementBatchSize);
            await Task.Delay(250, cancellationToken);
        }

        if (!await runTask)
        {
            throw new InvalidOperationException("Quality scanner is already running and could not execute this enhancement section.");
        }

        var finalState = _qualityScannerService.GetState();
        var queuedCount = runQualityUpgradeStage ? finalState.UpgradesQueued : finalState.AtmosQueued;
        if (queuedCount <= 0)
        {
            job.EnhancementDownloadBatchId = null;
            job.EnhancementDownloadOperation = null;
            AppendLog(job, $"enhancement workflow: {phase} finished without an admitted download.");
            return false;
        }

        job.EnhancementDownloadItemCount = queuedCount;
        AppendLog(job, $"enhancement workflow: staged {queuedCount} held item(s) for {phase} batch {batchId}.");
        return true;
    }

    private async Task RunFolderTagAlignmentIfRequestedAsync(
        AutoTagJob job,
        string configPath,
        QualityCheckOptions options,
        IReadOnlyList<FolderDto> scopedFolders,
        CancellationToken cancellationToken)
    {
        if (!options.FlagMismatchedMetadata)
        {
            return;
        }

        AppendLog(
            job,
            "enhancement workflow: mismatched folder/tag scan recorded; path alignment is deferred to folder uniformity.");
    }

    private async Task RunDuplicateCheckIfRequestedAsync(
        AutoTagJob job,
        QualityCheckOptions options,
        IReadOnlyList<FolderDto> scopedFolders,
        CancellationToken cancellationToken)
    {
        if (!options.FlagDuplicates)
        {
            return;
        }

        AppendLog(
            job,
            $"enhancement workflow: duplicate check starting (folders={scopedFolders.Count}, shazam={options.UseShazamForDedupe}).");
        var duplicateOptions = new DuplicateCleanerOptions
        {
            UseDuplicatesFolder = options.UseDuplicatesFolder,
            DuplicatesFolderName = options.DuplicatesFolderName ?? DuplicateCleanerService.DuplicatesFolderName,
            UseShazamForIdentity = options.UseShazamForDedupe
        };
        var duplicateResult = await _duplicateCleanerService.ScanAsync(scopedFolders, duplicateOptions, cancellationToken);
        AppendLog(job,
            $"enhancement workflow: duplicate check finished (scanned={duplicateResult.FilesScanned}, found={duplicateResult.DuplicatesFound}, moved={duplicateResult.Deleted}, folder={duplicateResult.DuplicatesFolderName}).");
    }

    private async Task RunLyricsRefreshIfRequestedAsync(
        AutoTagJob job,
        SidecarLyricsOptions options,
        List<long> scopedFolderIds,
        CancellationToken cancellationToken)
    {
        if (!options.ShouldRun)
        {
            return;
        }

        var manifest = LoadEnhancementRunManifest(job);
        if (manifest is { Items.Count: > 0 })
        {
            var manifestTrackIds = manifest.TrackIds;
            var skippedUnindexed = manifest.Items.Count(item => item.TrackId is not > 0);
            if (skippedUnindexed > 0)
            {
                AppendLog(job, $"enhancement stage skip: lyrics, {skippedUnindexed} items have no track id");
            }

            if (manifestTrackIds.Count > 0)
            {
                await RunLyricsRefreshForBatchAsync(job, manifestTrackIds, options, cancellationToken);
                return;
            }
        }

        var tracks = await _libraryRepository.GetQualityScanTracksAsync(
            "all",
            scopedFolderIds.Count == 1 ? scopedFolderIds[0] : null,
            minFormat: null,
            minBitDepth: null,
            minSampleRateHz: null,
            cancellationToken);

        tracks = FilterTracksByScopedFolders(tracks, scopedFolderIds);
        var uniqueTracks = tracks
            .GroupBy(track => track.TrackId)
            .Select(group => group.First())
            .ToList();
        // Enhancement runs are alphabetical by main artist: order the albums (and
        // their tracks) by main artist before the album-boundary batching.
        uniqueTracks.Sort(CompareQualityScanTracksByArtist);
        var batches = BuildAlbumBoundaryBatches(
            uniqueTracks,
            static track => track.AudioFilePath);
        var batchCount = batches.Count;
        var processedTotal = 0;
        for (var batchIndex = 0; batchIndex < batchCount; batchIndex++)
        {
            var batch = batches[batchIndex];
            for (var itemIndex = 0; itemIndex < batch.Count; itemIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var track = batch[itemIndex];
                LyricsRefreshTrackResult result;
                try
                {
                    result = await _lyricsRefreshQueueService.RefreshTrackNowAsync(
                        track.TrackId,
                        BuildLyricsRefreshOptions(options),
                        cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result = LyricsRefreshTrackResult.Skipped(track.TrackId, null, ex.Message);
                }

                var processed = ++processedTotal;
                RecordEnhancementItemStatus(
                    job,
                    AutoTagLiterals.EnhancementFeatureSidecars,
                    result.FilePath ?? $"{track.ArtistName} - {track.Title}",
                    result.Success ? AutoTagLiterals.OkStatus : AutoTagLiterals.SkippedStatus,
                    result.Message,
                    processed,
                    uniqueTracks.Count,
                    batchIndex + 1,
                    batchCount,
                    itemIndex + 1,
                    batch.Count,
                    result);
            }

        }
        AppendLog(job, $"enhancement workflow: lyrics refresh completed ({uniqueTracks.Count} track(s)).");
    }

    private DeezSpoTagSettings BuildEnhancementLyricsSettings(JsonObject configRoot)
    {
        var settings = _settingsService.LoadSettings();
        var technical = TryReadTechnicalSettings(configRoot);
        if (technical != null)
        {
            TechnicalLyricsSettingsApplier.Apply(settings, technical);
        }

        return settings;
    }

    private static void ApplyProfileArtworkExtras(JsonObject configRoot, DeezSpoTagSettings settings)
        => CoverMaintenanceProfilePreferences.ApplyToSettings(configRoot, settings);

    private static int CompareQualityScanTracksByArtist(QualityScanTrackDto left, QualityScanTrackDto right)
    {
        var artistComparison = string.Compare(
            ArtistOrderKey.ResolveMainArtistKey([left.ArtistName], null),
            ArtistOrderKey.ResolveMainArtistKey([right.ArtistName], null),
            StringComparison.Ordinal);
        if (artistComparison != 0)
        {
            return artistComparison;
        }

        var albumComparison = string.Compare(left.AlbumTitle, right.AlbumTitle, StringComparison.OrdinalIgnoreCase);
        if (albumComparison != 0)
        {
            return albumComparison;
        }

        return (left.TrackNumber ?? int.MaxValue).CompareTo(right.TrackNumber ?? int.MaxValue);
    }

    internal static List<List<T>> BuildAlbumBoundaryBatches<T>(
        IReadOnlyList<T> items,
        Func<T, string?> pathSelector)
    {
        var orderedAlbumGroups = items
            .Select((item, index) => new
            {
                Item = item,
                Index = index,
                AlbumDirectory = ResolveAlbumBatchDirectory(pathSelector(item), index)
            })
            .GroupBy(value => value.AlbumDirectory, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Min(value => value.Index))
            .Select(group => group.OrderBy(value => value.Index).Select(value => value.Item).ToList())
            .ToList();
        var batches = new List<List<T>>();
        var current = new List<T>();
        foreach (var album in orderedAlbumGroups)
        {
            if (current.Count >= EnhancementBatchSize)
            {
                batches.Add(current);
                current = new List<T>();
            }

            current.AddRange(album);
            if (current.Count >= EnhancementBatchSize)
            {
                batches.Add(current);
                current = new List<T>();
            }
        }

        if (current.Count > 0)
        {
            batches.Add(current);
        }

        return batches;
    }

    private static string ResolveAlbumBatchDirectory(string? path, int index)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return $"__missing_path_{index}";
        }

        var directory = Path.GetDirectoryName(path);
        return string.IsNullOrWhiteSpace(directory)
            ? $"__missing_directory_{index}"
            : Path.GetFullPath(directory);
    }

    private static IReadOnlyCollection<CoverSourceName> ResolveProfileCoverSources(DeezSpoTagSettings settings)
    {
        var sources = new List<CoverSourceName>();
        foreach (var source in (settings.ArtworkFallbackOrder ?? string.Empty)
                     .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     .Select(raw => raw.Trim().ToLowerInvariant() switch
                     {
                         "apple" or "applemusic" or "itunes" => (CoverSourceName?)CoverSourceName.Itunes,
                         "deezer" => CoverSourceName.Deezer,
                         "discogs" => CoverSourceName.Discogs,
                         "lastfm" or "last.fm" => CoverSourceName.LastFm,
                         "coverartarchive" => CoverSourceName.CoverArtArchive,
                         _ => null
                     }))
        {
            if (source.HasValue && !sources.Contains(source.Value))
            {
                sources.Add(source.Value);
            }
            if (!settings.ArtworkFallbackEnabled)
            {
                break;
            }
        }

        return sources;
    }

    private static int ResolveProfileCoverResolution(
        JsonObject configRoot,
        DeezSpoTagSettings settings,
        int fallback)
    {
        if (configRoot[AutoTagLiterals.CustomKey] is not JsonObject custom)
        {
            return fallback;
        }

        foreach (var aliases in (settings.ArtworkFallbackOrder ?? string.Empty)
                     .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     .Select(raw => raw.Trim().ToLowerInvariant() switch
                     {
                         "apple" or "applemusic" => new[] { "itunes", "applemusic" },
                         _ => new[] { raw.Trim().ToLowerInvariant() }
                     }))
        {
            foreach (var alias in aliases)
            {
                if (custom[alias] is not JsonObject platform
                    || platform["art_resolution"] is not JsonValue resolutionNode)
                {
                    continue;
                }

                if (resolutionNode.TryGetValue<int>(out var resolution))
                {
                    return Math.Clamp(resolution, 300, 5000);
                }
                if (resolutionNode.TryGetValue<string>(out var rawResolution)
                    && int.TryParse(rawResolution, out resolution))
                {
                    return Math.Clamp(resolution, 300, 5000);
                }
            }
        }

        return fallback;
    }

    private TechnicalTagSettings? TryReadTechnicalSettings(JsonObject? configRoot)
    {
        if (configRoot == null
            || configRoot["technical"] is not JsonObject technicalNode)
        {
            return null;
        }

        try
        {
            return technicalNode.Deserialize<TechnicalTagSettings>(_jsonOptions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to parse technical settings from enhancement config root.");
            return null;
        }
    }

    private static IReadOnlyList<QualityScanTrackDto> FilterTracksByScopedFolders(
        IReadOnlyList<QualityScanTrackDto> tracks,
        List<long> scopedFolderIds)
    {
        if (scopedFolderIds.Count <= 1)
        {
            return tracks;
        }

        var allowed = scopedFolderIds.ToHashSet();
        return tracks
            .Where(track => track.DestinationFolderId.HasValue && allowed.Contains(track.DestinationFolderId.Value))
            .ToList();
    }

    private async Task<IReadOnlyList<FolderDto>> ResolveEnabledMusicFoldersAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<FolderDto> folders;
        try
        {
            folders = _libraryRepository.IsConfigured
                ? await _libraryRepository.GetFoldersAsync(cancellationToken)
                : await _activityLog.GetFoldersAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            folders = await _activityLog.GetFoldersAsync();
        }

        return folders
            .Where(folder => folder.Enabled
                && !string.IsNullOrWhiteSpace(folder.RootPath)
                && IsMusicCapableFolder(folder))
            .ToList();
    }

    private static List<FolderDto> ResolveScopedFolders(
        string rootPath,
        JsonObject workflowOptions,
        IReadOnlyList<FolderDto> enabledFolders)
    {
        var requestedIds = ParseFolderIds(workflowOptions, "folderIds");
        if (requestedIds.Count > 0)
        {
            var requested = requestedIds.ToHashSet();
            return enabledFolders
                .Where(folder => requested.Contains(folder.Id))
                .ToList();
        }

        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return new List<FolderDto>();
        }

        return enabledFolders
            .Where(folder => PathsOverlap(rootPath, folder.RootPath))
            .ToList();
    }

    private static List<string> ResolveRootPathsForWorkflow(
        string rootPath,
        JsonObject workflowOptions,
        IReadOnlyList<FolderDto> enabledFolders)
    {
        var scopedFolders = ResolveScopedFolders(rootPath, workflowOptions, enabledFolders);
        if (scopedFolders.Count > 0)
        {
            return scopedFolders
                .Select(folder => folder.RootPath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(Path.GetFullPath)
                .ToList();
        }

        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return new List<string>();
        }

        var normalizedRoot = Path.GetFullPath(rootPath);
        return Directory.Exists(normalizedRoot)
            ? new List<string> { normalizedRoot }
            : new List<string>();
    }

    private sealed record CoverMaintenanceOptions(
        bool ReplaceMissingEmbedded,
        bool SyncExternalCovers,
        bool QueueAnimatedArtwork,
        bool RenameExistingAnimatedArtwork,
        bool OverwriteExistingAnimatedArtwork,
        bool RemoveOldAnimatedArtwork,
        bool UpgradeLowResolution)
    {
        public static bool TryRead(JsonObject enhancementRoot, out CoverMaintenanceOptions? options)
        {
            options = null;
            if (!EnhancementWorkflowSelection.HasExplicitCoverActions(enhancementRoot)
                || enhancementRoot["coverMaintenance"] is not JsonObject maintenance)
            {
                return false;
            }
            // The stored keys are the legacy cover-maintenance setting names; anything else
            // silently disables the action it was meant to enable.
            var rename = ReadBool(maintenance, "renameExistingAnimatedArtwork") == true;
            var overwrite = ReadBool(maintenance, "overwriteExistingAnimatedArtwork") == true;
            if (rename && overwrite)
            {
                rename = false;
                overwrite = false;
            }
            options = new CoverMaintenanceOptions(
                ReadBool(maintenance, "replaceMissingEmbeddedCovers") == true,
                ReadBool(maintenance, "syncExternalCovers") == true,
                ReadBool(maintenance, "queueAnimatedArtwork") == true,
                rename,
                overwrite,
                ReadBool(maintenance, "removeOldAnimatedArtwork") == true,
                ReadBool(maintenance, "upgradeLowResolutionCovers") == true);
            return options.ReplaceMissingEmbedded || options.SyncExternalCovers || options.QueueAnimatedArtwork
                || options.RenameExistingAnimatedArtwork || options.OverwriteExistingAnimatedArtwork
                || options.RemoveOldAnimatedArtwork || options.UpgradeLowResolution;
        }
    }
}
