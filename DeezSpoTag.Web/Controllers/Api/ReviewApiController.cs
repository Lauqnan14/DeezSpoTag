using System.Text.Json;
using System.Text.Json.Nodes;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.Review;
using Microsoft.AspNetCore.Authorization;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;
using Microsoft.AspNetCore.Mvc;

namespace DeezSpoTag.Web.Controllers.Api;

/// <summary>
/// Review-tab API. Every operation is addressed by review-item id and resolved
/// server-side against the review store: the client never supplies a file path, so
/// the configured review folder is the only tree these endpoints can reach, and the
/// general Tag Editor API stays restricted to library folders.
/// </summary>
[ApiController]
[Route("api/review")]
[Authorize]
[AutoValidateAntiforgeryToken]
public sealed class ReviewApiController : ControllerBase
{
    private readonly ReviewStore _store;
    private readonly QuickTagService _quickTag;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly AutoTagService _autoTagService;
    private readonly AutoTagConfigBuilder _autoTagConfigBuilder;
    private readonly DownloadQueueRepository _queueRepository;
    private readonly AutoTagProfileResolutionService _profileResolutionService;
    private readonly LibraryRepository _libraryRepository;
    private readonly PlaylistWatchReconciler _watchReconciler;
    private readonly ILogger<ReviewApiController> _logger;

    public ReviewApiController(
        ReviewStore store,
        QuickTagService quickTag,
        DeezSpoTagSettingsService settingsService,
        AutoTagService autoTagService,
        AutoTagConfigBuilder autoTagConfigBuilder,
        DownloadQueueRepository queueRepository,
        AutoTagProfileResolutionService profileResolutionService,
        LibraryRepository libraryRepository,
        PlaylistWatchReconciler watchReconciler,
        ILogger<ReviewApiController> logger)
    {
        _store = store;
        _quickTag = quickTag;
        _settingsService = settingsService;
        _autoTagService = autoTagService;
        _autoTagConfigBuilder = autoTagConfigBuilder;
        _queueRepository = queueRepository;
        _profileResolutionService = profileResolutionService;
        _libraryRepository = libraryRepository;
        _watchReconciler = watchReconciler;
        _logger = logger;
    }

    public sealed class ReviewSaveRequest
    {
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public string? Album { get; set; }
        public string? Isrc { get; set; }
    }

    public sealed class ReviewReturnRequest
    {
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public string? Album { get; set; }
        public string? Isrc { get; set; }
        public string? ReleasePreference { get; set; }
        public long? DestinationFolderId { get; set; }
    }

    [HttpGet("items")]
    public async Task<IActionResult> Items(CancellationToken cancellationToken)
    {
        if (!TryResolveReviewRoot(out var reviewRoot, out var rootError))
        {
            return rootError;
        }

        try
        {
            _store.ReconcileRouting();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Review routing reconciliation failed.");
        }

        try
        {
            _store.ImportLegacy(
                reviewRoot,
                path => ToReviewFileTags(ReadCurrentTags(path, reviewRoot)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Legacy review import failed for {Path}", reviewRoot);
        }

        await BackfillWatchlistReviewsAsync(reviewRoot, cancellationToken).ConfigureAwait(false);
        await EnrichDestinationsAsync(cancellationToken).ConfigureAwait(false);
        await EnrichQueuedPreviewsAsync(cancellationToken).ConfigureAwait(false);

        IReadOnlyList<FolderDto>? destinationFolders = null;
        try
        {
            var profileState = await _profileResolutionService
                .LoadNormalizedStateAsync(includeFolders: true, cancellationToken)
                .ConfigureAwait(false);
            destinationFolders = profileState.FoldersById.Values.ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not load destination folders for the review picker.");
        }

        var items = _store.ListPending()
            .Select(item => BuildItemDto(item, reviewRoot, destinationFolders))
            .ToList();
        return Ok(new { items });
    }

    [HttpPost("items/{id}/save")]
    public IActionResult Save(string id, [FromBody] ReviewSaveRequest? request)
    {
        if (!TryResolveReviewRoot(out var reviewRoot, out var rootError))
        {
            return rootError;
        }

        var resolved = ResolvePendingItem(id, reviewRoot, requireFile: true);
        if (resolved.Error != null)
        {
            return resolved.Error;
        }

        try
        {
            ApplyEdits(resolved.Item!, reviewRoot, request?.Title, request?.Artist, request?.Album, request?.Isrc);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BadRequest(new { error = ex.Message });
        }

        var refreshed = _store.GetById(resolved.Item!.Id) ?? resolved.Item!;
        return Ok(BuildItemDto(refreshed, reviewRoot));
    }

    [HttpPost("items/{id}/return")]
    public async Task<IActionResult> Return(
        string id,
        [FromBody] ReviewReturnRequest? request,
        CancellationToken cancellationToken)
    {
        if (!TryResolveReviewRoot(out var reviewRoot, out var rootError))
        {
            return rootError;
        }

        var resolved = ResolvePendingItem(id, reviewRoot, requireFile: true);
        if (resolved.Error != null)
        {
            return resolved.Error;
        }

        var plan = new ReturnPlan(
            resolved.Item!,
            request?.DestinationFolderId,
            request?.Title,
            request?.Artist,
            request?.Album,
            request?.Isrc,
            request?.ReleasePreference);

        var (valid, errors, fatal, stagingRoot) = await ValidateReturnPlansAsync(
            [plan], reviewRoot, cancellationToken).ConfigureAwait(false);
        if (fatal != null)
        {
            return fatal;
        }

        if (errors.Count > 0)
        {
            return StatusCode(errors[0].StatusCode, new { error = errors[0].Error });
        }

        var (job, stageErrors, stageStatusCode) = await StageAndStartGroupAsync(
            valid, stagingRoot, reviewRoot).ConfigureAwait(false);
        if (job == null || stageStatusCode != StatusCodes.Status200OK)
        {
            var error = stageErrors.Count > 0 ? stageErrors[0].Error : "Enrichment did not start.";
            return StatusCode(stageStatusCode, new { error, jobId = job?.Id, status = job?.Status });
        }

        return Ok(new { jobId = job!.Id, status = job.Status });
    }

    private sealed record ReturnPlan(
        ReviewStore.ReviewItem Item,
        long? RequestedDestinationFolderId,
        string? Title,
        string? Artist,
        string? Album,
        string? Isrc,
        string? ReleasePreference);

    private sealed record ValidatedReturnItem(
        ReturnPlan Plan,
        long DestinationFolderId,
        string DestinationRoot,
        TaggingProfile SelectedProfile,
        string ReleasePreference);

    /// <summary>
    /// Shared validation for single and batched returns. Fatal failures (no staging
    /// folder configured, downloads still active) abort everything; destination and
    /// profile problems are reported per item so a batch can name exactly which
    /// files still need attention. Nothing is staged or edited here.
    /// </summary>
    private async Task<(List<ValidatedReturnItem> Valid, List<(string Id, string Error, int StatusCode)> Errors, IActionResult? Fatal, string StagingRoot)>
        ValidateReturnPlansAsync(
            IReadOnlyList<ReturnPlan> plans,
            string reviewRoot,
            CancellationToken cancellationToken)
    {
        var valid = new List<ValidatedReturnItem>();
        var errors = new List<(string Id, string Error, int StatusCode)>();

        if (!ConfiguredDownloadRootResolver.TryResolve(
                _settingsService,
                "Download/Staging folder",
                "Set Settings > Download/Staging folder before returning a file to enrichment.",
                out var stagingRoot,
                out var stagingError))
        {
            return (valid, errors, BadRequest(new { error = stagingError }), string.Empty);
        }

        if (await _queueRepository.HasActiveDownloadsAsync(cancellationToken).ConfigureAwait(false))
        {
            return (valid, errors,
                Conflict(new { error = "Downloads are active. Files cannot be returned to enrichment until the queue is idle." }),
                stagingRoot);
        }

        // Destination recovery for rows flagged before destination capture existed.
        if (plans.Any(plan => plan.Item.DestinationFolderId is not > 0 && plan.RequestedDestinationFolderId is not > 0))
        {
            await EnrichDestinationsAsync(cancellationToken).ConfigureAwait(false);
            plans = plans
                .Select(plan => plan with { Item = _store.GetById(plan.Item.Id) ?? plan.Item })
                .ToList();
        }

        var profileState = await _profileResolutionService
            .LoadNormalizedStateAsync(includeFolders: true, cancellationToken)
            .ConfigureAwait(false);

        foreach (var plan in plans)
        {
            var item = plan.Item;
            var destinationFolderId = plan.RequestedDestinationFolderId is > 0
                ? plan.RequestedDestinationFolderId
                : item.DestinationFolderId;
            if (destinationFolderId is not > 0)
            {
                errors.Add((item.Id,
                    "Choose a destination folder for this file before returning it to enrichment.",
                    StatusCodes.Status422UnprocessableEntity));
                continue;
            }

            if (!profileState.FoldersById.TryGetValue(destinationFolderId.Value, out var destinationFolder)
                || !destinationFolder.Enabled
                || string.IsNullOrWhiteSpace(destinationFolder.RootPath)
                || !LibraryFolderPathSafety.IsMusicFolder(destinationFolder))
            {
                errors.Add((item.Id,
                    "The destination folder for this file no longer exists or is not an enabled music folder.",
                    StatusCodes.Status409Conflict));
                continue;
            }

            var destinationRoot = Path.GetFullPath(destinationFolder.RootPath);
            if (!Directory.Exists(destinationRoot))
            {
                errors.Add((item.Id,
                    "The destination folder for this file is not accessible.",
                    StatusCodes.Status409Conflict));
                continue;
            }

            if (ReviewFileOperations.IsPathUnderRoot(stagingRoot, destinationRoot)
                || ReviewFileOperations.IsPathUnderRoot(destinationRoot, stagingRoot))
            {
                errors.Add((item.Id,
                    "The staging folder and the destination folder cannot overlap.",
                    StatusCodes.Status400BadRequest));
                continue;
            }

            var selectedProfile = AutoTagProfileResolutionService.ResolveFolderProfile(
                profileState,
                destinationFolderId.Value,
                item.ProfileId ?? item.ProfileName);
            if (selectedProfile == null)
            {
                errors.Add((item.Id,
                    "No valid AutoTag profile is assigned to the destination folder for this file.",
                    StatusCodes.Status409Conflict));
                continue;
            }

            var releasePreference = NormalizeReleasePreference(plan.ReleasePreference)
                ?? NormalizeReleasePreference(item.ManualReleasePreference)
                ?? "album";

            valid.Add(new ValidatedReturnItem(plan, destinationFolderId.Value, destinationRoot, selectedProfile, releasePreference));
        }

        return (valid, errors, null, stagingRoot);
    }

    /// <summary>
    /// Applies edits, stages every file of one destination/profile group, and starts
    /// a single enrichment job whose targetFiles are the whole group. Failures are
    /// isolated per item (one locked/unreadable file no longer fails its whole
    /// group); group-level failures roll the staged files back to the review
    /// folder. Rows stay pending until the job is actually running. A 200 status
    /// means the job started — possibly with per-item errors for files that were
    /// skipped.
    /// </summary>
    private async Task<(AutoTagJob? Job, IReadOnlyList<(string Id, string Error)> Errors, int ErrorStatusCode)> StageAndStartGroupAsync(
        IReadOnlyList<ValidatedReturnItem> group,
        string stagingRoot,
        string reviewRoot)
    {
        if (group.Count == 0)
        {
            return (null, new[] { (string.Empty, "No files were selected for return.") }, StatusCodes.Status400BadRequest);
        }

        var first = group[0];
        var destinationFolderId = first.DestinationFolderId;
        var destinationRoot = first.DestinationRoot;
        var selectedProfile = first.SelectedProfile;
        var releasePreference = first.ReleasePreference;
        var staged = new List<(string ItemId, string StagingPath)>();

        void RollbackAll()
        {
            foreach (var (itemId, stagingPath) in staged)
            {
                RollbackStagingMove(itemId, stagingPath, reviewRoot);
            }
        }

        var itemErrors = new List<(string Id, string Error)>();
        var firstItemErrorStatus = StatusCodes.Status200OK;
        foreach (var validated in group)
        {
            var item = validated.Plan.Item;
            try
            {
                ApplyEdits(
                    item,
                    reviewRoot,
                    validated.Plan.Title,
                    validated.Plan.Artist,
                    validated.Plan.Album,
                    validated.Plan.Isrc);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                itemErrors.Add((item.Id, ex.Message));
                if (firstItemErrorStatus == StatusCodes.Status200OK)
                {
                    firstItemErrorStatus = StatusCodes.Status400BadRequest;
                }
                continue;
            }

            var stagingPath = Path.GetFullPath(Path.Join(
                stagingRoot,
                "review-return",
                item.Id,
                Path.GetFileName(item.ReviewPath)));
            try
            {
                stagingPath = MoveFileWithRetry(item.ReviewPath, stagingPath);
                staged.Add((item.Id, stagingPath));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                itemErrors.Add((item.Id, $"A flagged file could not be staged for enrichment: {ex.Message}"));
                if (firstItemErrorStatus == StatusCodes.Status200OK)
                {
                    firstItemErrorStatus = StatusCodes.Status500InternalServerError;
                }
            }
        }

        if (staged.Count == 0)
        {
            return (null, itemErrors, firstItemErrorStatus == StatusCodes.Status200OK
                ? StatusCodes.Status400BadRequest
                : firstItemErrorStatus);
        }

        JsonObject configNode;
        try
        {
            foreach (var (itemId, stagingPath) in staged)
            {
                _store.SetStagingPath(itemId, stagingPath);
            }

            var profileConfigJson = _autoTagConfigBuilder.BuildConfigJson(selectedProfile);
            if (string.IsNullOrWhiteSpace(profileConfigJson)
                || JsonNode.Parse(profileConfigJson) is not JsonObject parsedConfig)
            {
                RollbackAll();
                return (null, WithGroupError(itemErrors, staged, "The destination folder's AutoTag profile has no usable configuration."), StatusCodes.Status400BadRequest);
            }

            configNode = parsedConfig;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The audio is already staged; roll it back so it is never stranded
            // outside the review folder with the row still pointing at review.
            RollbackAll();
            return (null, WithGroupError(itemErrors, staged, $"Enrichment could not be prepared: {ex.Message}"), StatusCodes.Status500InternalServerError);
        }

        configNode.Remove("playlistPath");
        configNode.Remove("isPlaylist");
        configNode.Remove("moveFailed");
        configNode.Remove("moveFailedPath");
        configNode["path"] = stagingRoot;
        configNode["moveSuccess"] = true;
        configNode["moveSuccessPath"] = destinationRoot;
        configNode["includeSubfolders"] = true;
        configNode["materializeToTemplatePath"] = true;
        configNode["organizeSidecarsIntoTemplateFolders"] = true;
        configNode[AutoTagLiterals.ManualReleasePreferenceKey] = releasePreference;
        configNode[AutoTagLiterals.ManualDestinationFolderIdKey] = destinationFolderId;
        configNode[AutoTagLiterals.DestinationFolderIdKey] = destinationFolderId;
        configNode[AutoTagLiterals.DestinationFolderScopesKey] = new JsonArray(new JsonObject
        {
            ["id"] = destinationFolderId,
            ["rootPath"] = destinationRoot
        });
        configNode[AutoTagLiterals.ManualForceFingerprintKey] = true;
        configNode[AutoTagLiterals.LibraryWideEnhancementBatchSizeKey] = 0;
        configNode[AutoTagLiterals.TargetFilesKey] = new JsonArray(
            staged.Select(entry => (JsonNode)JsonValue.Create(entry.StagingPath)).ToArray());

        AutoTagJob? job;
        try
        {
            job = await _autoTagService.StartJob(
                stagingRoot,
                SerializeConfig(configNode),
                new AutoTagService.StartJobOptions(
                    ProfileId: selectedProfile.Id,
                    ProfileName: selectedProfile.Name,
                    RunIntent: AutoTagLiterals.RunIntentManualEnrichment,
                    FolderStructureOverride: selectedProfile.FolderStructure,
                    EnhancementFeature: AutoTagLiterals.EnhancementFeatureManualEnrichment,
                    DestinationFolderId: destinationFolderId,
                    ManualReleasePreference: releasePreference)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RollbackAll();
            return (null, WithGroupError(itemErrors, staged, $"Enrichment did not start: {ex.Message}"), StatusCodes.Status500InternalServerError);
        }

        if (job == null
            || string.Equals(job.Status, AutoTagLiterals.BlockedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(job.Status, AutoTagLiterals.SkippedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(job.Status, AutoTagLiterals.FailedStatus, StringComparison.OrdinalIgnoreCase))
        {
            var error = job?.Error ?? "Enrichment did not start (downloads became active).";
            RollbackAll();
            return (job, WithGroupError(itemErrors, staged, error), StatusCodes.Status409Conflict);
        }

        foreach (var (itemId, stagingPath) in staged)
        {
            try
            {
                _store.MarkReturned(itemId, job.Id, stagingPath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The enrichment job is already running against the staged files;
                // failing to record one return must not roll files back out from
                // under it. Routing reconciliation will surface the row instead.
                _logger.LogWarning(ex, "Review item {ItemId} was returned as job {JobId} but recording the return failed.", itemId, job.Id);
            }
        }

        return (job, itemErrors, StatusCodes.Status200OK);
    }

    private static List<(string Id, string Error)> WithGroupError(
        List<(string Id, string Error)> itemErrors,
        List<(string ItemId, string StagingPath)> staged,
        string message)
    {
        var all = new List<(string Id, string Error)>(itemErrors);
        foreach (var (itemId, _) in staged)
        {
            all.Add((itemId, message));
        }

        return all;
    }

    private static bool IsFileSharingViolation(IOException ex)
        => ex.HResult == -2147024864
           || ex.Message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase);

    private static string MoveFileWithRetry(string sourcePath, string destinationPath)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return ReviewFileOperations.MoveFile(sourcePath, destinationPath);
            }
            catch (IOException ex) when (attempt < 3 && IsFileSharingViolation(ex))
            {
                Thread.Sleep(250 * attempt);
            }
        }
    }

    public sealed class ReviewReturnBatchItemRequest
    {
        public string? Id { get; set; }
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public string? Album { get; set; }
        public string? Isrc { get; set; }
        public string? ReleasePreference { get; set; }
        public long? DestinationFolderId { get; set; }
    }

    public sealed class ReviewReturnBatchRequest
    {
        public List<ReviewReturnBatchItemRequest>? Items { get; set; }
    }

    /// <summary>
    /// Returns every queued file in one enrichment run per destination folder and
    /// profile, instead of one job per file. Validation failures are reported per
    /// item and stage nothing; a group whose job cannot start is rolled back while
    /// the other groups still run.
    /// </summary>
    [HttpPost("return-batch")]
    public async Task<IActionResult> ReturnBatch(
        [FromBody] ReviewReturnBatchRequest? request,
        CancellationToken cancellationToken)
    {
        if (!TryResolveReviewRoot(out var reviewRoot, out var rootError))
        {
            return rootError;
        }

        if (request?.Items is not { Count: > 0 })
        {
            return BadRequest(new { error = "No files were queued for return to enrichment." });
        }

        var plans = new List<ReturnPlan>();
        var errors = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in request.Items)
        {
            var id = entry?.Id?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    errors.Add(new { id, error = "This file was queued more than once." });
                }
                continue;
            }

            var itemError = ResolveBatchItemError(id, reviewRoot, out var item);
            if (itemError != null)
            {
                errors.Add(new { id, error = itemError });
                continue;
            }

            plans.Add(new ReturnPlan(
                item!,
                entry!.DestinationFolderId,
                entry.Title,
                entry.Artist,
                entry.Album,
                entry.Isrc,
                entry.ReleasePreference));
        }

        if (plans.Count == 0)
        {
            return UnprocessableEntity(new { errors });
        }

        var (valid, validationErrors, fatal, stagingRoot) = await ValidateReturnPlansAsync(
            plans, reviewRoot, cancellationToken).ConfigureAwait(false);
        if (fatal != null)
        {
            return fatal;
        }

        foreach (var (id, error, _) in validationErrors)
        {
            errors.Add(new { id, error });
        }

        if (validationErrors.Count > 0)
        {
            return UnprocessableEntity(new { errors });
        }

        var jobs = new List<object>();
        foreach (var group in valid.GroupBy(v => (v.DestinationFolderId, v.SelectedProfile.Id)))
        {
            var groupItems = group.ToList();
            var (job, stageErrors, stageStatusCode) = await StageAndStartGroupAsync(
                groupItems, stagingRoot, reviewRoot).ConfigureAwait(false);
            foreach (var (itemId, stageError) in stageErrors)
            {
                if (!string.IsNullOrWhiteSpace(itemId))
                {
                    errors.Add(new { id = itemId, error = stageError });
                }
            }

            if (job == null || stageStatusCode != StatusCodes.Status200OK)
            {
                if (stageErrors.Count == 0)
                {
                    foreach (var validated in groupItems)
                    {
                        errors.Add(new { id = validated.Plan.Item.Id, error = "Enrichment did not start." });
                    }
                }
                continue;
            }

            jobs.Add(new
            {
                jobId = job!.Id,
                status = job.Status,
                destinationFolderId = group.Key.DestinationFolderId,
                itemIds = groupItems.Select(v => v.Plan.Item.Id).ToArray()
            });
        }

        return Ok(new { jobs, errors });
    }

    private string? ResolveBatchItemError(string id, string reviewRoot, out ReviewStore.ReviewItem? item)
    {
        item = _store.GetById(id);
        if (item == null)
        {
            return "Review item was not found.";
        }

        if (string.Equals(item.Status, ReviewStore.StatusDisregarded, StringComparison.OrdinalIgnoreCase))
        {
            return "This file has been disregarded.";
        }

        if (string.Equals(item.Status, ReviewStore.StatusReturned, StringComparison.OrdinalIgnoreCase))
        {
            return "This file has already been returned to enrichment.";
        }

        if (string.IsNullOrWhiteSpace(item.ReviewPath)
            || !ReviewFileOperations.IsPathUnderRoot(item.ReviewPath, reviewRoot))
        {
            return "The flagged file is outside the configured review folder.";
        }

        if (ReviewFileOperations.IsInDeleteFolder(item.ReviewPath, reviewRoot))
        {
            return "This file is in the review delete folder.";
        }

        if (!System.IO.File.Exists(item.ReviewPath))
        {
            return "The flagged file is missing from the review folder.";
        }

        return null;
    }

    [HttpPost("items/{id}/disregard")]
    public IActionResult Disregard(string id)
    {
        if (!TryResolveReviewRoot(out var reviewRoot, out var rootError))
        {
            return rootError;
        }

        var item = _store.GetById(id);
        if (item == null)
        {
            return NotFound(new { error = "Review item was not found." });
        }

        if (string.Equals(item.Status, ReviewStore.StatusDisregarded, StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new { id = item.Id, status = item.Status });
        }

        if (string.Equals(item.Status, ReviewStore.StatusReturned, StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new { error = "This file has already been returned to enrichment." });
        }

        try
        {
            string? deletePath = null;
            if (System.IO.File.Exists(item.ReviewPath))
            {
                if (!ReviewFileOperations.IsPathUnderRoot(item.ReviewPath, reviewRoot))
                {
                    return BadRequest(new { error = "The flagged file is outside the configured review folder." });
                }

                if (ReviewFileOperations.IsInDeleteFolder(item.ReviewPath, reviewRoot))
                {
                    deletePath = item.ReviewPath;
                }
                else
                {
                    deletePath = ReviewFileOperations.MoveToDisregardFolder(item.ReviewPath, reviewRoot);

                    // Keep a legacy report paired with its audio: it moves along so a
                    // future import can never attach stale details to a new file.
                    var reportPath = Path.ChangeExtension(item.ReviewPath, ".review.txt");
                    if (System.IO.File.Exists(reportPath))
                    {
                        var deleteReportPath = Path.ChangeExtension(deletePath, ".review.txt");
                        ReviewFileOperations.MoveFile(reportPath, deleteReportPath);
                    }
                }
            }

            // Move only. Nothing is deleted here; the user empties the delete folder
            // manually in their file manager.
            _store.MarkDisregarded(item.Id, deletePath ?? item.ReviewPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = ex.Message });
        }

        return Ok(new { id = item.Id, status = ReviewStore.StatusDisregarded });
    }

    [HttpGet("items/{id}/audio")]
    public IActionResult Audio(string id)
    {
        if (!TryResolveReviewRoot(out var reviewRoot, out var rootError))
        {
            return rootError;
        }

        var resolved = ResolvePendingItem(id, reviewRoot, requireFile: true);
        if (resolved.Error != null)
        {
            return resolved.Error;
        }

        try
        {
            var audio = _quickTag.OpenAudio(resolved.Item!.ReviewPath, [reviewRoot]);
            return File(audio.Stream, audio.ContentType, Path.GetFileName(audio.Path), enableRangeProcessing: true);
        }
        catch (FileNotFoundException)
        {
            return NotFound();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Review audio open failed.");
            return NotFound();
        }
    }

    [HttpGet("items/{id}/thumb")]
    public IActionResult Thumb(string id, [FromQuery] int? size)
    {
        if (!TryResolveReviewRoot(out var reviewRoot, out var rootError))
        {
            return rootError;
        }

        var resolved = ResolvePendingItem(id, reviewRoot, requireFile: true);
        if (resolved.Error != null)
        {
            return resolved.Error;
        }

        var requestedSize = Math.Clamp(size ?? 50, 24, 1200);
        try
        {
            var bytes = _quickTag.LoadThumbnail(resolved.Item!.ReviewPath, requestedSize, crop: true, [reviewRoot]);
            return File(bytes, "image/jpeg");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Flagged files are pre-enrichment, so many carry no embedded picture yet.
            // Downloads commonly ship a sibling cover image instead; fall back to the
            // closest cover/folder artwork inside the review folder before giving up.
            if (TryLoadFolderCover(resolved.Item!.ReviewPath, reviewRoot, requestedSize, out var coverBytes))
            {
                return File(coverBytes, "image/jpeg");
            }

            _logger.LogDebug(ex, "Review thumbnail load failed.");
            return NotFound();
        }
    }

    private static readonly string[] FolderCoverStems = ["cover", "folder", "artwork", "front", "album"];
    private static readonly string[] FolderCoverExtensions = [".jpg", ".jpeg", ".png", ".webp", ".gif"];

    /// <summary>
    /// Finds the nearest folder artwork (cover/folder/artwork/front/album image) for an
    /// audio file, walking from the file's directory up to the review root, and returns
    /// it resized/cropped as JPEG. Never looks outside the review root.
    /// </summary>
    internal static bool TryLoadFolderCover(string audioPath, string reviewRoot, int size, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(audioPath) || string.IsNullOrWhiteSpace(reviewRoot))
        {
            return false;
        }

        try
        {
            var rootFull = Path.GetFullPath(reviewRoot);
            var directory = Path.GetDirectoryName(Path.GetFullPath(audioPath));
            while (!string.IsNullOrEmpty(directory)
                   && ReviewFileOperations.IsPathUnderRoot(directory, rootFull))
            {
                var coverPath = Directory.EnumerateFiles(directory)
                    .Where(path =>
                    {
                        var stem = Path.GetFileNameWithoutExtension(path);
                        var extension = Path.GetExtension(path);
                        return FolderCoverStems.Contains(stem, StringComparer.OrdinalIgnoreCase)
                               && FolderCoverExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
                    })
                    .OrderBy(path => Array.IndexOf(FolderCoverStems,
                        FolderCoverStems.First(stem => string.Equals(
                            stem,
                            Path.GetFileNameWithoutExtension(path),
                            StringComparison.OrdinalIgnoreCase))))
                    .ThenBy(path => Array.IndexOf(FolderCoverExtensions, Path.GetExtension(path).ToLowerInvariant()))
                    .FirstOrDefault();

                if (coverPath != null)
                {
                    using var image = Image.Load(coverPath);
                    image.Mutate(ctx => ctx.Resize(new ResizeOptions
                    {
                        Mode = ResizeMode.Crop,
                        Position = AnchorPositionMode.Center,
                        Size = new Size(Math.Clamp(size, 24, 1200), Math.Clamp(size, 24, 1200))
                    }));
                    using var stream = new MemoryStream();
                    image.SaveAsJpeg(stream);
                    bytes = stream.ToArray();
                    return bytes.Length > 0;
                }

                if (string.Equals(directory, rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                directory = Path.GetDirectoryName(directory);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            bytes = [];
            return false;
        }

        return false;
    }

    private sealed record ResolvedItem(ReviewStore.ReviewItem? Item, IActionResult? Error);

    private ResolvedItem ResolvePendingItem(string id, string reviewRoot, bool requireFile)
    {
        var item = _store.GetById(id);
        if (item == null)
        {
            return new ResolvedItem(null, NotFound(new { error = "Review item was not found." }));
        }

        if (string.Equals(item.Status, ReviewStore.StatusDisregarded, StringComparison.OrdinalIgnoreCase))
        {
            return new ResolvedItem(null, Conflict(new { error = "This file has been disregarded." }));
        }

        if (string.Equals(item.Status, ReviewStore.StatusReturned, StringComparison.OrdinalIgnoreCase))
        {
            return new ResolvedItem(null, Conflict(new { error = "This file has already been returned to enrichment." }));
        }

        if (string.IsNullOrWhiteSpace(item.ReviewPath)
            || !ReviewFileOperations.IsPathUnderRoot(item.ReviewPath, reviewRoot))
        {
            return new ResolvedItem(null, BadRequest(new { error = "The flagged file is outside the configured review folder." }));
        }

        if (ReviewFileOperations.IsInDeleteFolder(item.ReviewPath, reviewRoot))
        {
            return new ResolvedItem(null, Conflict(new { error = "This file is in the review delete folder." }));
        }

        if (requireFile && !System.IO.File.Exists(item.ReviewPath))
        {
            return new ResolvedItem(null, NotFound(new { error = "The flagged file is missing from the review folder." }));
        }

        return new ResolvedItem(item, null);
    }

    private bool TryResolveReviewRoot(out string reviewRoot, out IActionResult error)
    {
        reviewRoot = string.Empty;
        error = new EmptyResult();

        string configured;
        try
        {
            configured = _settingsService.LoadSettings().ReviewFolderPath?.Trim() ?? string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = StatusCode(StatusCodes.Status500InternalServerError, new { error = $"Review folder settings could not be loaded: {ex.Message}" });
            return false;
        }

        if (string.IsNullOrWhiteSpace(configured))
        {
            error = BadRequest(new { error = "Review folder is not configured. Set it in Settings > Download Path." });
            return false;
        }

        try
        {
            reviewRoot = Path.GetFullPath(DownloadPathResolver.ResolveIoPath(configured));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = BadRequest(new { error = $"Review folder path is invalid: {ex.Message}" });
            return false;
        }

        return true;
    }

    private sealed record TagSnapshot(
        string? Title,
        string? Artist,
        string? Album,
        string? Isrc,
        double? DurationSeconds,
        int Channels = 0,
        string? ChannelLayout = null);

    private TagSnapshot? ReadCurrentTags(string path, string reviewRoot)
    {
        try
        {
            var dump = _quickTag.Dump(path, includeArtworkData: false, enforceLibraryPathCheck: true, [reviewRoot]);
            var artist = dump.Meta.Artists.Count > 0
                ? string.Join(", ", dump.Meta.Artists)
                : dump.Meta.AlbumArtists.Count > 0
                    ? string.Join(", ", dump.Meta.AlbumArtists)
                    : null;
            return new TagSnapshot(
                dump.Meta.Title,
                artist,
                dump.Meta.Album,
                dump.Meta.Isrc,
                dump.Audio.DurationMs > 0 ? dump.Audio.DurationMs / 1000d : null,
                dump.Audio.Channels,
                dump.Audio.ChannelLayout);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not read current tags for review file.");
            return null;
        }
    }

    private static ReviewStore.ReviewFileTags? ToReviewFileTags(TagSnapshot? snapshot)
        => snapshot == null
            ? null
            : new ReviewStore.ReviewFileTags(snapshot.Title, snapshot.Artist, snapshot.Album, snapshot.Isrc, snapshot.DurationSeconds);

    internal sealed record DestinationOption(long Id, string Label, string Role, bool IsContentMatch);

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".avi", ".webm", ".ts", ".m2ts", ".wmv"
    };

    /// <summary>
    /// Best-effort content kind of the flagged file for destination matching: an
    /// explicit path segment (an "Atmos" folder in the file's own history) wins,
    /// then a video extension, then the audio channel layout (multichannel files
    /// are Atmos content; mono/stereo files are stereo content).
    /// </summary>
    internal static FolderContentRole? DetermineContentKind(int channels, string? channelLayout, string? pathHint)
    {
        if (!string.IsNullOrWhiteSpace(pathHint))
        {
            var segments = pathHint.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Any(segment => segment.Contains(DownloadContentTypes.Atmos, StringComparison.OrdinalIgnoreCase)))
            {
                return FolderContentRole.Atmos;
            }

            if (segments.Any(segment => segment.Contains(DownloadContentTypes.Podcast, StringComparison.OrdinalIgnoreCase)))
            {
                return FolderContentRole.Podcast;
            }

            if (VideoExtensions.Contains(Path.GetExtension(pathHint)))
            {
                return FolderContentRole.Video;
            }
        }

        var layout = channelLayout?.Trim().ToLowerInvariant() ?? string.Empty;
        if (channels >= 6
            || (layout.Length > 0 && layout[0] >= '5' && layout[0] <= '9' && layout.Contains(".1", StringComparison.Ordinal)))
        {
            return FolderContentRole.Atmos;
        }

        if (channels >= 1 && channels <= 2)
        {
            return FolderContentRole.Stereo;
        }

        return layout.Length > 0 ? FolderContentRole.Stereo : null;
    }

    /// <summary>
    /// Enabled music destination folders for the picker, content-match first:
    /// a stereo file lists stereo folders first, an Atmos file lists Atmos folders
    /// first (roles from the folders' own DesiredQuality via
    /// <see cref="FolderContentTypeResolver"/>), then the rest by role and name.
    /// </summary>
    internal static IReadOnlyList<DestinationOption> BuildDestinationOptions(
        IEnumerable<FolderDto> folders,
        FolderContentRole? kind)
    {
        static int RoleRank(string role) => role switch
        {
            "stereo" => 0,
            "atmos" => 1,
            "video" => 2,
            "podcast" => 3,
            _ => 4
        };

        return folders
            .Where(folder => folder.Enabled && LibraryFolderPathSafety.IsMusicFolder(folder))
            .Select(folder =>
            {
                var role = FolderContentTypeResolver.ResolveRole(folder);
                return new DestinationOption(
                    folder.Id,
                    !string.IsNullOrWhiteSpace(folder.DisplayName) ? folder.DisplayName : folder.RootPath,
                    role.ToString().ToLowerInvariant(),
                    kind.HasValue && role == kind.Value);
            })
            .OrderByDescending(option => option.IsContentMatch)
            .ThenBy(option => RoleRank(option.Role))
            .ThenBy(option => option.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private object BuildItemDto(
        ReviewStore.ReviewItem item,
        string reviewRoot,
        IReadOnlyList<FolderDto>? destinationFolders = null)
    {
        var fileMissing = !System.IO.File.Exists(item.ReviewPath);
        var current = fileMissing ? null : ReadCurrentTags(item.ReviewPath, reviewRoot);
        var destinationKnown = item.DestinationFolderId is > 0;

        FolderContentRole? destinationKind = null;
        IReadOnlyList<DestinationOption> destinationOptions = [];
        if (!destinationKnown && destinationFolders != null)
        {
            destinationKind = DetermineContentKind(
                current?.Channels ?? 0,
                current?.ChannelLayout,
                !string.IsNullOrWhiteSpace(item.OriginalPath) ? item.OriginalPath : item.ReviewPath);
            destinationOptions = BuildDestinationOptions(destinationFolders, destinationKind);
        }

        return new
        {
            id = item.Id,
            reason = item.Reason,
            createdAt = item.CreatedAt,
            destinationKnown,
            destinationKind = destinationKind?.ToString().ToLowerInvariant(),
            destinationOptions = destinationOptions.Select(option => new
            {
                id = option.Id,
                label = option.Label,
                role = option.Role,
                contentMatch = option.IsContentMatch
            }),
            fileMissing,
            queued = new
            {
                title = item.SourceTitle ?? current?.Title,
                artist = item.SourceArtist ?? current?.Artist,
                album = item.SourceAlbum ?? current?.Album,
                isrc = item.SourceIsrc ?? current?.Isrc,
                durationSeconds = item.SourceDurationSeconds ?? current?.DurationSeconds
            },
            candidate = new
            {
                title = item.CandidateTitle,
                artist = item.CandidateArtist,
                album = item.CandidateAlbum,
                isrc = item.CandidateIsrc,
                durationSeconds = item.CandidateDurationSeconds
            },
            candidateSource = GetCandidateSource(item),
            flaggedFields = ReviewStore.ComputeEffectiveFlaggedFields(item, ToReviewFileTags(current)),
            queuedPreview = new
            {
                deezerTrackId = item.QueuedDeezerTrackId,
                previewUrl = item.QueuedPreviewUrl
            },
            current = current == null
                ? null
                : new
                {
                    title = current.Title,
                    artist = current.Artist,
                    album = current.Album,
                    isrc = current.Isrc,
                    durationSeconds = current.DurationSeconds
                }
        };
    }

    internal static string GetCandidateSource(ReviewStore.ReviewItem item)
    {
        if (item.RunIntent?.StartsWith("watchlist_finalization", StringComparison.OrdinalIgnoreCase) == true)
        {
            return "finalized_file";
        }

        if (item.Reason?.Contains("Audio fingerprint conflicts with the file's existing identity",
                StringComparison.OrdinalIgnoreCase) == true
            || !string.IsNullOrWhiteSpace(item.LegacyReportPath))
        {
            return "shazam";
        }

        return "candidate";
    }

    private void ApplyEdits(
        ReviewStore.ReviewItem item,
        string reviewRoot,
        string? title,
        string? artist,
        string? album,
        string? isrc)
    {
        var changes = new List<QuickTagChangeRequest>();
        if (title != null)
        {
            changes.Add(new QuickTagChangeRequest { Type = "title", Value = JsonSerializer.SerializeToElement(title) });
        }

        if (artist != null)
        {
            changes.Add(new QuickTagChangeRequest { Type = "artist", Value = JsonSerializer.SerializeToElement(new[] { artist }) });
        }

        if (album != null)
        {
            changes.Add(new QuickTagChangeRequest { Type = "album", Value = JsonSerializer.SerializeToElement(album) });
        }

        if (isrc != null)
        {
            changes.Add(new QuickTagChangeRequest { Type = "isrc", Value = JsonSerializer.SerializeToElement(isrc) });
        }

        if (changes.Count == 0)
        {
            return;
        }

        // A preview stream or a concurrent tag read can hold the file briefly;
        // retry transient sharing violations instead of failing the return.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _quickTag.Save(
                    new QuickTagSaveRequest { Path = item.ReviewPath, Changes = changes },
                    [reviewRoot]);
                break;
            }
            catch (IOException ex) when (attempt < 3 && IsFileSharingViolation(ex))
            {
                Thread.Sleep(250 * attempt);
            }
        }
    }

    private void RollbackStagingMove(string itemId, string stagingPath, string reviewRoot)
    {
        try
        {
            var item = _store.GetById(itemId);
            if (item == null || !System.IO.File.Exists(stagingPath))
            {
                return;
            }

            var destination = ReviewFileOperations.MoveFile(stagingPath, item.ReviewPath);
            if (!string.Equals(destination, item.ReviewPath, StringComparison.OrdinalIgnoreCase))
            {
                _store.UpdateReviewPath(itemId, destination);
            }

            _store.SetStagingPath(itemId, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Rolling a review file back from staging failed; reconciliation will retry it.");
        }
    }

    /// <summary>
    /// Best-effort destination recovery for rows flagged before destination capture
    /// existed: the originating job, then a completed queue item that owned the
    /// original path, then the single folder assigned the recorded profile. Anything
    /// still ambiguous stays unknown instead of guessing.
    /// </summary>
    private async Task EnrichDestinationsAsync(CancellationToken cancellationToken)
    {
        var unknown = _store.ListPending()
            .Where(item => item.DestinationFolderId is not > 0)
            .ToList();
        if (unknown.Count == 0)
        {
            return;
        }

        foreach (var item in unknown)
        {
            if (string.IsNullOrWhiteSpace(item.JobId))
            {
                continue;
            }

            try
            {
                var job = _autoTagService.GetJob(item.JobId);
                if (job?.DestinationFolderId is > 0)
                {
                    _store.UpdateDestinationFolderId(item.Id, job.DestinationFolderId.Value);
                }
                else if (job != null)
                {
                    _store.UpdateProfile(item.Id, job.ProfileId, job.ProfileName);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not enrich review destination from originating job.");
            }
        }

        unknown = _store.ListPending()
            .Where(item => item.DestinationFolderId is not > 0 && !string.IsNullOrWhiteSpace(item.OriginalPath))
            .ToList();
        if (unknown.Count > 0)
        {
            try
            {
                var completed = await _queueRepository.GetCompletedTasksAsync(cancellationToken).ConfigureAwait(false);
                var downloadRoot = ResolveDownloadRootForOwnership();
                foreach (var item in unknown)
                {
                    var originalPath = Path.GetFullPath(item.OriginalPath!);
                    foreach (var queueItem in completed)
                    {
                        var owned = DownloadStagingFileOwnership.ResolveOwnedStagingAudioFiles(
                            queueItem,
                            downloadRoot,
                            requireExisting: false);
                        if (!owned.Any(path => string.Equals(
                                Path.GetFullPath(path),
                                originalPath,
                                StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        var folderId = DownloadStagingFileOwnership.ReadDestinationFolderId(queueItem);
                        if (folderId is > 0)
                        {
                            _store.UpdateDestinationFolderId(item.Id, folderId.Value);
                        }

                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not enrich review destination from completed queue items.");
            }
        }

        unknown = _store.ListPending()
            .Where(item => item.DestinationFolderId is not > 0)
            .ToList();
        if (unknown.Count == 0)
        {
            return;
        }

        try
        {
            var state = await _profileResolutionService
                .LoadNormalizedStateAsync(includeFolders: true, cancellationToken)
                .ConfigureAwait(false);
            foreach (var item in unknown)
            {
                var resolvedProfile = AutoTagProfileResolutionService.ResolveProfileReference(
                    state.Profiles,
                    item.ProfileId ?? item.ProfileName);
                if (resolvedProfile == null)
                {
                    continue;
                }

                var folders = state.FoldersById.Values
                    .Where(folder =>
                        string.Equals(
                            AutoTagProfileResolutionService.ResolveProfileReference(state.Profiles, folder.AutoTagProfileId)?.Id,
                            resolvedProfile.Id,
                            StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (folders.Count == 1)
                {
                    _store.UpdateDestinationFolderId(item.Id, folders[0].Id);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not enrich review destination from profile folders.");
        }
    }

    /// <summary>
    /// Captures the tracklist preview identity of the queued (source) track from the
    /// completed queue item that owned the original file — the Deezer match id the
    /// tracklist resolves its preview through, plus any preview URL on the payload.
    /// Items with neither keep an unavailable queued preview, exactly like tracklist
    /// rows with no Deezer match.
    /// </summary>
    /// <summary>
    /// One review system: watch tracks that finalization marked identity-review
    /// are routed into the Review tab like AutoTag flags (source = monitored
    /// candidate, candidate = finalized local identity, file moved into the
    /// review folder). Idempotent: tracks that already have a pending item for
    /// the same original file are skipped, and already-moved files no longer
    /// exist at their library path.
    /// </summary>
    private async Task BackfillWatchlistReviewsAsync(string reviewRoot, CancellationToken cancellationToken)
    {
        try
        {
            var rows = await _libraryRepository.GetWatchlistReviewImportRowsAsync(cancellationToken).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return;
            }

            var settings = _settingsService.LoadSettings();
            var pendingByOriginalPath = _store.ListPending()
                .Where(item => !string.IsNullOrWhiteSpace(item.OriginalPath))
                .GroupBy(item => Path.GetFullPath(item.OriginalPath!), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            var candidatesByPlaylist = new Dictionary<(string Source, string SourceId), IReadOnlyList<PlaylistTrackCandidate>>();
            List<DownloadQueueItem>? completedTasks = null;
            string? queueDeezerTrackId = null;

            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourcePath = Path.GetFullPath(row.FilePath);

                // Source snapshot: watch-row fields first, then the monitored
                // playlist candidates (cache, then live fetch) — the same
                // snapshot finalization compares against, but only when a
                // snapshot is actually missing.
                var needsSource = !pendingByOriginalPath.TryGetValue(sourcePath, out var existingItem)
                    || string.IsNullOrWhiteSpace(existingItem.SourceTitle);
                PlaylistTrackCandidate? cachedCandidate = null;
                if (needsSource && string.IsNullOrWhiteSpace(row.CandidateTitle))
                {
                    var playlistKey = (row.Source, row.SourceId);
                    if (!candidatesByPlaylist.TryGetValue(playlistKey, out var candidates))
                    {
                        candidates = await _watchReconciler
                            .GetCachedPlaylistTrackCandidatesAsync(row.Source, row.SourceId, cancellationToken)
                            .ConfigureAwait(false);
                        candidatesByPlaylist[playlistKey] = candidates;
                    }

                    cachedCandidate = candidates.FirstOrDefault(candidate =>
                        string.Equals(candidate.TrackSourceId, row.TrackSourceId, StringComparison.OrdinalIgnoreCase));
                    if (cachedCandidate == null)
                    {
                        var liveCandidates = await _watchReconciler
                            .GetPlaylistTrackCandidatesAsync(row.Source, row.SourceId, cancellationToken)
                            .ConfigureAwait(false);
                        if (liveCandidates.Count > 0)
                        {
                            candidatesByPlaylist[playlistKey] = liveCandidates;
                        }

                        cachedCandidate = liveCandidates.FirstOrDefault(candidate =>
                            string.Equals(candidate.TrackSourceId, row.TrackSourceId, StringComparison.OrdinalIgnoreCase));
                    }
                }

                var sourceTitle = !string.IsNullOrWhiteSpace(row.CandidateTitle) ? row.CandidateTitle : cachedCandidate?.Title;
                var sourceArtist = !string.IsNullOrWhiteSpace(row.CandidateArtist) ? row.CandidateArtist : cachedCandidate?.Artist;
                var sourceAlbum = !string.IsNullOrWhiteSpace(row.CandidateAlbum) ? row.CandidateAlbum : cachedCandidate?.Album;
                var sourceIsrc = !string.IsNullOrWhiteSpace(row.CandidateIsrc) ? row.CandidateIsrc : cachedCandidate?.Isrc;
                double? sourceDurationSeconds = row.CandidateDurationMs is int sourceMs
                    ? sourceMs / 1000.0
                    : cachedCandidate?.DurationMs is int cachedMs ? cachedMs / 1000.0 : null;

                // Last automatic source: the completed download queue item that
                // owns this file carries the requested title/artist/ISRC/duration.
                queueDeezerTrackId = null;
                if (needsSource && string.IsNullOrWhiteSpace(sourceTitle))
                {
                    completedTasks ??= (await _queueRepository
                        .GetCompletedTasksAsync(cancellationToken).ConfigureAwait(false)).ToList();
                    var downloadRoot = ResolveDownloadRootForOwnership();
                    foreach (var queueItem in completedTasks)
                    {
                        var owned = DownloadStagingFileOwnership.ResolveOwnedStagingAudioFiles(
                            queueItem,
                            downloadRoot,
                            requireExisting: false);
                        if (!owned.Any(path => string.Equals(
                                Path.GetFullPath(path),
                                sourcePath,
                                StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        sourceTitle ??= queueItem.TrackTitle;
                        sourceArtist ??= queueItem.ArtistName;
                        sourceAlbum ??= ReadPayloadAlbumTitle(queueItem.PayloadJson);
                        sourceIsrc ??= queueItem.Isrc;
                        sourceDurationSeconds ??= queueItem.DurationMs is int queueMs ? queueMs / 1000.0 : null;
                        queueDeezerTrackId = queueItem.DeezerTrackId;
                        break;
                    }
                }

                if (pendingByOriginalPath.TryGetValue(sourcePath, out var existing))
                {
                    // Repair rows routed before their source snapshot existed:
                    // fill it and recompute the highlighted conflicting fields.
                    if (string.IsNullOrWhiteSpace(existing.SourceTitle))
                    {
                        _store.UpdateSourceSnapshot(
                            existing.Id,
                            sourceTitle,
                            sourceArtist,
                            sourceAlbum,
                            sourceIsrc,
                            sourceDurationSeconds);
                    }
                    continue;
                }

                if (ReviewFileOperations.IsPathUnderRoot(sourcePath, reviewRoot)
                    || !System.IO.File.Exists(sourcePath))
                {
                    continue;
                }

                var isDeezerSource = string.Equals(row.Source, "deezer", StringComparison.OrdinalIgnoreCase);
                var item = new ReviewStore.ReviewItem
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Status = ReviewStore.StatusRouting,
                    RunIntent = "watchlist_finalization_backfill",
                    Reason = string.IsNullOrWhiteSpace(row.IdentityReason)
                        ? "Finalized audio identity does not match the monitored playlist track."
                        : row.IdentityReason,
                    OriginalPath = sourcePath,
                    SourceTitle = sourceTitle,
                    SourceArtist = sourceArtist,
                    SourceAlbum = sourceAlbum,
                    SourceIsrc = sourceIsrc,
                    SourceDurationSeconds = sourceDurationSeconds,
                    CandidateTitle = row.LocalTitle,
                    CandidateArtist = row.LocalArtist,
                    CandidateAlbum = row.LocalAlbum,
                    CandidateIsrc = row.LocalIsrc,
                    CandidateDurationSeconds = row.LocalDurationMs is int candidateMs ? candidateMs / 1000.0 : null,
                    QueuedDeezerTrackId = isDeezerSource
                        ? row.TrackSourceId
                        : cachedCandidate?.DeezerId ?? queueDeezerTrackId ?? row.LocalDeezerId
                };

                ReviewRouting.RouteFlaggedFile(_store, item, reviewRoot, settings.DownloadLocation, _logger);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Watchlist review backfill failed.");
        }
    }

    private async Task EnrichQueuedPreviewsAsync(CancellationToken cancellationToken)
    {
        var unknown = _store.ListPending()
            .Where(item => string.IsNullOrWhiteSpace(item.QueuedDeezerTrackId)
                           && string.IsNullOrWhiteSpace(item.QueuedPreviewUrl)
                           && !string.IsNullOrWhiteSpace(item.OriginalPath))
            .ToList();
        if (unknown.Count == 0)
        {
            return;
        }

        try
        {
            var completed = await _queueRepository.GetCompletedTasksAsync(cancellationToken).ConfigureAwait(false);
            var downloadRoot = ResolveDownloadRootForOwnership();
            foreach (var item in unknown)
            {
                var originalPath = Path.GetFullPath(item.OriginalPath!);
                foreach (var queueItem in completed)
                {
                    var owned = DownloadStagingFileOwnership.ResolveOwnedStagingAudioFiles(
                        queueItem,
                        downloadRoot,
                        requireExisting: false);
                    if (!owned.Any(path => string.Equals(
                            Path.GetFullPath(path),
                            originalPath,
                            StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    _store.UpdateQueuedPreview(
                        item.Id,
                        string.IsNullOrWhiteSpace(queueItem.DeezerTrackId) ? null : queueItem.DeezerTrackId,
                        ReadPayloadPreviewUrl(queueItem.PayloadJson));
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not enrich queued preview identity from completed queue items.");
        }
    }

    internal static string? ReadPayloadAlbumTitle(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            foreach (var key in new[] { "Album", "album", "AlbumTitle", "albumTitle" })
            {
                if (!root.TryGetProperty(key, out var value))
                {
                    continue;
                }

                if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    return value.GetString();
                }

                if (value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var nestedKey in new[] { "Title", "title", "Name", "name" })
                    {
                        if (value.TryGetProperty(nestedKey, out var nested)
                            && nested.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(nested.GetString()))
                        {
                            return nested.GetString();
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    internal static string? ReadPayloadPreviewUrl(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var key in new[] { "PreviewUrl", "previewUrl", "Preview", "preview" })
            {
                if (document.RootElement.TryGetProperty(key, out var value)
                    && value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    return value.GetString();
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    private string ResolveDownloadRootForOwnership()
    {
        try
        {
            var configured = _settingsService.LoadSettings().DownloadLocation?.Trim();
            if (!string.IsNullOrWhiteSpace(configured))
            {
                return Path.GetFullPath(DownloadPathResolver.ResolveIoPath(configured));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Download root unavailable while enriching review destinations.");
        }

        return Directory.GetCurrentDirectory();
    }

    private static string? NormalizeReleasePreference(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "album" => "album",
            "single" => "single",
            _ => null
        };

    private static string SerializeConfig(JsonObject configNode)
        => configNode.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
}
