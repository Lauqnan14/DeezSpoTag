using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.Extensions.Logging;
using System.Text.Json.Nodes;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// Starts the merge-triggered, targeted AutoTag enhancement run after an
/// artist alias merge: affected files (resolved from the library DB by the
/// merge service) are grouped per AutoTag profile and each group becomes one
/// enhancement job whose config carries the exact targetFiles list, so only
/// files involving the merged artist are processed.
/// </summary>
public sealed class AutoTagAliasEnhancementLauncher
{
    private static readonly IReadOnlyList<string> RequiredMergeFeatures = new[]
    {
        EnhancementWorkflowSelection.GapFill,
        EnhancementWorkflowSelection.FolderUniformity
    };

    private readonly LibraryRepository _libraryRepository;
    private readonly LibraryConfigStore _libraryConfigStore;
    private readonly AutoTagProfileResolutionService _profileResolutionService;
    private readonly AutoTagConfigBuilder _autoTagConfigBuilder;
    private readonly AutoTagService _autoTagService;
    private readonly ILogger<AutoTagAliasEnhancementLauncher> _logger;

    public AutoTagAliasEnhancementLauncher(
        LibraryRepository libraryRepository,
        LibraryConfigStore libraryConfigStore,
        AutoTagProfileResolutionService profileResolutionService,
        AutoTagConfigBuilder autoTagConfigBuilder,
        AutoTagService autoTagService,
        ILogger<AutoTagAliasEnhancementLauncher> logger)
    {
        _libraryRepository = libraryRepository;
        _libraryConfigStore = libraryConfigStore;
        _profileResolutionService = profileResolutionService;
        _autoTagConfigBuilder = autoTagConfigBuilder;
        _autoTagService = autoTagService;
        _logger = logger;
    }

    /// <summary>Starts one enhancement job per affected profile. Returns started job ids.</summary>
    public Task<IReadOnlyList<string>> StartForFilesAsync(
        IReadOnlyList<string> affectedFilePaths,
        CancellationToken cancellationToken, ICollection<string>? errors = null)
        => StartCoreAsync(
            affectedFilePaths,
            AutoTagLiterals.RunIntentAliasMerge,
            preserveAlbumTitle: null,
            preserveAlbumArtist: null,
            cancellationToken,
            errors);

    /// <summary>
    /// Starts the targeted enhancement after a manual album-edition merge. The runner is
    /// told to keep the winner's album identity so gap filling cannot undo the user's
    /// choice; folder uniformity still runs in batch scope on the exact affected files.
    /// </summary>
    public Task<IReadOnlyList<string>> StartForAlbumMergeAsync(
        IReadOnlyList<string> affectedFilePaths,
        string preserveAlbumTitle,
        string? preserveAlbumArtist,
        CancellationToken cancellationToken, ICollection<string>? errors = null)
        => StartCoreAsync(
            affectedFilePaths,
            AutoTagLiterals.RunIntentAlbumMerge,
            preserveAlbumTitle,
            preserveAlbumArtist,
            cancellationToken,
            errors);

    private async Task<IReadOnlyList<string>> StartCoreAsync(
        IReadOnlyList<string> affectedFilePaths,
        string runIntent,
        string? preserveAlbumTitle,
        string? preserveAlbumArtist,
        CancellationToken cancellationToken, ICollection<string>? errors = null)
    {
        var requestedPaths = (affectedFilePaths ?? Array.Empty<string>())
            .Where(path => !string.IsNullOrWhiteSpace(path)).Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var path in requestedPaths.Where(path => !File.Exists(path)))
            errors?.Add($"Tagging not submitted: file does not exist: {path}");
        var existingPaths = requestedPaths.Where(File.Exists).ToList();
        if (existingPaths.Count == 0)
        {
            return Array.Empty<string>();
        }

        var folders = await AutoTagFolderScopeHelper.ResolveLibraryFoldersAsync(
            _libraryRepository,
            _libraryConfigStore,
            cancellationToken);
        var enabledFolders = folders
            .Where(folder => folder.Enabled
                && !string.IsNullOrWhiteSpace(folder.RootPath)
                && LibraryFolderPathSafety.IsMusicFolder(folder))
            .ToList();
        if (enabledFolders.Count == 0)
        {
            errors?.Add("Tagging not submitted: no enabled music library folders.");
            _logger.LogWarning("Alias merge enhancement skipped: no enabled music library folders.");
            return Array.Empty<string>();
        }

        // Map each affected file to its owning library folder.
        var filesByFolder = new Dictionary<long, List<string>>();
        foreach (var path in existingPaths)
        {
            var folder = enabledFolders.FirstOrDefault(folder =>
                AutoTagFolderScopeHelper.IsPathUnderRoot(path, folder.RootPath));
            if (folder == null)
            {
                errors?.Add($"Tagging not submitted: file outside enabled music folders: {path}");
                _logger.LogInformation(
                    "Alias merge enhancement: file {Path} is not under an enabled music folder; skipped.",
                    path);
                continue;
            }

            if (!filesByFolder.TryGetValue(folder.Id, out var list))
            {
                list = new List<string>();
                filesByFolder[folder.Id] = list;
            }

            list.Add(path);
        }

        if (filesByFolder.Count == 0)
        {
            return Array.Empty<string>();
        }

        var profileState = await _profileResolutionService.LoadNormalizedStateAsync(
            includeFolders: true,
            cancellationToken);

        var jobIds = new List<string>();
        // One job per library folder: files of an alias live in one library and
        // are maintained in that library — jobs never span library roots, so
        // nothing can criss-cross between libraries.
        var jobGroups = new List<(
            DeezSpoTag.Core.Models.Settings.TaggingProfile Profile,
            long FolderId,
            string FolderName,
            string RootPath,
            List<string> TargetFiles)>();
        foreach (var folderId in filesByFolder.Keys)
        {
            var folder = enabledFolders.First(candidate => candidate.Id == folderId);
            var profile = AutoTagProfileResolutionService.ResolveFolderProfile(
                profileState,
                folder.Id,
                folder.AutoTagProfileId);
            if (profile == null)
            {
                errors?.Add($"Tagging not submitted: no AutoTag profile for folder {folder.DisplayName}.");
                _logger.LogWarning(
                    "Alias merge enhancement: folder {FolderId} ({FolderName}) has no resolvable AutoTag profile; its files were skipped.",
                    folder.Id,
                    folder.DisplayName);
                continue;
            }

            jobGroups.Add((
                profile,
                folder.Id,
                folder.DisplayName,
                Path.GetFullPath(folder.RootPath),
                filesByFolder[folderId]));
        }

        foreach (var (profile, folderId, folderName, rootPath, targetFiles) in jobGroups)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var profileConfigJson = _autoTagConfigBuilder.BuildConfigJson(profile);
                if (string.IsNullOrWhiteSpace(profileConfigJson))
                {
                    errors?.Add($"Tagging not submitted: empty configuration for folder {folderName}.");
                    _logger.LogWarning(
                        "Alias merge enhancement: folder {FolderId} ({FolderName}) profile has no AutoTag configuration; its files were skipped.",
                        folderId,
                        folderName);
                    continue;
                }

                var configNode = JsonNode.Parse(profileConfigJson) as JsonObject ?? new JsonObject();
                var features = RequiredMergeFeatures.ToList();
                if (EnhancementWorkflowSelection.IsSidecarsEnabledForFolder(configNode, folderId))
                {
                    features.Add(EnhancementWorkflowSelection.Sidecars);
                }

                EnhancementWorkflowSelection.ApplyFeatureSelection(
                    configNode,
                    features,
                    new[] { folderId },
                    targetFiles);
                if (string.Equals(runIntent, AutoTagLiterals.RunIntentAlbumMerge, StringComparison.Ordinal))
                {
                    // A manual album-edition merge is a reviewed override: fully enhance every
                    // participating file, overwriting all supported fields (including embedded
                    // artwork) from the kept edition's validated values. This is scoped to this
                    // job only - ordinary AutoTag profiles/settings are untouched. The old
                    // preserveAlbumIdentity branch could not repair stale IDs or guarantee
                    // numbering, so the reviewed target values are authoritative instead.
                    configNode[AutoTagLiterals.OverwriteKey] = true;
                    configNode["saveArtwork"] = true;
                    var allTags = new JsonArray();
                    foreach (var tagKey in LocalAutoTagRunner.AllSupportedTagKeys())
                    {
                        allTags.Add(tagKey);
                    }

                    configNode["tags"] = allTags;
                    configNode[AutoTagLiterals.OverwriteTagsKey] = new JsonArray(allTags.Select(static node => node?.DeepClone()).ToArray());
                    if (configNode[AutoTagLiterals.EnhancementStage] is JsonObject mergeEnhancement
                        && mergeEnhancement["folderUniformity"] is JsonObject mergeFolderUniformity)
                    {
                        // The merge preview already resolved overlaps with the user. Dedupe
                        // must not quarantine or overwrite the copies they chose to keep.
                        mergeFolderUniformity["runDedupe"] = false;
                        mergeFolderUniformity["keepBothOnUnresolvedConflicts"] = true;
                    }
                }

                configNode["path"] = rootPath;

                var job = await _autoTagService.StartJob(
                    rootPath,
                    configNode.ToJsonString(),
                    new AutoTagService.StartJobOptions(
                        // The merge is user-initiated in Settings; enhancement
                        // runs only accept manual/schedule triggers.
                        Trigger: AutoTagLiterals.ManualTrigger,
                        ProfileId: profile.Id,
                        ProfileName: profile.Name,
                        RunIntent: runIntent,
                        FolderStructureOverride: profile.FolderStructure));
                if (job == null)
                {
                    errors?.Add($"Tagging not submitted for folder {folderName}.");
                    _logger.LogWarning(
                        "Alias merge enhancement was not started for folder {FolderName}.",
                        folderName);
                    continue;
                }

                jobIds.Add(job.Id);
                _logger.LogInformation(
                    "Alias merge enhancement started: job {JobId} for folder {FolderName} (profile {Profile}) with {FileCount} target file(s).",
                    job.Id,
                    folderName,
                    profile.Name,
                    targetFiles.Count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors?.Add($"Tagging submission failed for folder {folderName}: {ex.Message}");
                _logger.LogWarning(
                    ex,
                    "Alias merge enhancement failed to start for profile {Profile}.",
                    profile.Name);
            }
        }

        return jobIds;
    }

    /// <summary>Deepest shared directory of the target files that sits under one of the scoped roots.</summary>
}
