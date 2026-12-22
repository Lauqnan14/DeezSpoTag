using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using System.Text.RegularExpressions;
using System.Linq;
using System.Collections.Generic;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Conversion;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TagLib;
using IOFile = System.IO.File;

namespace DeezSpoTag.Web.Services;

public sealed class AutoTagMoveSummary
{
    public int MovedCount { get; set; }
    public int SkippedCount { get; set; }
    public int FailedCount { get; set; }
    public List<string> DestinationRoots { get; set; } = new();
    public List<long> ChangedFolderIds { get; set; } = new();
    public List<string> ChangedFilePaths { get; set; } = new();
    public string? Error { get; set; }

    public void AddDestinationRoot(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return;
        }

        var normalized = DownloadPathResolver.NormalizeDisplayPath(rootPath);
        if (DestinationRoots.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        DestinationRoots.Add(normalized);
    }

    public void MarkChangedFolder(long folderId)
    {
        if (folderId <= 0 || ChangedFolderIds.Contains(folderId))
        {
            return;
        }

        ChangedFolderIds.Add(folderId);
    }

    public void MarkChangedFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        var normalized = DownloadPathResolver.NormalizeDisplayPath(filePath);
        if (ChangedFilePaths.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        ChangedFilePaths.Add(normalized);
    }

    public AutoTagMoveSummary Clone()
    {
        return new AutoTagMoveSummary
        {
            MovedCount = MovedCount,
            SkippedCount = SkippedCount,
            FailedCount = FailedCount,
            DestinationRoots = DestinationRoots.ToList(),
            ChangedFolderIds = ChangedFolderIds.ToList(),
            ChangedFilePaths = ChangedFilePaths.ToList(),
            Error = Error
        };
    }
}

public sealed class AutoTagDownloadMoveService
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly string[] WatchlistSourcePropertyNames = ["watchlistSource", "watchlist_source", "WatchlistSource"];
    private static readonly string[] WatchlistPlaylistIdPropertyNames = ["watchlistPlaylistId", "watchlist_playlist", "WatchlistPlaylistId"];
    private static readonly string[] SourceIdsWatchlistSourcePropertyNames = ["watchlist_source", "watchlistSource", "WatchlistSource"];
    private static readonly string[] SourceIdsWatchlistPlaylistIdPropertyNames = ["watchlist_playlist", "watchlistPlaylistId", "WatchlistPlaylistId"];
    private static readonly string[] ConversionBucketNames = ["Atmos", "Stereo"];
    private static readonly char[] GenreSeparators = [';', ',', '/'];

    private sealed record ResidualMoveContext(
        string RootPath,
        AutoTagOrganizerOptions Options,
        string OverwritePolicy,
        ConversionPlan ConversionPlan,
        IReadOnlyCollection<string> TaggedFiles,
        IReadOnlyCollection<string> FailedFiles);

    private sealed record PayloadSourceMaps(
        Dictionary<long, HashSet<string>> FilesByDestination,
        Dictionary<long, HashSet<string>> RootsByDestination,
        Dictionary<long, Dictionary<string, string?>> FileBucketsByDestination,
        Dictionary<long, Dictionary<string, string?>> RootBucketsByDestination,
        Dictionary<long, Dictionary<string, HashSet<string>>> FileOwnersByDestination,
        Dictionary<long, Dictionary<string, HashSet<string>>> RootOwnersByDestination);

    private sealed record DestinationMoveContext(
        string RootPath,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings Settings,
        string DestinationRoot,
        long DestinationKey,
        ConversionPlan ConversionPlan,
        Dictionary<string, string> Transitions,
        CancellationToken CancellationToken);

    private sealed record MoveFileContext(
        string SourceIo,
        string DestinationIo,
        string DestinationPath,
        string? DestinationDir);

    private sealed record RoutingMatchMetadata(
        string Artist,
        string Title,
        string Album,
        IReadOnlyList<string> Genres,
        bool? Explicit,
        string? ReleaseDate);

    private sealed record ResidualPaths(
        string RootIo,
        string SuccessIo,
        string? FailedIo);

    private sealed record ResidualOptions(
        AutoTagOrganizerOptions OrganizerOptions,
        string OverwritePolicy,
        IReadOnlyList<string> PreferredExtensions,
        ConversionPlan ConversionPlan);

    private sealed record ResidualClassification(
        IReadOnlySet<string> TaggedSet,
        IReadOnlySet<string> FailedSet,
        bool ExplicitResultSets);

    private sealed record ResidualRuntime(
        ResidualPaths Paths,
        ResidualOptions Options,
        ResidualClassification Classification,
        IReadOnlyList<string> Files);

    private sealed record ResidualBuckets(
        Dictionary<string, ResidualBucket> AudioBuckets,
        HashSet<string> TaggedAudioKeys,
        Dictionary<string, ResidualBucket> SidecarBucketsByKey,
        Dictionary<string, ResidualBucket> FolderBucketsByDirectory);

    private const string FilePathProperty = "filePath";
    private const string FilesProperty = "files";
    private static readonly HashSet<string> DirectoryArtworkSidecarNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cover",
        "folder",
        "front",
        "album",
        "albumart",
        "artwork"
    };

    private static readonly HashSet<string> DirectoryArtworkSidecarExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg",
        ".jpeg",
        ".png",
        ".webp"
    };
    private static readonly HashSet<string> EnhancementReplacementSidecarExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".lrc",
        ".ttml",
        ".txt",
        ".jpg",
        ".jpeg",
        ".png",
        ".webp"
    };

    private readonly DownloadQueueRepository _queueRepository;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly LibraryRepository _libraryRepository;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly QuickTagService _quickTagService;
    private readonly ILogger<AutoTagDownloadMoveService> _logger;
    private readonly WatchlistRunSignal? _watchlistRunSignal;

    public AutoTagDownloadMoveService(
        DownloadQueueRepository queueRepository,
        DeezSpoTagSettingsService settingsService,
        LibraryRepository libraryRepository,
        IServiceScopeFactory scopeFactory,
        QuickTagService quickTagService,
        ILogger<AutoTagDownloadMoveService> logger,
        WatchlistRunSignal? watchlistRunSignal = null)
    {
        _queueRepository = queueRepository;
        _settingsService = settingsService;
        _libraryRepository = libraryRepository;
        _scopeFactory = scopeFactory;
        _quickTagService = quickTagService;
        _logger = logger;
        _watchlistRunSignal = watchlistRunSignal;
    }

    public Task MoveForRootAsync(string rootPath, CancellationToken cancellationToken)
    {
        return MoveForRootAsync(rootPath, new AutoTagOrganizerOptions(), cancellationToken);
    }

    public async Task MoveForRootAsync(string rootPath, AutoTagOrganizerOptions options, CancellationToken cancellationToken)
    {
        _ = await MoveForRootWithSummaryAsync(
            rootPath,
            options,
            Array.Empty<string>(),
            Array.Empty<string>(),
            cancellationToken);
    }

    public async Task MoveForRootAsync(
        string rootPath,
        AutoTagOrganizerOptions options,
        IReadOnlyCollection<string> taggedFiles,
        IReadOnlyCollection<string> failedFiles,
        CancellationToken cancellationToken)
    {
        _ = await MoveForRootWithSummaryAsync(
            rootPath,
            options,
            taggedFiles,
            failedFiles,
            cancellationToken);
    }

    public Task<AutoTagMoveSummary> MoveForRootWithSummaryAsync(string rootPath, CancellationToken cancellationToken)
    {
        return MoveForRootWithSummaryAsync(rootPath, new AutoTagOrganizerOptions(), Array.Empty<string>(), Array.Empty<string>(), cancellationToken);
    }

    public async Task<bool> CanResumeFinalizationAsync(
        DownloadQueueItem item,
        string stagingRoot,
        CancellationToken cancellationToken)
    {
        if (!item.DestinationFolderId.HasValue || string.IsNullOrWhiteSpace(item.PayloadJson))
        {
            return false;
        }

        var destinationRoot = await ResolveDestinationRootAsync(item.DestinationFolderId, cancellationToken);
        if (string.IsNullOrWhiteSpace(destinationRoot))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(item.PayloadJson);
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectPayloadPaths(stagingRoot, document.RootElement, files, roots);
            var qualityBucket = NormalizeQualityBucket(ReadStringProperty(document.RootElement, "qualityBucket"));
            return files
                .Where(IsAudioExtension)
                .Any(sourcePath => !string.IsNullOrWhiteSpace(ResolveAlreadyMovedPathUnderRoot(
                    stagingRoot,
                    sourcePath,
                    destinationRoot,
                    qualityBucket)));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public Task<AutoTagMoveSummary> MoveForRootWithSummaryAsync(
        string rootPath,
        AutoTagOrganizerOptions options,
        CancellationToken cancellationToken)
    {
        return MoveForRootWithSummaryAsync(rootPath, options, Array.Empty<string>(), Array.Empty<string>(), cancellationToken);
    }

    public async Task<IReadOnlyList<string>> QuarantineReplacedEnhancementSourcesAsync(
        long destinationFolderId,
        IReadOnlyCollection<string> sourceAudioPaths,
        IReadOnlyCollection<string> replacementPaths,
        string duplicatesFolderName,
        CancellationToken cancellationToken)
    {
        var destinationRoot = await ResolveDestinationRootAsync(destinationFolderId, cancellationToken);
        if (string.IsNullOrWhiteSpace(destinationRoot)
            || !replacementPaths.Any(path => !string.IsNullOrWhiteSpace(path)
                && IsAudioExtension(path)
                && IOFile.Exists(path)))
        {
            return Array.Empty<string>();
        }

        var replacementSet = replacementPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var duplicatesRoot = Path.Join(
            destinationRoot,
            string.IsNullOrWhiteSpace(duplicatesFolderName)
                ? DuplicateCleanerService.DuplicatesFolderName
                : duplicatesFolderName.Trim());
        Directory.CreateDirectory(duplicatesRoot);
        var quarantined = new List<string>();

        foreach (var sourcePath in sourceAudioPaths
                     .Where(path => !string.IsNullOrWhiteSpace(path))
                     .Select(Path.GetFullPath)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IOFile.Exists(sourcePath) || replacementSet.Contains(sourcePath))
            {
                continue;
            }

            var relativePath = Path.GetRelativePath(destinationRoot, sourcePath);
            if (relativePath.StartsWith("..", StringComparison.Ordinal))
            {
                relativePath = Path.GetFileName(sourcePath);
            }
            var targetPath = GetUniqueDestinationPath(
                duplicatesRoot,
                Path.Join(duplicatesRoot, relativePath));
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            IOFile.Move(sourcePath, targetPath);
            quarantined.Add(sourcePath);

            var sourceDirectory = Path.GetDirectoryName(sourcePath);
            if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
            {
                continue;
            }
            var sourceStem = Path.GetFileNameWithoutExtension(sourcePath);
            foreach (var sidecarPath in Directory.EnumerateFiles(sourceDirectory, sourceStem + ".*"))
            {
                if (!EnhancementReplacementSidecarExtensions.Contains(Path.GetExtension(sidecarPath)))
                {
                    continue;
                }
                var sidecarTarget = Path.ChangeExtension(targetPath, Path.GetExtension(sidecarPath));
                sidecarTarget = GetUniqueDestinationPath(Path.GetDirectoryName(sidecarTarget)!, sidecarTarget);
                IOFile.Move(sidecarPath, sidecarTarget);
            }
        }

        return quarantined;
    }

    public async Task<AutoTagMoveSummary> MoveForRootWithSummaryAsync(
        string rootPath,
        AutoTagOrganizerOptions options,
        IReadOnlyCollection<string> taggedFiles,
        IReadOnlyCollection<string> failedFiles,
        CancellationToken cancellationToken)
    {
        var summary = new AutoTagMoveSummary();
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return summary;
        }

        var normalizedRootPath = ResolveExistingDirectoryPath(rootPath);
        var settings = _settingsService.LoadSettings();
        var items = await _queueRepository.GetTasksAsync(cancellationToken: cancellationToken);
        if (options.StagingPathTransitions.Count > 0)
        {
            var relocated = new List<DownloadQueueItem>(items.Count);
            foreach (var item in items)
            {
                if (!IsCompletedStatus(item.Status) || string.IsNullOrWhiteSpace(item.PayloadJson))
                {
                    relocated.Add(item);
                    continue;
                }
                var payload = RelocateOwnedStagingPaths(item.PayloadJson, normalizedRootPath,
                    options.StagingPathTransitions, settings.OverwriteFile);
                if (payload != item.PayloadJson)
                    await _queueRepository.UpdatePayloadAsync(item.QueueUuid, payload, cancellationToken);
                relocated.Add(item with { PayloadJson = payload });
            }
            items = relocated;
        }
        if (options.BatchScopedFilesOnly)
        {
            items = FilterQueueItemsToBatchScope(items, normalizedRootPath, taggedFiles, failedFiles);
        }
        items = await ReconcileMonitoredRoutingDestinationsAsync(items, normalizedRootPath, cancellationToken);
        var foldersById = await LoadFoldersByIdAsync(cancellationToken);
        await MoveRemainingContentByDestinationAsync(
            items,
            normalizedRootPath,
            settings,
            foldersById,
            options.BatchScopedFilesOnly,
            summary,
            cancellationToken);
        var residualConversion = BuildConversionPlan(settings, null);
        var overwritePolicy = string.IsNullOrWhiteSpace(settings.OverwriteFile) ? "y" : settings.OverwriteFile;
        var residualTransitions = await MoveResidualFilesAsync(
            new ResidualMoveContext(
                normalizedRootPath,
                options,
                overwritePolicy,
                residualConversion,
                taggedFiles,
                failedFiles),
            summary,
            cancellationToken);
        await PersistFinalDestinationsByPayloadLookupAsync(items, rootPath, residualTransitions, cancellationToken);

        if (options.RemoveEmptyFolders)
        {
            DeleteEmptyDirectories(normalizedRootPath, BuildProtectedQualityBucketDirectories(normalizedRootPath));
        }

        return summary;
    }

    private static string RelocateOwnedStagingPaths(
        string payloadJson, string stagingRoot, IReadOnlyDictionary<string, string> transitions, string? overwritePolicy)
    {
        JsonObject? payload;
        try { payload = JsonNode.Parse(payloadJson) as JsonObject; }
        catch (JsonException) { return payloadJson; }
        if (payload is null) return payloadJson;
        var tracked = ReadTrackedPayloadPaths(payloadJson);
        var owned = transitions.Where(pair => tracked.Contains(DownloadPathResolver.NormalizeDisplayPath(pair.Key))
            && IsUnderRoot(stagingRoot, pair.Key) && IsUnderRoot(stagingRoot, pair.Value)
            && IsAudioExtension(pair.Value) && IOFile.Exists(pair.Value)).ToList();
        if (owned.Count == 0) return payloadJson;
        var rewrites = owned.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        if (payload[FilesProperty] is JsonArray files)
        {
            foreach (var file in files.OfType<JsonObject>())
            {
                var source = file["path"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(source)) continue;
                if (rewrites.TryGetValue(source, out var audio)) { file["path"] = audio; continue; }
                if (IsAudioExtension(source) || !IOFile.Exists(source)) continue;
                foreach (var move in owned)
                {
                    var oldAlbum = Path.GetDirectoryName(move.Key);
                    var newAlbum = Path.GetDirectoryName(move.Value);
                    if (string.IsNullOrWhiteSpace(oldAlbum) || string.IsNullOrWhiteSpace(newAlbum)
                        || string.Equals(oldAlbum, newAlbum, StringComparison.OrdinalIgnoreCase)
                        || !IsUnderRoot(oldAlbum, source)
                        || Directory.EnumerateFiles(oldAlbum, "*", SearchOption.AllDirectories).Any(IsAudioExtension)) continue;
                    var moved = MoveResidualFile(source, oldAlbum, newAlbum, overwritePolicy ?? "n", Array.Empty<string>());
                    if (!string.IsNullOrWhiteSpace(moved)) { rewrites[source] = moved; file["path"] = moved; }
                    break;
                }
            }
        }
        foreach (var property in payload.ToList())
            if (property.Value is JsonValue value && value.TryGetValue<string>(out var path)
                && rewrites.TryGetValue(path, out var destination)) payload[property.Key] = destination;
        return payload.ToJsonString();
    }

    private static List<DownloadQueueItem> FilterQueueItemsToBatchScope(
        IReadOnlyList<DownloadQueueItem> items,
        string rootPath,
        IReadOnlyCollection<string> taggedFiles,
        IReadOnlyCollection<string> failedFiles)
    {
        var allowed = BuildNormalizedPathSet(taggedFiles.Concat(failedFiles).ToArray());
        if (allowed.Count == 0)
        {
            return new List<DownloadQueueItem>();
        }

        return items.Where(item => DownloadStagingFileOwnership.OwnsAnyPath(item, rootPath, allowed)).ToList();
    }

    private static bool IsUnderRoot(string rootPath, string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        var rootIo = DownloadPathResolver.ResolveIoPath(rootPath);
        var candidateIo = DownloadPathResolver.ResolveIoPath(candidatePath);
        if (string.IsNullOrWhiteSpace(rootIo) || string.IsNullOrWhiteSpace(candidateIo))
        {
            return false;
        }

        var rootFull = NormalizeRootPath(rootIo);
        var candidateFull = NormalizeCandidatePath(candidateIo, rootIo);
        return candidateFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeRootPath(string rootPath)
    {
        var normalized = DownloadPathResolver.IsSmbPath(rootPath) ? rootPath : Path.GetFullPath(rootPath);
        var separator = normalized.Contains('\\') ? "\\" : "/";
        return normalized.EndsWith(separator, StringComparison.OrdinalIgnoreCase)
            ? normalized
            : normalized + separator;
    }

    private static string NormalizeCandidatePath(string candidatePath, string rootPath)
    {
        if (DownloadPathResolver.IsSmbPath(candidatePath) || DownloadPathResolver.IsSmbPath(rootPath))
        {
            return candidatePath;
        }

        return Path.GetFullPath(candidatePath);
    }

    private async Task MoveRemainingContentByDestinationAsync(
        IReadOnlyList<DownloadQueueItem> items,
        string rootPath,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        IReadOnlyDictionary<long, FolderDto> foldersById,
        bool batchScopedFilesOnly,
        AutoTagMoveSummary summary,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return;
        }

        var filesByDestination = new Dictionary<long, HashSet<string>>();
        var rootsByDestination = new Dictionary<long, HashSet<string>>();
        var fileBucketsByDestination = new Dictionary<long, Dictionary<string, string?>>();
        var rootBucketsByDestination = new Dictionary<long, Dictionary<string, string?>>();
        var fileOwnersByDestination = new Dictionary<long, Dictionary<string, HashSet<string>>>();
        var rootOwnersByDestination = new Dictionary<long, Dictionary<string, HashSet<string>>>();
        var payloadSourceMaps = new PayloadSourceMaps(
            filesByDestination,
            rootsByDestination,
            fileBucketsByDestination,
            rootBucketsByDestination,
            fileOwnersByDestination,
            rootOwnersByDestination);
        var transitions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        PopulatePayloadSourceMaps(items, rootPath, payloadSourceMaps);
        if (batchScopedFilesOnly)
        {
            rootsByDestination.Clear();
            rootBucketsByDestination.Clear();
            rootOwnersByDestination.Clear();
        }

        if (rootsByDestination.Count == 0 && filesByDestination.Count == 0)
        {
            return;
        }

        var destinationKeys = CollectDestinationKeys(filesByDestination, rootsByDestination);

        foreach (var destinationKey in destinationKeys)
        {
            var destinationRoot = await ResolveDestinationRootAsync(destinationKey == 0 ? null : destinationKey, cancellationToken);
            if (string.IsNullOrWhiteSpace(destinationRoot))
            {
                continue;
            }
            summary.AddDestinationRoot(destinationRoot);
            var conversionPlan = BuildConversionPlan(
                settings,
                destinationKey > 0 && foldersById.TryGetValue(destinationKey, out var destinationFolder)
                    ? destinationFolder
                    : null);

            var destinationContext = new DestinationMoveContext(
                rootPath,
                settings,
                destinationRoot,
                destinationKey,
                conversionPlan,
                transitions,
                cancellationToken);
            await MoveDestinationFilesAsync(destinationContext, payloadSourceMaps, summary);
            await MoveDestinationRootsAsync(destinationContext, payloadSourceMaps, summary);
        }

        await PersistFinalDestinationsByPayloadLookupAsync(items, rootPath, transitions, cancellationToken);
    }

    private async Task<IReadOnlyList<DownloadQueueItem>> ReconcileMonitoredRoutingDestinationsAsync(
        IReadOnlyList<DownloadQueueItem> items,
        string rootPath,
        CancellationToken cancellationToken)
    {
        if (items.Count == 0
            || string.IsNullOrWhiteSpace(rootPath)
            || !_libraryRepository.IsConfigured)
        {
            return items;
        }

        var updatedItems = new List<DownloadQueueItem>(items.Count);
        var preferencesByPlaylist = new Dictionary<string, PlaylistWatchPreferenceDto?>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reconciled = await ReconcileMonitoredRoutingDestinationAsync(
                item,
                rootPath,
                preferencesByPlaylist,
                cancellationToken);
            updatedItems.Add(reconciled);
        }

        return updatedItems;
    }

    private async Task<DownloadQueueItem> ReconcileMonitoredRoutingDestinationAsync(
        DownloadQueueItem item,
        string rootPath,
        Dictionary<string, PlaylistWatchPreferenceDto?> preferencesByPlaylist,
        CancellationToken cancellationToken)
    {
        if (!IsCompletedStatus(item.Status)
            || string.IsNullOrWhiteSpace(item.PayloadJson)
            || !PayloadMentionsRoot(item.PayloadJson, rootPath))
        {
            return item;
        }

        JsonDocument? document = null;
        try
        {
            document = JsonDocument.Parse(item.PayloadJson);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return item;
        }

        using (document)
        {
            var payloadRoot = document.RootElement;
            if (payloadRoot.ValueKind != JsonValueKind.Object
                || !TryReadWatchlistContext(payloadRoot, out var watchlistSource, out var watchlistPlaylistId))
            {
                return item;
            }

            var preference = await GetCachedWatchPreferenceAsync(
                watchlistSource,
                watchlistPlaylistId,
                preferencesByPlaylist,
                cancellationToken);
            if (preference?.RoutingRules is null || preference.RoutingRules.Count == 0)
            {
                return item;
            }

            var metadata = BuildRoutingMatchMetadata(item, rootPath, payloadRoot);
            var currentDestinationFolderId = NormalizeDestinationFolderId(
                item.DestinationFolderId ?? ReadInt64Property(payloadRoot, "destinationFolderId"));
            var routedDestinationFolderId = NormalizeDestinationFolderId(
                ResolveRoutingFolderId(metadata, preference.RoutingRules, currentDestinationFolderId));
            if (routedDestinationFolderId == currentDestinationFolderId)
            {
                return item;
            }

            var updatedPayloadJson = item.PayloadJson;
            var payloadUpdated = QueuePayloadFileHelper.TryRewriteDestinationFolderId(
                item.PayloadJson,
                routedDestinationFolderId,
                out var rewrittenPayloadJson);
            if (payloadUpdated)
            {
                updatedPayloadJson = rewrittenPayloadJson;
            }

            if (!string.IsNullOrWhiteSpace(item.QueueUuid))
            {
                await _queueRepository.UpdateQueueMetadataAsync(
                    item.QueueUuid,
                    item.QualityRank,
                    item.ContentType,
                    routedDestinationFolderId,
                    cancellationToken);
                if (payloadUpdated)
                {
                    await _queueRepository.UpdatePayloadAsync(item.QueueUuid, updatedPayloadJson, cancellationToken);
                }
            }

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Post-enrichment routing updated queue item {QueueUuid}: {PreviousDestination} -> {NextDestination}",
                    item.QueueUuid,
                    currentDestinationFolderId,
                    routedDestinationFolderId);
            }

            return item with
            {
                DestinationFolderId = routedDestinationFolderId,
                PayloadJson = updatedPayloadJson
            };
        }
    }

    private async Task<PlaylistWatchPreferenceDto?> GetCachedWatchPreferenceAsync(
        string watchlistSource,
        string watchlistPlaylistId,
        Dictionary<string, PlaylistWatchPreferenceDto?> preferencesByPlaylist,
        CancellationToken cancellationToken)
    {
        var preferenceKey = BuildWatchPreferenceCacheKey(watchlistSource, watchlistPlaylistId);
        if (!preferencesByPlaylist.TryGetValue(preferenceKey, out var preference))
        {
            preference = await _libraryRepository.GetPlaylistWatchPreferenceAsync(
                watchlistSource,
                watchlistPlaylistId,
                cancellationToken);
            preferencesByPlaylist[preferenceKey] = preference;
        }

        return preference;
    }

    private RoutingMatchMetadata BuildRoutingMatchMetadata(
        DownloadQueueItem item,
        string rootPath,
        JsonElement payloadRoot)
    {
        var genres = ReadStringArrayProperty(payloadRoot, "genres");
        if (genres.Count == 0)
        {
            genres = ParseGenreValues(ReadStringProperty(payloadRoot, "genre"));
        }

        var releaseDate = ReadStringProperty(payloadRoot, "releaseDate");
        var explicitValue = ReadBooleanProperty(payloadRoot, "explicit");
        var audioFilePath = ResolveRoutingAudioFilePath(rootPath, payloadRoot);
        if (!string.IsNullOrWhiteSpace(audioFilePath))
        {
            var tagMetadata = ReadRoutingTagMetadata(audioFilePath);
            if (tagMetadata.Genres.Count > 0)
            {
                genres = tagMetadata.Genres;
            }

            if (tagMetadata.ReleaseYear.HasValue)
            {
                releaseDate = tagMetadata.ReleaseYear.Value.ToString("D4");
            }
        }

        return new RoutingMatchMetadata(
            Artist: ReadStringProperty(payloadRoot, "artist") ?? item.ArtistName ?? string.Empty,
            Title: ReadStringProperty(payloadRoot, "title") ?? item.TrackTitle ?? string.Empty,
            Album: ReadStringProperty(payloadRoot, "album") ?? string.Empty,
            Genres: genres,
            Explicit: explicitValue,
            ReleaseDate: releaseDate);
    }

    private static string BuildWatchPreferenceCacheKey(string source, string playlistId)
    {
        return $"{source.Trim().ToLowerInvariant()}|{playlistId.Trim()}";
    }

    private static long? NormalizeDestinationFolderId(long? destinationFolderId)
    {
        return destinationFolderId.HasValue && destinationFolderId.Value > 0
            ? destinationFolderId.Value
            : null;
    }

    private static string? ResolveRoutingAudioFilePath(string rootPath, JsonElement payloadRoot)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectPayloadPaths(rootPath, payloadRoot, files, roots);
        if (files.Count == 0)
        {
            return null;
        }

        return files
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .Select(DownloadPathResolver.ResolveIoPath)
            .FirstOrDefault(ioPath => !string.IsNullOrWhiteSpace(ioPath)
                && IsAudioExtension(ioPath)
                && IOFile.Exists(ioPath));
    }

    private (IReadOnlyList<string> Genres, int? ReleaseYear) ReadRoutingTagMetadata(string audioFilePath)
    {
        try
        {
            using var audioFile = TagLib.File.Create(audioFilePath);
            var tag = audioFile.Tag;
            if (tag is null)
            {
                return (Array.Empty<string>(), null);
            }

            var genres = NormalizeStringValues(tag.Genres);
            var releaseYear = tag.Year > 0 && tag.Year <= int.MaxValue
                ? (int?)tag.Year
                : null;
            return (genres, releaseYear);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Failed to read audio tags for post-enrichment routing from {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(audioFilePath));
            }
            return (Array.Empty<string>(), null);
        }
    }

    private static bool HasWatchlistContext(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return TryReadWatchlistContext(document.RootElement, out _, out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadWatchlistContext(JsonElement payloadRoot, out string source, out string playlistId)
    {
        source = string.Empty;
        playlistId = string.Empty;

        if (TryReadWatchlistContextFromSourceIds(payloadRoot, out source, out playlistId))
        {
            return true;
        }

        if (!TryReadStringProperty(payloadRoot, WatchlistSourcePropertyNames, out source)
            || !TryReadStringProperty(payloadRoot, WatchlistPlaylistIdPropertyNames, out playlistId))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(source) && !string.IsNullOrWhiteSpace(playlistId);
    }

    private static bool TryReadWatchlistContextFromSourceIds(JsonElement payloadRoot, out string source, out string playlistId)
    {
        source = string.Empty;
        playlistId = string.Empty;
        if (!TryReadSourceIdsElement(payloadRoot, out var sourceIds))
        {
            return false;
        }

        if (!TryReadStringProperty(sourceIds, SourceIdsWatchlistSourcePropertyNames, out source)
            || !TryReadStringProperty(sourceIds, SourceIdsWatchlistPlaylistIdPropertyNames, out playlistId))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(source) && !string.IsNullOrWhiteSpace(playlistId);
    }

    private static bool TryReadSourceIdsElement(JsonElement payloadRoot, out JsonElement sourceIds)
    {
        if (TryGetPropertyIgnoreCase(payloadRoot, "source_ids", out sourceIds)
            || TryGetPropertyIgnoreCase(payloadRoot, "sourceIds", out sourceIds))
        {
            return sourceIds.ValueKind == JsonValueKind.Object;
        }

        sourceIds = default;
        return false;
    }

    private static bool TryReadStringProperty(JsonElement source, IReadOnlyList<string> propertyNames, out string value)
    {
        var resolved = propertyNames
            .Select(propertyName => ReadStringProperty(source, propertyName))
            .FirstOrDefault(resolved => !string.IsNullOrWhiteSpace(resolved));
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            value = resolved.Trim();
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static IReadOnlyList<string> ReadStringArrayProperty(JsonElement source, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(source, propertyName, out var value))
        {
            return Array.Empty<string>();
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            return NormalizeStringValues(
                value.EnumerateArray()
                    .Select(item => item.ValueKind switch
                    {
                        JsonValueKind.String => item.GetString(),
                        JsonValueKind.Number => item.GetRawText(),
                        _ => null
                    }));
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return ParseGenreValues(value.GetString());
        }

        return Array.Empty<string>();
    }

    private static bool? ReadBooleanProperty(JsonElement source, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(source, propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    private static IReadOnlyList<string> ParseGenreValues(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return Array.Empty<string>();
        }

        var split = rawValue
            .Split(GenreSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Select(static value => value.Trim());
        return NormalizeStringValues(split);
    }

    private static List<string> NormalizeStringValues(IEnumerable<string?> values)
    {
        var normalized = values
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value!.Trim())
            .Where(static value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return normalized;
    }

    private static long? ResolveRoutingFolderId(
        RoutingMatchMetadata metadata,
        IReadOnlyList<PlaylistTrackRoutingRule>? rules,
        long? defaultFolderId)
    {
        if (rules is null || rules.Count == 0)
        {
            return defaultFolderId;
        }

        var matchedRule = rules
            .OrderBy(static rule => rule.Order)
            .FirstOrDefault(rule =>
                RuleMatches(metadata, rule.ConditionField, rule.ConditionOperator, rule.ConditionValue));
        return matchedRule?.DestinationFolderId ?? defaultFolderId;
    }

    private static bool RuleMatches(
        RoutingMatchMetadata metadata,
        string conditionField,
        string conditionOperator,
        string conditionValue)
    {
        var normalizedField = (conditionField ?? string.Empty).Trim().ToLowerInvariant();
        return normalizedField switch
        {
            "artist" => EvalStringCondition(metadata.Artist, conditionOperator, conditionValue),
            "title" => EvalStringCondition(metadata.Title, conditionOperator, conditionValue),
            "album" => EvalStringCondition(metadata.Album, conditionOperator, conditionValue),
            "genre" => EvalGenreCondition(metadata.Genres, conditionOperator, conditionValue),
            "explicit" => string.Equals(
                (conditionOperator ?? string.Empty).Trim(),
                "is_true",
                StringComparison.OrdinalIgnoreCase)
                ? metadata.Explicit == true
                : metadata.Explicit != true,
            "year" => EvalYearCondition(metadata.ReleaseDate, conditionOperator, conditionValue),
            _ => false
        };
    }

    private static bool EvalStringCondition(string value, string op, string conditionValue)
    {
        var source = (value ?? string.Empty).Trim();
        var ruleValue = (conditionValue ?? string.Empty).Trim();
        var normalizedOperator = (op ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(ruleValue))
        {
            return false;
        }

        return normalizedOperator switch
        {
            "contains" => source.Contains(ruleValue, StringComparison.OrdinalIgnoreCase),
            "equals" => string.Equals(source, ruleValue, StringComparison.OrdinalIgnoreCase),
            "starts_with" => source.StartsWith(ruleValue, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static bool EvalGenreCondition(IReadOnlyList<string>? genres, string op, string conditionValue)
    {
        if (genres is null || genres.Count == 0)
        {
            return false;
        }

        return genres.Any(genre => EvalStringCondition(genre, op, conditionValue));
    }

    private static bool EvalYearCondition(string? releaseDate, string op, string conditionValue)
    {
        if (!TryParseReleaseYear(releaseDate, out var trackYear)
            || !int.TryParse((conditionValue ?? string.Empty).Trim(), out var ruleYear))
        {
            return false;
        }

        var normalizedOperator = (op ?? string.Empty).Trim().ToLowerInvariant();
        return normalizedOperator switch
        {
            "gte" => trackYear >= ruleYear,
            "lte" => trackYear <= ruleYear,
            _ => trackYear == ruleYear
        };
    }

    private static bool TryParseReleaseYear(string? releaseDate, out int year)
    {
        year = 0;
        var value = (releaseDate ?? string.Empty).Trim();
        if (value.Length < 4)
        {
            return false;
        }

        return int.TryParse(value[..4], out year);
    }

    private static bool TryRewritePayloadDestinationFolderId(
        string payloadJson,
        long? destinationFolderId,
        out string updatedPayloadJson)
        => QueuePayloadFileHelper.TryRewriteDestinationFolderId(payloadJson, destinationFolderId, out updatedPayloadJson);

    private static void PopulatePayloadSourceMaps(
        IReadOnlyList<DownloadQueueItem> items,
        string rootPath,
        PayloadSourceMaps payloadSourceMaps)
    {
        foreach (var item in items)
        {
            if (!IsCompletedStatus(item.Status))
            {
                continue;
            }

            AddGenericPayloadSources(payloadSourceMaps, item, rootPath);
        }
    }

    private static HashSet<long> CollectDestinationKeys(
        IReadOnlyDictionary<long, HashSet<string>> filesByDestination,
        IReadOnlyDictionary<long, HashSet<string>> rootsByDestination)
    {
        var destinationKeys = new HashSet<long>();
        foreach (var key in filesByDestination.Keys)
        {
            destinationKeys.Add(key);
        }

        foreach (var key in rootsByDestination.Keys)
        {
            destinationKeys.Add(key);
        }

        return destinationKeys;
    }

    private async Task MoveDestinationFilesAsync(
        DestinationMoveContext context,
        PayloadSourceMaps maps,
        AutoTagMoveSummary summary)
    {
        if (!maps.FilesByDestination.TryGetValue(context.DestinationKey, out var fileSet) || fileSet.Count == 0)
        {
            return;
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Auto-move grouping: destination {Destination} with {FileCount} explicit files",
                context.DestinationRoot,
                fileSet.Count);
        }

        foreach (var filePath in fileSet)
        {
            await ProcessDestinationFileAsync(filePath, context, maps, summary);
        }
    }

    private async Task MoveDestinationRootsAsync(
        DestinationMoveContext context,
        PayloadSourceMaps maps,
        AutoTagMoveSummary summary)
    {
        if (!maps.RootsByDestination.TryGetValue(context.DestinationKey, out var rootSet) || rootSet.Count == 0)
        {
            return;
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Auto-move grouping: destination {Destination} with {RootCount} fallback roots",
                context.DestinationRoot,
                rootSet.Count);
        }

        foreach (var root in rootSet)
        {
            await ProcessDestinationRootAsync(root, context, maps, summary);
        }
    }

    private async Task ProcessDestinationFileAsync(
        string filePath,
        DestinationMoveContext context,
        PayloadSourceMaps maps,
        AutoTagMoveSummary summary)
    {
        var sourceDisplay = DownloadPathResolver.NormalizeDisplayPath(DownloadPathResolver.ResolveIoPath(filePath) ?? filePath);
        var owners = ResolvePathOwners(maps.FileOwnersByDestination, context.DestinationKey, filePath);
        try
        {
            var sourceIo = DownloadPathResolver.ResolveIoPath(filePath);
            if (!string.IsNullOrWhiteSpace(sourceIo) && IsDownloadTemporaryArtifact(sourceIo))
            {
                if (IOFile.Exists(sourceIo))
                {
                    IOFile.Delete(sourceIo);
                    summary.MovedCount++;
                }
                else
                {
                    summary.SkippedCount++;
                }
                return;
            }

            var qualityBucket = TryResolveBucket(maps.FileBucketsByDestination, context.DestinationKey, filePath);
            var movedPath = MoveFileUnderRoot(
                context.RootPath,
                filePath,
                context.DestinationRoot,
                context.Settings,
                qualityBucket);
            movedPath ??= ResolveAlreadyMovedPathUnderRoot(
                context.RootPath,
                filePath,
                context.DestinationRoot,
                qualityBucket);
            if (string.IsNullOrWhiteSpace(movedPath))
            {
                summary.SkippedCount++;
                return;
            }

            var finalPath = await ApplyDestinationConversionWithFallbackAsync(
                movedPath,
                context,
                summary,
                isRootItem: false);

            FinalDestinationTracker.RecordPathTransition(context.Transitions, filePath, finalPath);
            if (DidPathChange(sourceDisplay, movedPath))
            {
                summary.MovedCount++;
                summary.MarkChangedFolder(context.DestinationKey);
                summary.MarkChangedFile(finalPath);
                return;
            }

            summary.SkippedCount++;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            summary.FailedCount++;
            await MarkMoveFailedForOwnersAsync(owners, context.CancellationToken);
            _logger.LogWarning(ex, "Auto-move destination file failed for {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(filePath));
        }
    }

    private async Task ProcessDestinationRootAsync(
        string root,
        DestinationMoveContext context,
        PayloadSourceMaps maps,
        AutoTagMoveSummary summary)
    {
        var candidateCount = TryCountFiles(root);
        var owners = ResolvePathOwners(maps.RootOwnersByDestination, context.DestinationKey, root);
        try
        {
            var qualityBucket = TryResolveBucket(maps.RootBucketsByDestination, context.DestinationKey, root);
            var movedPaths = MoveDirectoryTreeUnderRoot(
                context.RootPath,
                root,
                context.DestinationRoot,
                context.Settings,
                qualityBucket);
            if (movedPaths.Count == 0)
            {
                summary.SkippedCount += candidateCount;
                return;
            }

            summary.MovedCount += movedPaths.Count;
            summary.MarkChangedFolder(context.DestinationKey);
            if (candidateCount > movedPaths.Count)
            {
                summary.SkippedCount += candidateCount - movedPaths.Count;
            }

            await RememberDestinationRootTransitionsAsync(movedPaths, context, summary);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            summary.FailedCount += Math.Max(1, candidateCount);
            await MarkMoveFailedForOwnersAsync(owners, context.CancellationToken);
            _logger.LogWarning(ex, "Auto-move destination root failed for {Root}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(root));
        }
    }

    private async Task MarkMoveFailedForOwnersAsync(
        IReadOnlyCollection<string> owners,
        CancellationToken cancellationToken)
    {
        foreach (var queueUuid in owners)
        {
            await _queueRepository.MarkMoveFailedAsync(queueUuid, cancellationToken);
        }
    }

    private async Task RememberDestinationRootTransitionsAsync(
        IReadOnlyDictionary<string, string> movedPaths,
        DestinationMoveContext context,
        AutoTagMoveSummary summary)
    {
        foreach (var transition in movedPaths)
        {
            var finalPath = await ApplyDestinationConversionWithFallbackAsync(
                transition.Value,
                context,
                summary,
                isRootItem: true);
            FinalDestinationTracker.RecordPathTransition(context.Transitions, transition.Key, finalPath);
            summary.MarkChangedFile(finalPath);
        }
    }

    private async Task<string> ApplyDestinationConversionWithFallbackAsync(
        string movedPath,
        DestinationMoveContext context,
        AutoTagMoveSummary summary,
        bool isRootItem)
    {
        try
        {
            return await ApplyDestinationConversionIfNeededAsync(
                movedPath,
                context.ConversionPlan,
                context.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            summary.FailedCount++;
            if (isRootItem)
            {
                _logger.LogWarning(ex, "Auto-move conversion failed for destination root item {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(movedPath));
            }
            else
            {
                _logger.LogWarning(ex, "Auto-move conversion failed for destination file {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(movedPath));
            }

            return movedPath;
        }
    }

    private async Task<IReadOnlyDictionary<string, string>> MoveResidualFilesAsync(
        ResidualMoveContext context,
        AutoTagMoveSummary summary,
        CancellationToken cancellationToken)
    {
        var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var runtime = BuildResidualRuntime(context);
        if (runtime is null)
        {
            return moved;
        }

        summary.AddDestinationRoot(runtime.Paths.SuccessIo);
        summary.AddDestinationRoot(runtime.Paths.FailedIo);

        var buckets = BuildResidualBuckets(runtime);
        foreach (var file in runtime.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var movedBefore = moved.Count;
            if (!await TryProcessResidualFileAsync(file, runtime, buckets, moved, cancellationToken))
            {
                summary.FailedCount++;
                continue;
            }

            if (moved.Count > movedBefore)
            {
                summary.MovedCount += moved.Count - movedBefore;
                foreach (var movedPath in moved.Values.Skip(movedBefore).Where(IsAudioExtension))
                {
                    summary.MarkChangedFile(movedPath);
                }
            }
            else
            {
                summary.SkippedCount++;
            }
        }

        if (runtime.Options.OrganizerOptions.RemoveEmptyFolders)
        {
            DeleteEmptyDirectories(runtime.Paths.RootIo, BuildProtectedQualityBucketDirectories(runtime.Paths.RootIo));
        }

        return moved;
    }

    private async Task<bool> TryProcessResidualFileAsync(
        string file,
        ResidualRuntime runtime,
        ResidualBuckets buckets,
        Dictionary<string, string> moved,
        CancellationToken cancellationToken)
    {
        try
        {
            if (IsDownloadTemporaryArtifact(file))
            {
                IOFile.Delete(file);
                return true;
            }

            if (IsAudioExtension(file))
            {
                await ProcessResidualAudioFileAsync(file, runtime, buckets, moved, cancellationToken);
            }
            else
            {
                ProcessResidualSidecarFile(file, runtime, buckets, moved);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Auto-move residual processing failed for {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(file));
            return false;
        }
    }

    private static bool DidPathChange(string sourcePath, string destinationPath)
    {
        return !string.Equals(
            DownloadPathResolver.NormalizeDisplayPath(sourcePath),
            DownloadPathResolver.NormalizeDisplayPath(destinationPath),
            StringComparison.OrdinalIgnoreCase);
    }

    private static int TryCountFiles(string rootPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
            {
                return 0;
            }

            return Directory.EnumerateFiles(rootPath, "*", SearchOption.AllDirectories)
                .Count(path => !DownloadPathResolver.IsUnderTopLevelIncompleteDirectory(rootPath, path));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return 0;
        }
    }

    private static ResidualRuntime? BuildResidualRuntime(ResidualMoveContext context)
    {
        var resolvedSuccessRoot = ResolveResidualSuccessRoot(context);
        if (string.IsNullOrWhiteSpace(resolvedSuccessRoot)
            || !TryResolveResidualPaths(context.RootPath, resolvedSuccessRoot, context.Options.MoveUntaggedPath, out var paths))
        {
            return null;
        }

        if (string.Equals(paths.RootIo, paths.SuccessIo, StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(paths.FailedIo))
        {
            return null;
        }

        var files = Directory.EnumerateFiles(
                paths.RootIo,
                "*",
                context.Options.IncludeSubfolders ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
            .Where(file => !DownloadPathResolver.IsUnderTopLevelIncompleteDirectory(paths.RootIo, file))
            .ToList();
        if (files.Count == 0)
        {
            if (context.Options.RemoveEmptyFolders)
            {
                DeleteEmptyDirectories(paths.RootIo, BuildProtectedQualityBucketDirectories(paths.RootIo));
            }

            return null;
        }

        var taggedSet = BuildNormalizedPathSet(context.TaggedFiles);
        var failedSet = BuildNormalizedPathSet(context.FailedFiles);
        if (context.Options.BatchScopedFilesOnly)
        {
            var scopedAudioKeys = taggedSet
                .Concat(failedSet)
                .Where(IsAudioExtension)
                .Select(BuildSidecarKey)
                .Where(static key => !string.IsNullOrWhiteSpace(key))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            files = files.Where(file =>
                    taggedSet.Contains(NormalizePathForComparison(file))
                    || failedSet.Contains(NormalizePathForComparison(file))
                    || scopedAudioKeys.Contains(BuildSidecarKey(file)))
                .ToList();
        }
        if (files.Count == 0)
        {
            return null;
        }
        var preferredExtensions = context.Options.PreferredExtensions
            .Select(value => value.Trim().TrimStart('.'))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToList();

        return new ResidualRuntime(
            paths,
            new ResidualOptions(
                context.Options,
                context.OverwritePolicy,
                preferredExtensions,
                context.ConversionPlan),
            new ResidualClassification(
                taggedSet,
                failedSet,
                taggedSet.Count > 0 || failedSet.Count > 0),
            files);
    }

    private static string? ResolveResidualSuccessRoot(ResidualMoveContext context)
    {
        if (!string.IsNullOrWhiteSpace(context.Options.MoveTaggedPath))
        {
            return context.Options.MoveTaggedPath;
        }

        return null;
    }

    private static bool TryResolveResidualPaths(
        string rootPath,
        string successRoot,
        string? failedRoot,
        out ResidualPaths paths)
    {
        paths = default!;

        var rootIo = DownloadPathResolver.ResolveIoPath(rootPath);
        var successIo = DownloadPathResolver.ResolveIoPath(successRoot);
        if (string.IsNullOrWhiteSpace(rootIo)
            || string.IsNullOrWhiteSpace(successIo)
            || !Directory.Exists(rootIo)
            || DownloadPathResolver.IsSmbPath(rootIo)
            || DownloadPathResolver.IsSmbPath(successIo))
        {
            return false;
        }

        var failedIo = string.IsNullOrWhiteSpace(failedRoot)
            ? null
            : DownloadPathResolver.ResolveIoPath(failedRoot);
        paths = new ResidualPaths(rootIo, successIo, failedIo);
        return true;
    }

    private static ResidualBuckets BuildResidualBuckets(ResidualRuntime runtime)
    {
        var audioBuckets = new Dictionary<string, ResidualBucket>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in runtime.Files)
        {
            if (!IsAudioExtension(file))
            {
                continue;
            }

            var bucket = GetAudioBucket(
                file,
                runtime.Options.OrganizerOptions,
                runtime.Classification.ExplicitResultSets,
                runtime.Classification.TaggedSet,
                runtime.Classification.FailedSet);
            audioBuckets[file] = bucket;
        }

        var taggedAudioKeys = audioBuckets
            .Where(pair => pair.Value == ResidualBucket.Tagged)
            .Select(pair => BuildSidecarKey(pair.Key))
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (runtime.Classification.ExplicitResultSets)
        {
            foreach (var file in runtime.Classification.TaggedSet)
            {
                if (!IsAudioExtension(file) || !IsUnderRoot(runtime.Paths.RootIo, file))
                {
                    continue;
                }

                var key = BuildSidecarKey(file);
                if (!string.IsNullOrWhiteSpace(key))
                {
                    taggedAudioKeys.Add(key);
                }
            }
        }

        return new ResidualBuckets(
            audioBuckets,
            taggedAudioKeys,
            BuildSidecarBuckets(audioBuckets, runtime),
            BuildFolderBuckets(audioBuckets, runtime));
    }

    private async Task ProcessResidualAudioFileAsync(
        string file,
        ResidualRuntime runtime,
        ResidualBuckets buckets,
        Dictionary<string, string> moved,
        CancellationToken cancellationToken)
    {
        var bucket = buckets.AudioBuckets.TryGetValue(file, out var resolved)
            ? resolved
            : GetAudioBucket(
                file,
                runtime.Options.OrganizerOptions,
                runtime.Classification.ExplicitResultSets,
                runtime.Classification.TaggedSet,
                runtime.Classification.FailedSet);
        if (bucket == ResidualBucket.Skip)
        {
            return;
        }

        if (bucket == ResidualBucket.Failed && string.IsNullOrWhiteSpace(runtime.Paths.FailedIo))
        {
            // No failed target configured: do not strand files in staging.
            bucket = ResidualBucket.Tagged;
        }

        var target = bucket == ResidualBucket.Failed ? runtime.Paths.FailedIo : runtime.Paths.SuccessIo;
        if (string.IsNullOrWhiteSpace(target)
            || string.Equals(target, runtime.Paths.RootIo, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var movedPath = MoveResidualFile(
            file,
            runtime.Paths.RootIo,
            target,
            runtime.Options.OverwritePolicy,
            runtime.Options.PreferredExtensions);
        if (string.IsNullOrWhiteSpace(movedPath))
        {
            return;
        }

        var finalPath = await ApplyDestinationConversionIfNeededAsync(
            movedPath,
            runtime.Options.ConversionPlan,
            cancellationToken);
        moved[DownloadPathResolver.NormalizeDisplayPath(file)] = finalPath;
    }

    private static void ProcessResidualSidecarFile(
        string file,
        ResidualRuntime runtime,
        ResidualBuckets buckets,
        Dictionary<string, string> moved)
    {
        var sidecarBucket = ResolveSidecarBucket(
            file,
            buckets.SidecarBucketsByKey,
            buckets.FolderBucketsByDirectory,
            runtime.Paths.RootIo);
        if (sidecarBucket == ResidualBucket.Skip)
        {
            return;
        }

        if (sidecarBucket == ResidualBucket.Failed && string.IsNullOrWhiteSpace(runtime.Paths.FailedIo))
        {
            // Mirror audio routing behavior: without a failed target, sidecars must go to success.
            sidecarBucket = ResidualBucket.Tagged;
        }

        var sidecarTarget = sidecarBucket == ResidualBucket.Failed ? runtime.Paths.FailedIo : runtime.Paths.SuccessIo;
        if (string.IsNullOrWhiteSpace(sidecarTarget)
            || string.Equals(sidecarTarget, runtime.Paths.RootIo, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var movedSidecar = MoveResidualFile(
            file,
            runtime.Paths.RootIo,
            sidecarTarget,
            runtime.Options.OverwritePolicy,
            runtime.Options.PreferredExtensions);
        if (!string.IsNullOrWhiteSpace(movedSidecar))
        {
            moved[DownloadPathResolver.NormalizeDisplayPath(file)] = movedSidecar;
        }
    }

    private enum ResidualBucket
    {
        Tagged,
        Failed,
        Skip
    }

    private sealed record ConversionPlan(
        bool Enabled,
        string? Format,
        string? Bitrate,
        bool KeepOriginal,
        bool SkipIfSourceMatches,
        string ExtraArgs,
        bool WarnLossyToLossless,
        bool SkipLossyToLossless);

    private static ConversionPlan BuildConversionPlan(
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        FolderDto? folder)
    {
        var enabled = settings.ConvertAfterDownload;
        var format = NormalizeOptional(settings.ConvertFormat) ?? NormalizeOptional(settings.ConvertTo);
        var bitrate = NormalizeOptional(settings.Bitrate);

        if (folder is { ConvertEnabled: true })
        {
            enabled = true;
            format = NormalizeOptional(folder.ConvertFormat) ?? format;
            bitrate = NormalizeOptional(folder.ConvertBitrate) ?? bitrate;
        }

        enabled = enabled && !string.IsNullOrWhiteSpace(format);

        return new ConversionPlan(
            Enabled: enabled,
            Format: format,
            Bitrate: bitrate,
            KeepOriginal: settings.ConvertKeepOriginal,
            SkipIfSourceMatches: settings.ConvertSkipIfSourceMatches,
            ExtraArgs: settings.ConvertExtraArgs ?? string.Empty,
            WarnLossyToLossless: settings.ConvertWarnLossyToLossless,
            SkipLossyToLossless: settings.ConvertSkipLossyToLossless);
    }

    private static string? NormalizeOptional(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim();
    }

    private async Task<string> ApplyDestinationConversionIfNeededAsync(
        string movedPath,
        ConversionPlan conversionPlan,
        CancellationToken cancellationToken)
    {
        if (!conversionPlan.Enabled || string.IsNullOrWhiteSpace(movedPath))
        {
            return movedPath;
        }

        var sourceIo = DownloadPathResolver.ResolveIoPath(movedPath);
        if (string.IsNullOrWhiteSpace(sourceIo) || !IOFile.Exists(sourceIo) || !IsAudioExtension(sourceIo))
        {
            return movedPath;
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var conversionService = scope.ServiceProvider.GetRequiredService<FfmpegConversionService>();
            var conversion = await conversionService.ConvertIfNeededAsync(
                sourceIo,
                conversionPlan.Format,
                conversionPlan.Bitrate,
                new ConversionOptions(
                    KeepOriginal: true,
                    SkipIfSourceMatches: conversionPlan.SkipIfSourceMatches,
                    ExtraArgs: conversionPlan.ExtraArgs,
                    WarnLossyToLossless: conversionPlan.WarnLossyToLossless,
                    SkipLossyToLossless: conversionPlan.SkipLossyToLossless),
                cancellationToken);

            if (!TryGetConvertedOutputPath(conversion, movedPath, out var convertedIo))
            {
                return movedPath;
            }
            var cloneResult = _quickTagService.CloneAllTags(
                sourceIo,
                convertedIo,
                enforceLibraryPathCheck: false);
            if (!cloneResult.Success)
            {
                _logger.LogWarning(
                    "Converted tag clone warning for {Source} -> {Output}: {Reason}",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(sourceIo),
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(convertedIo),
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(cloneResult.Error ?? "unknown"));
                TryDeleteFileSilently(convertedIo);
                return movedPath;
            }

            if (!VerifyConvertedTagTransfer(sourceIo, convertedIo))
            {
                _logger.LogWarning(
                    "Converted tag verification failed for {Source} -> {Output}; keeping source file as final output.",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(sourceIo),
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(convertedIo));
                TryDeleteFileSilently(convertedIo);
                return movedPath;
            }

            TryDeleteOriginalAfterConversion(sourceIo, convertedIo, conversionPlan.KeepOriginal);

            var convertedDisplay = DownloadPathResolver.NormalizeDisplayPath(convertedIo);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Destination conversion completed: {Input} -> {Output}",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(movedPath),
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(convertedDisplay));
            }
            return convertedDisplay;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Destination conversion failed for {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(movedPath));
            return movedPath;
        }
    }

    private bool VerifyConvertedTagTransfer(string sourcePath, string convertedPath)
    {
        try
        {
            var sourceDump = _quickTagService.Dump(sourcePath, includeArtworkData: false, enforceLibraryPathCheck: false);
            var convertedDump = _quickTagService.Dump(convertedPath, includeArtworkData: false, enforceLibraryPathCheck: false);
            if (!HasFullTagParity(sourceDump.Tags, convertedDump.Tags))
            {
                return false;
            }

            if (sourceDump.Pictures.Count > 0 && convertedDump.Pictures.Count == 0)
            {
                return false;
            }

            using var sourceFile = TagLib.File.Create(sourcePath);
            using var convertedFile = TagLib.File.Create(convertedPath);

            var sourceTag = sourceFile.Tag;
            var convertedTag = convertedFile.Tag;

            if (HasText(sourceTag.Title) && !HasText(convertedTag.Title))
            {
                return false;
            }

            if (HasAnyText(sourceTag.Performers) && !HasAnyText(convertedTag.Performers))
            {
                return false;
            }

            if (HasText(sourceTag.Album) && !HasText(convertedTag.Album))
            {
                return false;
            }

            if (sourceTag.Pictures is { Length: > 0 } && convertedTag.Pictures is not { Length: > 0 })
            {
                return false;
            }

            return true;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return false;
        }
    }

    private static bool HasFullTagParity(
        Dictionary<string, List<string>> sourceTags,
        Dictionary<string, List<string>> destinationTags)
    {
        if (sourceTags.Count == 0)
        {
            return true;
        }

        var destinationByKey = destinationTags.ToDictionary(
            pair => pair.Key,
            pair => pair.Value,
            StringComparer.OrdinalIgnoreCase);

        foreach (var pair in sourceTags)
        {
            var sourceValues = pair.Value
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Select(static value => value.Trim())
                .ToArray();
            if (sourceValues.Length == 0)
            {
                continue;
            }

            if (!destinationByKey.TryGetValue(pair.Key, out var destinationValuesRaw))
            {
                return false;
            }

            var destinationValues = new HashSet<string>(
                destinationValuesRaw
                    .Where(static value => !string.IsNullOrWhiteSpace(value))
                    .Select(static value => value.Trim()),
                StringComparer.OrdinalIgnoreCase);

            if (sourceValues.Any(sourceValue => !destinationValues.Contains(sourceValue)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasText(string? value) => !string.IsNullOrWhiteSpace(value);

    private static bool HasAnyText(IEnumerable<string>? values)
    {
        return values?.Any(static value => !string.IsNullOrWhiteSpace(value)) == true;
    }

    private void TryDeleteFileSilently(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && IOFile.Exists(path))
            {
                IOFile.Delete(path);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Failed to delete temporary converted file {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(path));
            }
        }
    }

    private bool TryGetConvertedOutputPath(ConversionResult conversion, string movedPath, out string convertedIo)
    {
        if (conversion.WasConverted && !string.IsNullOrWhiteSpace(conversion.OutputPath))
        {
            convertedIo = conversion.OutputPath;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(conversion.Error) && _logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Destination conversion skipped for {Path}: {Reason}",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(movedPath),
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(conversion.Error));
        }

        convertedIo = string.Empty;
        return false;
    }

    private void TryDeleteOriginalAfterConversion(string sourceIo, string convertedIo, bool keepOriginal)
    {
        if (keepOriginal)
        {
            return;
        }

        try
        {
            if (!string.Equals(sourceIo, convertedIo, StringComparison.OrdinalIgnoreCase) && IOFile.Exists(sourceIo))
            {
                IOFile.Delete(sourceIo);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to delete source after destination conversion: {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(sourceIo));
        }
    }

    private static HashSet<string> BuildNormalizedPathSet(IReadOnlyCollection<string> paths)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            try
            {
                result.Add(Path.GetFullPath(path));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Add(path);
            }
        }

        return result;
    }

    private static string NormalizePathForComparison(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return path;
        }
    }

    private static ResidualBucket GetAudioBucket(
        string file,
        AutoTagOrganizerOptions options,
        bool explicitResultSets,
        IReadOnlySet<string> taggedSet,
        IReadOnlySet<string> failedSet)
    {
        if (explicitResultSets)
        {
            if (taggedSet.Contains(file))
            {
                return ResidualBucket.Tagged;
            }

            if (failedSet.Contains(file))
            {
                return ResidualBucket.Failed;
            }
        }

        if (!options.OnlyMoveWhenTagged)
        {
            return ResidualBucket.Tagged;
        }

        return AutoTagTaggedDateProbe.HasTaggedDate(file) ? ResidualBucket.Tagged : ResidualBucket.Failed;
    }

    private static Dictionary<string, ResidualBucket> BuildSidecarBuckets(
        IReadOnlyDictionary<string, ResidualBucket> audioBuckets,
        ResidualRuntime runtime)
    {
        var sidecarBuckets = new Dictionary<string, ResidualBucket>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in audioBuckets)
        {
            ApplyAudioBucketToSidecarBuckets(pair, sidecarBuckets);
        }

        if (runtime.Classification.ExplicitResultSets)
        {
            ApplyExplicitSidecarBuckets(runtime, sidecarBuckets);
        }

        return sidecarBuckets;
    }

    private static Dictionary<string, ResidualBucket> BuildFolderBuckets(
        IReadOnlyDictionary<string, ResidualBucket> audioBuckets,
        ResidualRuntime runtime)
    {
        var folderBuckets = new Dictionary<string, ResidualBucket>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in audioBuckets)
        {
            ApplyAudioBucketToFolderBuckets(pair, folderBuckets);
        }

        if (runtime.Classification.ExplicitResultSets)
        {
            ApplyExplicitFolderBuckets(runtime, folderBuckets);
        }

        return folderBuckets;
    }

    private static void ApplyAudioBucketToSidecarBuckets(
        KeyValuePair<string, ResidualBucket> pair,
        Dictionary<string, ResidualBucket> sidecarBuckets)
    {
        var key = BuildSidecarKey(pair.Key);
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        if (pair.Value == ResidualBucket.Tagged)
        {
            sidecarBuckets[key] = ResidualBucket.Tagged;
            return;
        }

        if (pair.Value == ResidualBucket.Failed && !sidecarBuckets.ContainsKey(key))
        {
            sidecarBuckets[key] = ResidualBucket.Failed;
        }
    }

    private static void ApplyExplicitSidecarBuckets(
        ResidualRuntime runtime,
        Dictionary<string, ResidualBucket> sidecarBuckets)
    {
        foreach (var file in runtime.Classification.TaggedSet)
        {
            if (!IsEligibleExplicitAudioFile(file, runtime.Paths.RootIo))
            {
                continue;
            }

            var key = BuildSidecarKey(file);
            if (!string.IsNullOrWhiteSpace(key))
            {
                sidecarBuckets[key] = ResidualBucket.Tagged;
            }
        }

        foreach (var file in runtime.Classification.FailedSet)
        {
            if (!IsEligibleExplicitAudioFile(file, runtime.Paths.RootIo))
            {
                continue;
            }

            var key = BuildSidecarKey(file);
            if (string.IsNullOrWhiteSpace(key) || sidecarBuckets.ContainsKey(key))
            {
                continue;
            }

            sidecarBuckets[key] = ResidualBucket.Failed;
        }
    }

    private static void ApplyAudioBucketToFolderBuckets(
        KeyValuePair<string, ResidualBucket> pair,
        Dictionary<string, ResidualBucket> folderBuckets)
    {
        var directory = Path.GetDirectoryName(pair.Key);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        if (pair.Value == ResidualBucket.Tagged)
        {
            folderBuckets[directory] = ResidualBucket.Tagged;
            return;
        }

        if (pair.Value == ResidualBucket.Failed && !folderBuckets.ContainsKey(directory))
        {
            folderBuckets[directory] = ResidualBucket.Failed;
        }
    }

    private static void ApplyExplicitFolderBuckets(
        ResidualRuntime runtime,
        Dictionary<string, ResidualBucket> folderBuckets)
    {
        foreach (var file in runtime.Classification.TaggedSet)
        {
            if (!TryGetExplicitAudioDirectory(file, runtime.Paths.RootIo, out var directory))
            {
                continue;
            }

            folderBuckets[directory] = ResidualBucket.Tagged;
        }

        foreach (var file in runtime.Classification.FailedSet)
        {
            if (!TryGetExplicitAudioDirectory(file, runtime.Paths.RootIo, out var directory)
                || folderBuckets.ContainsKey(directory))
            {
                continue;
            }

            folderBuckets[directory] = ResidualBucket.Failed;
        }
    }

    private static bool IsEligibleExplicitAudioFile(string file, string rootIo)
    {
        return IsAudioExtension(file) && IsUnderRoot(rootIo, file);
    }

    private static bool TryGetExplicitAudioDirectory(string file, string rootIo, out string directory)
    {
        directory = string.Empty;
        if (!IsEligibleExplicitAudioFile(file, rootIo))
        {
            return false;
        }

        var candidate = Path.GetDirectoryName(file);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        directory = candidate;
        return true;
    }

    private static ResidualBucket ResolveSidecarBucket(
        string file,
        IReadOnlyDictionary<string, ResidualBucket> sidecarBuckets,
        IReadOnlyDictionary<string, ResidualBucket> folderBuckets,
        string rootIo)
    {
        var key = BuildSidecarKey(file);
        if (string.IsNullOrWhiteSpace(key))
        {
            return ResidualBucket.Skip;
        }

        if (sidecarBuckets.TryGetValue(key, out var bucket))
        {
            return bucket;
        }

        if (!IsDirectorySharedSidecar(file))
        {
            return ResolveArtistArtworkBucket(file, folderBuckets, rootIo);
        }

        var directory = Path.GetDirectoryName(file);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return ResidualBucket.Skip;
        }

        if (folderBuckets.TryGetValue(directory, out var folderBucket))
        {
            return folderBucket;
        }

        return ResolveArtistArtworkBucket(file, folderBuckets, rootIo);
    }

    private static ResidualBucket ResolveArtistArtworkBucket(
        string file,
        IReadOnlyDictionary<string, ResidualBucket> folderBuckets,
        string rootIo)
    {
        if (!IsArtistArtworkFile(file, rootIo))
        {
            return ResidualBucket.Skip;
        }

        var artistDirectory = Path.GetDirectoryName(file);
        if (string.IsNullOrWhiteSpace(artistDirectory))
        {
            return ResidualBucket.Skip;
        }

        if (folderBuckets.TryGetValue(artistDirectory, out var directBucket))
        {
            return directBucket;
        }

        var hasTaggedDescendant = false;
        var hasFailedDescendant = false;
        var prefix = artistDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        foreach (var pair in folderBuckets)
        {
            if (!pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (pair.Value == ResidualBucket.Tagged)
            {
                hasTaggedDescendant = true;
                break;
            }

            if (pair.Value == ResidualBucket.Failed)
            {
                hasFailedDescendant = true;
            }
        }

        if (hasTaggedDescendant)
        {
            return ResidualBucket.Tagged;
        }

        if (hasFailedDescendant)
        {
            return ResidualBucket.Failed;
        }

        if (folderBuckets.Values.Any(bucket => bucket == ResidualBucket.Tagged))
        {
            return ResidualBucket.Tagged;
        }

        if (folderBuckets.Values.Any(bucket => bucket == ResidualBucket.Failed))
        {
            return ResidualBucket.Failed;
        }

        // Do not strand artist artwork in staging when there is no local bucket evidence left.
        return ResidualBucket.Tagged;
    }

    private static bool IsDirectorySharedSidecar(string file)
    {
        var extension = Path.GetExtension(file);
        if (!DirectoryArtworkSidecarExtensions.Contains(extension))
        {
            return false;
        }

        var baseName = Path.GetFileNameWithoutExtension(file);
        return DirectoryArtworkSidecarNames.Contains(baseName);
    }

    private static bool IsArtistArtworkFile(string file, string rootIo)
    {
        if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(rootIo))
        {
            return false;
        }

        var extension = Path.GetExtension(file);
        if (!DirectoryArtworkSidecarExtensions.Contains(extension))
        {
            return false;
        }

        var artistDirectory = Path.GetDirectoryName(file);
        if (string.IsNullOrWhiteSpace(artistDirectory) || !IsUnderRoot(rootIo, artistDirectory))
        {
            return false;
        }

        if (!TryGetRelativePathUnderRoot(rootIo, file, out var relativePath))
        {
            return false;
        }

        var segments = relativePath.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            // Ignore root-level images; artist artwork should be inside an artist folder.
            return false;
        }

        return true;
    }

    private static string? MoveResidualFile(
        string sourcePath,
        string rootIo,
        string destinationRoot,
        string overwritePolicy,
        IReadOnlyList<string> preferredExtensions)
    {
        if (!TryResolveResidualDestination(sourcePath, rootIo, destinationRoot, out var destinationPath, out var destinationDir))
        {
            return null;
        }

        if (IOFile.Exists(destinationPath))
        {
            var existingResult = HandleExistingResidualDestination(
                sourcePath,
                destinationPath,
                destinationDir ?? destinationRoot,
                overwritePolicy,
                preferredExtensions);
            if (existingResult.IsHandled)
            {
                return existingResult.PathResult;
            }

            destinationPath = existingResult.DestinationPath;
        }

        MoveFileWithFallback(sourcePath, destinationPath);

        return DownloadPathResolver.NormalizeDisplayPath(destinationPath);
    }

    private static bool TryResolveResidualDestination(
        string sourcePath,
        string rootIo,
        string destinationRoot,
        out string destinationPath,
        out string? destinationDir)
    {
        destinationPath = string.Empty;
        destinationDir = null;
        if (!IOFile.Exists(sourcePath)
            || !IsUnderRoot(rootIo, sourcePath)
            || !TryGetRelativePathUnderRoot(rootIo, sourcePath, out var relative)
            || IsUnderRoot(destinationRoot, sourcePath))
        {
            return false;
        }

        relative = StripLeadingKnownQualityBucket(relative);
        if (string.IsNullOrWhiteSpace(relative))
        {
            return false;
        }

        destinationPath = Path.Join(destinationRoot, relative);
        destinationDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(destinationDir))
        {
            Directory.CreateDirectory(destinationDir);
        }

        return true;
    }

    private static (bool IsHandled, string? PathResult, string DestinationPath) HandleExistingResidualDestination(
        string sourcePath,
        string destinationPath,
        string destinationRoot,
        string overwritePolicy,
        IReadOnlyList<string> preferredExtensions)
    {
        if (preferredExtensions.Count > 0
            && PreferredExtensionComparer.ShouldSkipForPreferredExtension(sourcePath, destinationPath, preferredExtensions))
        {
            return (true, null, destinationPath);
        }

        if (overwritePolicy == "b")
        {
            return (false, null, GetUniqueDestinationPath(destinationRoot, destinationPath));
        }

        if (overwritePolicy == "y" || overwritePolicy == "t")
        {
            return (false, null, destinationPath);
        }

        try
        {
            IOFile.Delete(sourcePath);
            return (true, DownloadPathResolver.NormalizeDisplayPath(destinationPath), destinationPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (true, null, destinationPath);
        }
    }


    private static bool IsAudioExtension(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".flac", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".m4b", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".opus", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".wav", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".aif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".aiff", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".aac", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<IReadOnlyDictionary<long, FolderDto>> LoadFoldersByIdAsync(CancellationToken cancellationToken)
    {
        if (!_libraryRepository.IsConfigured)
        {
            return new Dictionary<long, FolderDto>();
        }

        var folders = await _libraryRepository.GetFoldersAsync(cancellationToken);
        return folders.ToDictionary(folder => folder.Id, folder => folder);
    }

    private static bool PayloadMentionsRoot(string? payloadJson, string rootPath)
    {
        if (string.IsNullOrWhiteSpace(payloadJson) || string.IsNullOrWhiteSpace(rootPath))
        {
            return false;
        }

        var normalizedRoot = rootPath.Replace('\\', '/').TrimEnd('/');
        var normalizedPayload = payloadJson.Replace('\\', '/');
        return normalizedPayload.Contains(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveExistingDirectoryPath(string rootPath)
    {
        var rootIo = DownloadPathResolver.ResolveIoPath(rootPath);
        if (string.IsNullOrWhiteSpace(rootIo))
        {
            return rootPath;
        }

        if (DownloadPathResolver.IsSmbPath(rootIo))
        {
            return rootIo;
        }

        if (Directory.Exists(rootIo))
        {
            return Path.GetFullPath(rootIo);
        }

        try
        {
            var fullPath = Path.GetFullPath(rootIo);
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                return rootIo;
            }

            var segments = fullPath[root.Length..]
                .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            var current = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (var segment in segments)
            {
                var baseDir = string.IsNullOrWhiteSpace(current) ? root : current;
                if (!Directory.Exists(baseDir))
                {
                    return rootIo;
                }

                var next = Directory.EnumerateDirectories(baseDir)
                    .FirstOrDefault(dir =>
                        string.Equals(Path.GetFileName(dir), segment, StringComparison.OrdinalIgnoreCase));
                current = next ?? Path.Join(baseDir, segment);
            }

            return Directory.Exists(current) ? current : rootIo;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return rootIo;
        }
    }

    private static bool TryGetRelativePathUnderRoot(string rootPath, string candidatePath, out string relative)
    {
        return PathComparisonHelper.TryGetRelativePathUnderRoot(rootPath, candidatePath, out relative);
    }

    // Kept for reflection-based tests; delegates to shared implementation.
    private static void MoveFileWithFallback(string sourcePath, string destinationPath)
    {
        _ = ShouldUseCopyFallback(sourcePath, destinationPath);
        FileMoveFallbackHelper.MoveWithFallback(sourcePath, destinationPath);
    }

    // Kept for reflection-based tests; delegates to shared implementation.
    private static bool ShouldUseCopyFallback(string sourcePath, string destinationPath)
    {
        return FileMoveFallbackHelper.ShouldUseCopyFallback(sourcePath, destinationPath);
    }

    private static string BuildSidecarKey(string path)
    {
        var dir = Path.GetDirectoryName(path);
        var baseName = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(baseName))
        {
            return string.Empty;
        }

        return $"{dir}|{baseName}";
    }

    private static void DeleteEmptyDirectories(string rootPath, IReadOnlySet<string>? protectedDirectories = null)
    {
        if (!Directory.Exists(rootPath))
        {
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(rootPath, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
        {
            if (IsProtectedDirectory(dir, protectedDirectories))
            {
                continue;
            }

            if (Directory.EnumerateFileSystemEntries(dir).Any())
            {
                continue;
            }

            Directory.Delete(dir, false);
        }
    }

    private static bool IsProtectedDirectory(string path, IReadOnlySet<string>? protectedDirectories)
    {
        if (protectedDirectories is null || protectedDirectories.Count == 0)
        {
            return false;
        }

        return protectedDirectories.Contains(Path.GetFullPath(path));
    }

    private static bool IsQualityBucketDirectoryName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return string.Equals(value, "Atmos", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "Stereo", StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<string> BuildProtectedQualityBucketDirectories(string rootPath)
    {
        var protectedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return protectedDirectories;
        }

        var rootIo = DownloadPathResolver.ResolveIoPath(rootPath);
        if (string.IsNullOrWhiteSpace(rootIo)
            || DownloadPathResolver.IsSmbPath(rootIo)
            || !Directory.Exists(rootIo))
        {
            return protectedDirectories;
        }

        foreach (var bucketPath in ConversionBucketNames
            .Select(bucket => Path.Join(rootIo, bucket))
            .Where(Directory.Exists))
        {
            protectedDirectories.Add(Path.GetFullPath(bucketPath));
        }

        return protectedDirectories;
    }

    private static void AddGenericPayloadSources(
        PayloadSourceMaps maps,
        DownloadQueueItem item,
        string rootPath)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? qualityBucket = null;
        long destinationKey = item.DestinationFolderId ?? 0;

        if (!string.IsNullOrWhiteSpace(item.PayloadJson))
        {
            try
            {
                using var document = JsonDocument.Parse(item.PayloadJson);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    CollectPayloadPaths(rootPath, root, files, roots);
                    qualityBucket = NormalizeQualityBucket(ReadStringProperty(root, "qualityBucket"));
                    destinationKey = ResolveDestinationKey(item, root);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Ignore malformed payloads; owned staging files still move.
            }
        }

        foreach (var owned in DownloadStagingFileOwnership.ResolveOwnedStagingAudioFiles(item, rootPath))
        {
            files.Add(owned);
        }

        if (files.Count == 0 && roots.Count == 0)
        {
            return;
        }

        AddPathsToPayloadMaps(maps, item.QueueUuid, destinationKey, qualityBucket, files, roots);
    }

    private static long ResolveDestinationKey(DownloadQueueItem item, JsonElement payloadRoot)
    {
        // Queue metadata is authoritative. Payload destination is fallback for legacy rows.
        return item.DestinationFolderId
            ?? ReadInt64Property(payloadRoot, "destinationFolderId")
            ?? 0;
    }

    private static void CollectPayloadPaths(
        string rootPath,
        JsonElement root,
        HashSet<string> files,
        HashSet<string> roots)
    {
        AddFileFromProperty(files, rootPath, root, FilePathProperty);
        AddRootFromProperty(roots, rootPath, root, FilePathProperty);
        AddRootFromProperty(roots, rootPath, root, "albumPath");
        AddAlbumSidecarFilesFromProperty(files, rootPath, root, "albumPath");
        AddRootFromProperty(roots, rootPath, root, "extrasPath");
        AddArtistArtworkFilesFromProperty(files, rootPath, root, "artistPath");

        if (TryGetPropertyIgnoreCase(root, FilesProperty, out var filesElement)
            && filesElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var fileElement in filesElement.EnumerateArray())
            {
                if (fileElement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                AddFileFromProperty(files, rootPath, fileElement, "path");
                AddRootFromProperty(roots, rootPath, fileElement, "path");
                AddRootFromProperty(roots, rootPath, fileElement, "albumPath");
                AddAlbumSidecarFilesFromProperty(files, rootPath, fileElement, "albumPath");
                AddArtistArtworkFilesFromProperty(files, rootPath, fileElement, "artistPath");
            }
        }

    }

    private static void AddAlbumSidecarFilesFromProperty(
        HashSet<string> files,
        string rootPath,
        JsonElement source,
        string propertyName)
    {
        var albumPath = ReadStringProperty(source, propertyName);
        if (string.IsNullOrWhiteSpace(albumPath) || !IsUnderRoot(rootPath, albumPath))
        {
            return;
        }

        var albumIo = DownloadPathResolver.ResolveIoPath(albumPath);
        if (string.IsNullOrWhiteSpace(albumIo) || !Directory.Exists(albumIo))
        {
            return;
        }

        foreach (var sidecarPath in TryEnumerateTopLevelArtistSidecars(albumIo))
        {
            if (IsDownloadTemporaryArtifact(sidecarPath))
            {
                files.Add(DownloadPathResolver.NormalizeDisplayPath(sidecarPath));
                continue;
            }

            if (IsPrimaryAudioFile(sidecarPath))
            {
                continue;
            }

            files.Add(DownloadPathResolver.NormalizeDisplayPath(sidecarPath));
        }
    }

    private static bool IsPrimaryAudioFile(string path)
    {
        if (!IsAudioExtension(path))
        {
            return false;
        }

        var fileName = Path.GetFileNameWithoutExtension(path);
        return !fileName.Contains("cover", StringComparison.OrdinalIgnoreCase)
            && !fileName.Contains("artwork", StringComparison.OrdinalIgnoreCase);
    }

    private static void AddArtistArtworkFilesFromProperty(
        HashSet<string> files,
        string rootPath,
        JsonElement source,
        string propertyName)
    {
        AddArtistArtworkFilesFromRawPath(files, rootPath, ReadStringProperty(source, propertyName));
    }

    private static void AddArtistArtworkFilesFromRawPath(
        HashSet<string> files,
        string rootPath,
        string? artistPath)
    {
        if (string.IsNullOrWhiteSpace(artistPath) || !IsUnderRoot(rootPath, artistPath))
        {
            return;
        }

        var artistIo = DownloadPathResolver.ResolveIoPath(artistPath);
        if (string.IsNullOrWhiteSpace(artistIo) || !Directory.Exists(artistIo))
        {
            return;
        }

        foreach (var artworkPath in TryEnumerateTopLevelArtistSidecars(artistIo))
        {
            if (!DirectoryArtworkSidecarExtensions.Contains(Path.GetExtension(artworkPath)))
            {
                continue;
            }

            files.Add(DownloadPathResolver.NormalizeDisplayPath(artworkPath));
        }
    }

    private static string[] TryEnumerateTopLevelArtistSidecars(string artistIo)
    {
        try
        {
            return Directory.EnumerateFiles(artistIo, "*", SearchOption.TopDirectoryOnly).ToArray();
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static void AddPathsToPayloadMaps(
        PayloadSourceMaps maps,
        string? queueUuid,
        long destinationKey,
        string? qualityBucket,
        HashSet<string> files,
        HashSet<string> roots)
    {
        AddPathsByDestination(
            maps.FilesByDestination,
            maps.FileBucketsByDestination,
            maps.FileOwnersByDestination,
            destinationKey,
            qualityBucket,
            queueUuid,
            files);

        AddPathsByDestination(
            maps.RootsByDestination,
            maps.RootBucketsByDestination,
            maps.RootOwnersByDestination,
            destinationKey,
            qualityBucket,
            queueUuid,
            roots);
    }

    private static void AddPathsByDestination(
        Dictionary<long, HashSet<string>> pathsByDestination,
        Dictionary<long, Dictionary<string, string?>> bucketsByDestination,
        Dictionary<long, Dictionary<string, HashSet<string>>> ownersByDestination,
        long destinationKey,
        string? qualityBucket,
        string? queueUuid,
        HashSet<string> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        if (!pathsByDestination.TryGetValue(destinationKey, out var existingPaths))
        {
            existingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            pathsByDestination[destinationKey] = existingPaths;
        }

        foreach (var path in paths)
        {
            existingPaths.Add(path);
            RememberPathBucket(bucketsByDestination, destinationKey, path, qualityBucket);
            RememberPathOwner(ownersByDestination, destinationKey, path, queueUuid);
        }
    }

    private static void AddFileFromProperty(
        HashSet<string> files,
        string rootPath,
        JsonElement source,
        string propertyName)
    {
        AddFileFromRawPath(files, rootPath, ReadStringProperty(source, propertyName));
    }

    private static void AddFileFromRawPath(
        HashSet<string> files,
        string rootPath,
        string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (!IsUnderRoot(rootPath, value))
        {
            return;
        }

        var ioPath = DownloadPathResolver.ResolveIoPath(value);
        if (string.IsNullOrWhiteSpace(ioPath))
        {
            return;
        }

        var fileName = Path.GetFileName(ioPath);
        if (!Path.HasExtension(fileName) && !IOFile.Exists(ioPath))
        {
            return;
        }

        files.Add(value);
    }

    private static void AddRootFromProperty(
        HashSet<string> roots,
        string rootPath,
        JsonElement source,
        string propertyName)
    {
        AddRootFromRawPath(roots, rootPath, ReadStringProperty(source, propertyName));
    }

    private static void AddRootFromRawPath(
        HashSet<string> roots,
        string rootPath,
        string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (!IsUnderRoot(rootPath, value))
        {
            return;
        }

        var candidate = value;
        var ioPath = DownloadPathResolver.ResolveIoPath(value);
        if (!string.IsNullOrWhiteSpace(ioPath) && !Directory.Exists(ioPath))
        {
            var fileName = Path.GetFileName(ioPath);
            if (Path.HasExtension(fileName))
            {
                var parent = Path.GetDirectoryName(value);
                if (!string.IsNullOrWhiteSpace(parent) && IsUnderRoot(rootPath, parent))
                {
                    candidate = parent;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(candidate))
        {
            roots.Add(candidate);
        }
    }

    private static string? MoveFileUnderRoot(
        string stagingRoot,
        string sourcePath,
        string destinationRoot,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        string? qualityBucket)
    {
        var moveContext = TryResolveMoveFileContext(
            stagingRoot,
            sourcePath,
            destinationRoot,
            qualityBucket);
        if (moveContext is null)
        {
            return null;
        }

        var sourceIo = moveContext.SourceIo;
        var destinationIo = moveContext.DestinationIo;
        var destinationPath = moveContext.DestinationPath;
        var destinationDir = moveContext.DestinationDir;

        var overwritePolicy = string.IsNullOrWhiteSpace(settings.OverwriteFile) ? "y" : settings.OverwriteFile;
        if (string.Equals(sourceIo, destinationPath, StringComparison.OrdinalIgnoreCase))
        {
            return DownloadPathResolver.NormalizeDisplayPath(sourceIo);
        }

        var existingResolution = ResolveExistingDestinationPath(
            sourceIo,
            destinationPath,
            destinationDir ?? destinationIo,
            overwritePolicy);
        if (existingResolution.IsHandled)
        {
            return existingResolution.PathResult;
        }
        destinationPath = existingResolution.DestinationPath;

        MoveFileWithFallback(sourceIo, destinationPath);
        MoveAdjacentSidecarsWithAudio(sourceIo, destinationPath);

        return DownloadPathResolver.NormalizeDisplayPath(destinationPath);
    }

    /// <summary>
    ///     Carries the audio file's sidecars across with it when it moves to the library.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A staged file's lyrics and cover are written beside it, so they share its stem. Moving only
    ///         the audio would strand every one of them in the staging area and leave the library track with
    ///         no artwork and no lyrics - and the staging copy would look like a duplicate of a file that has
    ///         already been dealt with.
    ///     </para>
    ///     <para>
    ///         The extension filter is the same one the duplicate-quarantine path uses, so a move and a
    ///         quarantine agree on what counts as a sidecar. Each sidecar gets its own unique name, because
    ///         the destination may already hold one belonging to a different track.
    ///     </para>
    ///     <para>
    ///         Best-effort by design: a sidecar that cannot travel must never fail the audio move, which is
    ///         the deliverable.
    ///     </para>
    /// </remarks>
    private static void MoveAdjacentSidecarsWithAudio(string sourcePath, string destinationPath)
    {
        var sourceDirectory = Path.GetDirectoryName(sourcePath);
        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
        {
            return;
        }

        var sourceStem = Path.GetFileNameWithoutExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(sourceStem))
        {
            return;
        }

        foreach (var sidecarPath in Directory.EnumerateFiles(sourceDirectory, sourceStem + ".*"))
        {
            var extension = Path.GetExtension(sidecarPath);
            if (!EnhancementReplacementSidecarExtensions.Contains(extension)
                || string.Equals(sidecarPath, destinationPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var sidecarTarget = Path.ChangeExtension(destinationPath, extension);
                var targetDirectory = Path.GetDirectoryName(sidecarTarget);
                if (string.IsNullOrWhiteSpace(targetDirectory))
                {
                    continue;
                }

                // The stem is the pairing. Deriving the name from the audio's FINAL destination is what keeps
                // the two together when the audio itself was renamed to avoid a collision - a sidecar named
                // from the pre-collision name would no longer match, and nothing in the library would pair
                // them. Renaming the sidecar independently, which this used to do, produced exactly that:
                // "01 Track (1).flac" beside "01 Track (1) (1).lrc".
                //
                // So the derived name is used as-is. If it is genuinely occupied, the sidecar stays in staging
                // rather than being renamed into a file nothing will ever pair it with. Overwriting the
                // occupant would destroy another track's lyrics or cover, which is worse than leaving our own
                // behind where a later pass can still see it.
                if (IOFile.Exists(sidecarTarget))
                {
                    continue;
                }

                IOFile.Move(sidecarPath, sidecarTarget);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The audio has already moved. A cover or lyrics file that stayed behind is a lesser
                // problem than a track that did not arrive, and is reported by the sidecar phase itself.
            }
        }
    }

    private static string? ResolveAlreadyMovedPathUnderRoot(
        string stagingRoot,
        string sourcePath,
        string destinationRoot,
        string? qualityBucket)
    {
        var stagingIo = DownloadPathResolver.ResolveIoPath(stagingRoot);
        var sourceIo = DownloadPathResolver.ResolveIoPath(sourcePath);
        var destinationIo = DownloadPathResolver.ResolveIoPath(destinationRoot);
        if (string.IsNullOrWhiteSpace(stagingIo)
            || string.IsNullOrWhiteSpace(sourceIo)
            || string.IsNullOrWhiteSpace(destinationIo)
            || IOFile.Exists(sourceIo)
            || DownloadPathResolver.IsSmbPath(stagingIo)
            || DownloadPathResolver.IsSmbPath(destinationIo)
            || !IsUnderRoot(stagingIo, sourceIo)
            || !TryGetRelativePathUnderRoot(stagingIo, sourceIo, out var relative))
        {
            return null;
        }

        relative = StripLeadingQualityBucket(relative, qualityBucket);
        relative = StripLeadingKnownQualityBucket(relative);
        if (string.IsNullOrWhiteSpace(relative))
        {
            return null;
        }

        var destinationPath = Path.Join(destinationIo, relative);
        return IOFile.Exists(destinationPath)
            ? DownloadPathResolver.NormalizeDisplayPath(destinationPath)
            : null;
    }

    private static MoveFileContext? TryResolveMoveFileContext(
        string stagingRoot,
        string sourcePath,
        string destinationRoot,
        string? qualityBucket)
    {
        var stagingIo = DownloadPathResolver.ResolveIoPath(stagingRoot);
        var destinationIo = DownloadPathResolver.ResolveIoPath(destinationRoot) ?? string.Empty;
        var sourceIo = DownloadPathResolver.ResolveIoPath(sourcePath) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(stagingIo)
            || string.IsNullOrWhiteSpace(destinationIo)
            || string.IsNullOrWhiteSpace(sourceIo))
        {
            return null;
        }

        if (!IOFile.Exists(sourceIo) && TryGetRelativePathUnderRoot(stagingIo, sourceIo, out var sourceRelative))
        {
            var fallbackPath = Path.Join(stagingIo, sourceRelative);
            if (IOFile.Exists(fallbackPath))
            {
                sourceIo = fallbackPath;
            }
        }

        if (!IOFile.Exists(sourceIo)
            || DownloadPathResolver.IsSmbPath(stagingIo)
            || DownloadPathResolver.IsSmbPath(destinationIo)
            || !IsUnderRoot(stagingIo, sourceIo))
        {
            return null;
        }

        if (IsUnderRoot(destinationIo, sourceIo))
        {
            return new MoveFileContext(
                sourceIo,
                destinationIo,
                sourceIo,
                Path.GetDirectoryName(sourceIo));
        }

        if (!TryGetRelativePathUnderRoot(stagingIo, sourceIo, out var relative))
        {
            return null;
        }

        relative = StripLeadingQualityBucket(relative, qualityBucket);
        relative = StripLeadingKnownQualityBucket(relative);
        if (string.IsNullOrWhiteSpace(relative))
        {
            return null;
        }

        var destinationPath = Path.Join(destinationIo, relative);
        var destinationDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(destinationDir))
        {
            Directory.CreateDirectory(destinationDir);
        }

        return new MoveFileContext(
            sourceIo,
            destinationIo,
            destinationPath,
            destinationDir);
    }

    private static (bool IsHandled, string? PathResult, string DestinationPath) ResolveExistingDestinationPath(
        string sourcePath,
        string destinationPath,
        string destinationRoot,
        string overwritePolicy)
    {
        if (!IOFile.Exists(destinationPath))
        {
            return (false, null, destinationPath);
        }

        if (overwritePolicy == "b")
        {
            return (false, null, GetUniqueDestinationPath(destinationRoot, destinationPath));
        }

        if (overwritePolicy == "y" || overwritePolicy == "t")
        {
            return (false, null, destinationPath);
        }

        IOFile.Delete(sourcePath);
        return (true, DownloadPathResolver.NormalizeDisplayPath(destinationPath), destinationPath);
    }

    private static string? ReadStringProperty(JsonElement source, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(source, propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static long? ReadInt64Property(JsonElement source, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(source, propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement source, string propertyName, out JsonElement value)
    {
        if (source.ValueKind == JsonValueKind.Object && !string.IsNullOrWhiteSpace(propertyName))
        {
            foreach (var property in source.EnumerateObject())
            {
                if (!string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static Dictionary<string, string> MoveDirectoryTreeUnderRoot(
        string stagingRoot,
        string moveRoot,
        string destinationRoot,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        string? qualityBucket)
    {
        var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var stagingIo = DownloadPathResolver.ResolveIoPath(stagingRoot);
        var destinationIo = DownloadPathResolver.ResolveIoPath(destinationRoot);
        var moveRootIo = DownloadPathResolver.ResolveIoPath(moveRoot);
        if (string.IsNullOrWhiteSpace(stagingIo) || string.IsNullOrWhiteSpace(destinationIo) || string.IsNullOrWhiteSpace(moveRootIo))
        {
            return moved;
        }

        if (!Directory.Exists(moveRootIo))
        {
            return moved;
        }

        if (DownloadPathResolver.IsSmbPath(stagingIo) || DownloadPathResolver.IsSmbPath(destinationIo))
        {
            return moved;
        }

        if (string.Equals(stagingIo, destinationIo, StringComparison.OrdinalIgnoreCase))
        {
            return moved;
        }

        foreach (var file in Directory.EnumerateFiles(moveRootIo, "*", SearchOption.AllDirectories))
        {
            if (DownloadPathResolver.IsUnderTopLevelIncompleteDirectory(stagingIo, file))
            {
                continue;
            }

            if (IsDownloadTemporaryArtifact(file))
            {
                IOFile.Delete(file);
                continue;
            }

            var sourceDisplay = DownloadPathResolver.NormalizeDisplayPath(file);
            var movedPath = MoveFileUnderRoot(stagingIo, file, destinationIo, settings, qualityBucket);
            if (!string.IsNullOrWhiteSpace(movedPath))
            {
                moved[sourceDisplay] = movedPath;
            }
        }

        if (Directory.Exists(moveRootIo))
        {
            var protectedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (TryShouldPreserveMoveRoot(stagingIo, moveRootIo))
            {
                protectedDirectories.Add(Path.GetFullPath(moveRootIo));
            }

            DeleteEmptyDirectories(moveRootIo, protectedDirectories);
            if (!Directory.EnumerateFileSystemEntries(moveRootIo).Any()
                && !IsProtectedDirectory(moveRootIo, protectedDirectories))
            {
                Directory.Delete(moveRootIo, false);
            }
        }

        return moved;
    }

    private static bool IsDownloadTemporaryArtifact(string path)
    {
        var fileName = Path.GetFileName(path);
        return fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".download", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(
                fileName,
                @"\.(?:candidate-\d+\.)?part(?:\.|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                RegexTimeout);
    }

    private static string GetUniqueDestinationPath(string destinationDir, string destinationPath)
    {
        var filename = Path.GetFileNameWithoutExtension(destinationPath);
        var extension = Path.GetExtension(destinationPath);
        var uniqueFilename = DownloadUtils.GenerateUniqueFilename(destinationDir, filename, extension);
        return Path.Join(destinationDir, uniqueFilename + extension);
    }

    private async Task<string?> ResolveDestinationRootAsync(long? destinationFolderId, CancellationToken cancellationToken)
    {
        if (!_libraryRepository.IsConfigured)
        {
            return null;
        }

        var folders = await _libraryRepository.GetFoldersAsync(cancellationToken);
        if (destinationFolderId.HasValue)
        {
            var explicitFolder = folders.FirstOrDefault(folder => folder.Id == destinationFolderId.Value);
            if (explicitFolder != null && explicitFolder.Enabled)
            {
                return explicitFolder.RootPath;
            }
        }

        return null;
    }

    private static bool IsCompletedStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return false;
        }

        return string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "complete", StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeQualityBucket(string? qualityBucket)
    {
        var normalized = qualityBucket?.Trim().ToLowerInvariant();
        return normalized switch
        {
            "atmos" => "atmos",
            "stereo" => "stereo",
            _ => null
        };
    }

    private static void RememberPathBucket(
        Dictionary<long, Dictionary<string, string?>> bucketsByDestination,
        long destinationKey,
        string path,
        string? qualityBucket)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!bucketsByDestination.TryGetValue(destinationKey, out var byPath))
        {
            byPath = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            bucketsByDestination[destinationKey] = byPath;
        }

        if (!byPath.TryGetValue(path, out var existing) || string.IsNullOrWhiteSpace(existing))
        {
            byPath[path] = qualityBucket;
        }
    }

    private static string? TryResolveBucket(
        Dictionary<long, Dictionary<string, string?>> bucketsByDestination,
        long destinationKey,
        string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (!bucketsByDestination.TryGetValue(destinationKey, out var byPath))
        {
            return null;
        }

        return byPath.TryGetValue(path, out var qualityBucket)
            ? qualityBucket
            : null;
    }

    private static void RememberPathOwner(
        Dictionary<long, Dictionary<string, HashSet<string>>> ownersByDestination,
        long destinationKey,
        string path,
        string? queueUuid)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(queueUuid))
        {
            return;
        }

        if (!ownersByDestination.TryGetValue(destinationKey, out var byPath))
        {
            byPath = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            ownersByDestination[destinationKey] = byPath;
        }

        if (!byPath.TryGetValue(path, out var owners))
        {
            owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            byPath[path] = owners;
        }

        owners.Add(queueUuid);
    }

    private static IReadOnlyCollection<string> ResolvePathOwners(
        Dictionary<long, Dictionary<string, HashSet<string>>> ownersByDestination,
        long destinationKey,
        string path)
    {
        if (string.IsNullOrWhiteSpace(path)
            || !ownersByDestination.TryGetValue(destinationKey, out var byPath)
            || !byPath.TryGetValue(path, out var owners))
        {
            return Array.Empty<string>();
        }

        return owners;
    }

    private async Task PersistFinalDestinationsAsync(
        IReadOnlyList<DownloadQueueItem> items,
        string stagingRoot,
        Dictionary<string, Dictionary<string, string>> transitionsByQueue,
        CancellationToken cancellationToken)
    {
        if (transitionsByQueue.Count == 0)
        {
            return;
        }

        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.QueueUuid)
                || string.IsNullOrWhiteSpace(item.PayloadJson)
                || !transitionsByQueue.TryGetValue(item.QueueUuid, out var transitions)
                || transitions.Count == 0)
            {
                continue;
            }

            if (!TryApplyFinalDestinationTransitions(
                    item.PayloadJson,
                    item.FinalDestinationsJson,
                    stagingRoot,
                    transitions,
                    out var payloadJson,
                    out var finalDestinationsJson))
            {
                continue;
            }

            await _queueRepository.UpdateFinalDestinationsAsync(
                item.QueueUuid,
                finalDestinationsJson,
                payloadJson,
                cancellationToken);
            // Intermediate state only: files moved and destinations persisted, but
            // ingestion into the library is not verified yet. Orchestration
            // finalization owns the terminal "verified" marking after verification;
            // a crash here leaves "moved" rows that recovery re-verifies.
            var placementStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            await _queueRepository.MarkMoveSucceededAsync(item.QueueUuid, cancellationToken);
            DeezSpoTag.Services.Download.Shared.DownloadStageMetrics.Record(
                "placement",
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(placementStarted).TotalMilliseconds);
            // Destination arrival is the Watchlist batch-gate trigger: wake the
            // coordinator now (not after ingestion verification) so it can re-evaluate
            // the gate. Enrichment may be disabled, so this must not wait on it.
            if (_watchlistRunSignal is not null && HasWatchlistContext(item.PayloadJson))
            {
                _watchlistRunSignal.Request(WatchlistWakeReason.Finalization);
            }
        }
    }

    private async Task PersistFinalDestinationsByPayloadLookupAsync(
        IReadOnlyList<DownloadQueueItem> items,
        string stagingRoot,
        IReadOnlyDictionary<string, string> transitions,
        CancellationToken cancellationToken)
    {
        if (transitions.Count == 0)
        {
            return;
        }

        var transitionsByQueue = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.QueueUuid)
                || !IsCompletedStatus(item.Status)
                || string.IsNullOrWhiteSpace(item.PayloadJson))
            {
                continue;
            }

            var trackedPaths = ReadTrackedPayloadPaths(item.PayloadJson);
            if (trackedPaths.Count == 0)
            {
                continue;
            }

            foreach (var transition in transitions)
            {
                if (!IsTrackedTransitionMatch(trackedPaths, transition))
                {
                    continue;
                }

                var perQueue = GetOrCreateQueueTransitions(transitionsByQueue, item.QueueUuid);
                FinalDestinationTracker.RecordPathTransition(perQueue, transition.Key, transition.Value);
            }
        }

        await PersistFinalDestinationsAsync(items, stagingRoot, transitionsByQueue, cancellationToken);
    }

    private static bool IsTrackedTransitionMatch(
        HashSet<string> trackedPaths,
        KeyValuePair<string, string> transition)
    {
        var sourcePath = DownloadPathResolver.NormalizeDisplayPath(transition.Key);
        var destinationPath = DownloadPathResolver.NormalizeDisplayPath(transition.Value);
        return trackedPaths.Contains(sourcePath)
            || trackedPaths.Contains(destinationPath);
    }

    private static Dictionary<string, string> GetOrCreateQueueTransitions(
        Dictionary<string, Dictionary<string, string>> transitionsByQueue,
        string queueUuid)
    {
        if (transitionsByQueue.TryGetValue(queueUuid, out var existing))
        {
            return existing;
        }

        var created = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        transitionsByQueue[queueUuid] = created;
        return created;
    }

    private static HashSet<string> ReadTrackedPayloadPaths(string payloadJson)
    {
        var tracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return tracked;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return tracked;
            }

            var filePath = ReadStringProperty(root, FilePathProperty);
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                tracked.Add(DownloadPathResolver.NormalizeDisplayPath(filePath));
            }

            if (!TryGetPropertyIgnoreCase(root, FilesProperty, out var filesElement)
                || filesElement.ValueKind != JsonValueKind.Array)
            {
                return tracked;
            }

            foreach (var fileElement in filesElement.EnumerateArray())
            {
                if (fileElement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var path = ReadStringProperty(fileElement, "path");
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                tracked.Add(DownloadPathResolver.NormalizeDisplayPath(path));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // ignore malformed payload
        }

        return tracked;
    }

    private static bool TryApplyFinalDestinationTransitions(
        string payloadJson,
        string? existingFinalDestinationsJson,
        string stagingRoot,
        Dictionary<string, string> transitions,
        out string updatedPayloadJson,
        out string? finalDestinationsJson)
    {
        updatedPayloadJson = payloadJson;
        finalDestinationsJson = null;
        if (string.IsNullOrWhiteSpace(payloadJson) || transitions.Count == 0)
        {
            return false;
        }

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(payloadJson) as JsonObject;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }

        if (root == null)
        {
            return false;
        }

        var verifiedTransitions = transitions
            .Where(pair => IsVerifiedFinalTransition(stagingRoot, pair.Key, pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        if (verifiedTransitions.Count == 0)
        {
            return false;
        }

        var finalMap = ReadFinalDestinations(existingFinalDestinationsJson);

        foreach (var transition in verifiedTransitions)
        {
            FinalDestinationTracker.RecordPathTransition(finalMap, transition.Key, transition.Value);
        }

        var changed = false;
        if (TryRewriteStringProperty(root, FilePathProperty, verifiedTransitions))
        {
            changed = true;
        }

        if (TryGetJsonPropertyValueIgnoreCase(root, FilesProperty, out _, out var filesNode)
            && filesNode is JsonArray files)
        {
            foreach (var node in files.OfType<JsonObject>())
            {
                changed |= TryRewriteStringProperty(node, "path", verifiedTransitions);
            }
        }

        finalDestinationsJson = FinalDestinationTracker.Serialize(finalMap);
        root.Remove("FinalDestinations");
        root["finalDestinations"] = BuildFinalDestinationsNode(finalMap);
        updatedPayloadJson = root.ToJsonString();
        return changed;
    }

    private static bool IsVerifiedFinalTransition(string stagingRoot, string sourcePath, string destinationPath)
    {
        var source = DownloadPathResolver.NormalizeDisplayPath(sourcePath);
        var destination = DownloadPathResolver.NormalizeDisplayPath(destinationPath);
        if (string.IsNullOrWhiteSpace(source)
            || string.IsNullOrWhiteSpace(destination)
            || string.Equals(source, destination, StringComparison.OrdinalIgnoreCase)
            || !IOFile.Exists(destination))
        {
            return false;
        }

        var normalizedRoot = DownloadPathResolver.NormalizeDisplayPath(stagingRoot).TrimEnd(Path.DirectorySeparatorChar);
        return !destination.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)
            && !destination.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string> ReadFinalDestinations(string? finalDestinationsJson)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(finalDestinationsJson))
        {
            return map;
        }

        try
        {
            using var document = JsonDocument.Parse(finalDestinationsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return map;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var value = property.Value.GetString();
                if (string.IsNullOrWhiteSpace(property.Name) || string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                map[property.Name] = value;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return map;
        }

        return map;
    }

    private static JsonObject BuildFinalDestinationsNode(IReadOnlyDictionary<string, string> map)
    {
        var node = new JsonObject();
        foreach (var pair in map)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
            {
                continue;
            }

            node[pair.Key] = pair.Value;
        }

        return node;
    }

    private static bool TryRewriteStringProperty(
        JsonObject obj,
        string propertyName,
        IReadOnlyDictionary<string, string> transitions)
    {
        if (!TryGetJsonPropertyValueIgnoreCase(obj, propertyName, out var actualPropertyName, out var node)
            || node is null)
        {
            return false;
        }

        var current = TryReadJsonString(node);
        if (string.IsNullOrWhiteSpace(current))
        {
            return false;
        }

        var rewritten = RewritePath(current, transitions);
        if (string.IsNullOrWhiteSpace(rewritten)
            || string.Equals(current, rewritten, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        obj[actualPropertyName] = rewritten;
        return true;
    }

    private static bool TryGetJsonPropertyValueIgnoreCase(
        JsonObject obj,
        string propertyName,
        out string actualPropertyName,
        out JsonNode? value)
    {
        foreach (var property in obj)
        {
            if (!string.Equals(property.Key, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            actualPropertyName = property.Key;
            value = property.Value;
            return true;
        }

        actualPropertyName = propertyName;
        value = null;
        return false;
    }

    private static string? RewritePath(string? path, IReadOnlyDictionary<string, string> transitions)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        var normalized = DownloadPathResolver.NormalizeDisplayPath(path);
        if (transitions.TryGetValue(normalized, out var mapped))
        {
            return DownloadPathResolver.NormalizeDisplayPath(mapped);
        }

        foreach (var pair in transitions)
        {
            var source = DownloadPathResolver.NormalizeDisplayPath(pair.Key);
            if (string.Equals(source, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return DownloadPathResolver.NormalizeDisplayPath(pair.Value);
            }
        }

        return normalized;
    }

    private static string? TryReadJsonString(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue valueNode && valueNode.TryGetValue<string>(out var value))
        {
            return value;
        }

        return node.ToJsonString().Trim('"');
    }

    private static string StripLeadingQualityBucket(string relativePath, string? qualityBucket)
    {
        var normalizedBucket = NormalizeQualityBucket(qualityBucket);
        if (string.IsNullOrWhiteSpace(normalizedBucket))
        {
            return relativePath;
        }

        var expectedSegment = string.Equals(normalizedBucket, "atmos", StringComparison.OrdinalIgnoreCase)
            ? "Atmos"
            : "Stereo";
        var parts = relativePath.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return relativePath;
        }

        if (!string.Equals(parts[0], expectedSegment, StringComparison.OrdinalIgnoreCase))
        {
            var bucketIndex = Array.FindIndex(
                parts,
                part => string.Equals(part, expectedSegment, StringComparison.OrdinalIgnoreCase));
            if (bucketIndex <= 0)
            {
                return relativePath;
            }

            if (bucketIndex >= parts.Length - 1)
            {
                return string.Empty;
            }

            return Path.Join(parts.Skip(bucketIndex + 1).ToArray());
        }

        if (parts.Length == 1)
        {
            return string.Empty;
        }

        return Path.Join(parts.Skip(1).ToArray());
    }

    private static string StripLeadingKnownQualityBucket(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return relativePath;
        }

        var parts = relativePath.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 1)
        {
            return relativePath;
        }

        if (!IsQualityBucketDirectoryName(parts[0]))
        {
            return relativePath;
        }

        return Path.Join(parts.Skip(1).ToArray());
    }

    private static bool TryShouldPreserveMoveRoot(string stagingIo, string moveRootIo)
    {
        var normalizedStaging = Path.GetFullPath(stagingIo);
        var normalizedMoveRoot = Path.GetFullPath(moveRootIo);
        var parent = Path.GetDirectoryName(normalizedMoveRoot);
        if (string.IsNullOrWhiteSpace(parent))
        {
            return false;
        }

        if (!string.Equals(Path.GetFullPath(parent), normalizedStaging, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IsQualityBucketDirectoryName(Path.GetFileName(normalizedMoveRoot));
    }
}
