using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using System.ComponentModel.DataAnnotations;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Library;
using System.Linq;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeezSpoTag.Core.Security;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Web.Services;

namespace DeezSpoTag.Web.Controllers;

[Authorize]
[AutoValidateAntiforgeryToken]
public class ActivitiesController : Controller
{
    private const string CompletedStatus = "completed";
    private const string CompleteStatus = "complete";
    private const string CanceledStatus = "canceled";
    private const string CancelledStatus = "cancelled";
    private const string DownloadingStatus = "downloading";
    private const string FailedStatus = "failed";
    private const string SkippedStatus = "skipped";
    private const string QueuedStatus = "queued";
    private const string InQueueStatus = "inqueue";
    private const string PausedStatus = "paused";
    private const string ResolvingStatus = "resolving";
    private const string RetryingStatus = "retrying";
    private const string RunningStatus = "running";
    private const string FinishedStatus = "finished";
    private const string DownloadFinishedStatus = "download finished";
    private const string DoneStatus = "done";
    private const string SuccessStatus = "success";
    private const string ErrorStatus = "error";
    private const string UnavailableStatus = "unavailable";
    private const string UiQueuedStatus = "queued";
    private const string UiCompleteStatus = "complete";
    private const string ManualUnavailableImageUrl = "/images/unavailable/unavailable.jpg";
    private const string DefaultCoverImageUrl = "/images/default-cover.png";
    private const string DownloadNotFoundMessage = "Download not found in queue";
    private const string DeezerSource = "deezer";
    private const string ArtistKey = "artist";
    private const string QualityTitleKey = "Quality";
    private const string FilesField = "files";
    private const int ActivitiesTerminalItemLimit = 200;
    private static readonly string[] CompletedActivityStatuses =
    [
        CompletedStatus,
        CompleteStatus,
        FinishedStatus,
        DownloadFinishedStatus,
        DoneStatus,
        SuccessStatus,
        SkippedStatus
    ];
    private static readonly string[] CanceledActivityStatuses = [CanceledStatus, CancelledStatus];
    private readonly ILogger<ActivitiesController> _logger;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly DownloadQueueRepository _queueRepository;
    private readonly IDeezSpoTagListener _deezspotagListener;
    private readonly IActivityLogWriter _activityLog;
    private readonly IServiceProvider _serviceProvider;

    public ActivitiesController(
        ILogger<ActivitiesController> logger,
        DeezSpoTagSettingsService settingsService,
        DownloadQueueRepository queueRepository,
        IDeezSpoTagListener deezspotagListener,
        IActivityLogWriter activityLog,
        IServiceProvider serviceProvider)
    {
        _logger = logger;
        _settingsService = settingsService;
        _queueRepository = queueRepository;
        _deezspotagListener = deezspotagListener;
        _activityLog = activityLog;
        _serviceProvider = serviceProvider;
    }

    public IActionResult Index()
    {
        ViewData["Title"] = "Activities";
        return View();
    }

    [HttpGet("~/api/library/playlists/manual-unavailable")]
    public async Task<IActionResult> GetManualUnavailable(CancellationToken cancellationToken)
    {
        var repository = _serviceProvider.GetRequiredService<LibraryRepository>();
        if (!repository.IsConfigured)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Library database is not configured.");
        }

        var tracks = await repository.GetManualUnavailableTracksAsync(cancellationToken);
        return Ok(new { imageUrl = ManualUnavailableImageUrl, count = tracks.Count, tracks });
    }

    [HttpGet("~/api/library/playlists/manual-unavailable/summary")]
    public async Task<IActionResult> GetManualUnavailableSummary(CancellationToken cancellationToken)
    {
        var repository = _serviceProvider.GetRequiredService<LibraryRepository>();
        if (!repository.IsConfigured)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Library database is not configured.");
        }

        var count = await repository.GetManualUnavailableCountAsync(cancellationToken);
        return Ok(new { imageUrl = ManualUnavailableImageUrl, count });
    }

    [HttpGet("~/api/library/playlists/manual-unavailable/tracklist")]
    public async Task<IActionResult> GetManualUnavailableTracklist(CancellationToken cancellationToken)
    {
        var repository = _serviceProvider.GetRequiredService<LibraryRepository>();
        if (!repository.IsConfigured)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Library database is not configured.");
        }

        var tracks = await repository.GetManualUnavailableTracksAsync(cancellationToken);
        return Ok(new
        {
            title = "Unavailable Tracks",
            name = "Unavailable Tracks",
            description = "Manual downloads that were unavailable from enabled sources.",
            creator = new { name = "DeezSpoTag" },
            cover_big = ManualUnavailableImageUrl,
            cover_xl = ManualUnavailableImageUrl,
            picture = ManualUnavailableImageUrl,
            nb_tracks = tracks.Count,
            tracks = tracks.Select(MapManualUnavailableTrack)
        });
    }

    [HttpDelete("~/api/library/playlists/manual-unavailable/{id:long}")]
    public async Task<IActionResult> DeleteManualUnavailable(long id, CancellationToken cancellationToken)
    {
        var repository = _serviceProvider.GetRequiredService<LibraryRepository>();
        if (!repository.IsConfigured)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Library database is not configured.");
        }

        var deleted = await repository.DeleteManualUnavailableTrackAsync(id, cancellationToken);
        return deleted
            ? Ok(new { success = true, deleted = true })
            : NotFound("Unavailable track record not found.");
    }

    internal static object MapManualUnavailableTrack(ManualUnavailableTrackDto track, int index)
    {
        // A row here is a track, not a playlist tile. ManualUnavailableImageUrl belongs to the
        // "Unavailable Tracks" card and header; painting it over every row destroyed the one piece
        // of metadata the record actually had. Unknown stays an empty string rather than becoming
        // the playlist image, which would claim artwork the record never had.
        var coverUrl = FirstNonEmpty(track.CoverUrl) ?? string.Empty;
        var durationMs = track.DurationMs is > 0 ? track.DurationMs.Value : 0;
        return new
        {
            id = track.DeezerId ?? track.QueueUuid,
            manualUnavailableId = track.Id,
            queueUuid = track.QueueUuid,
            title = track.Title,
            artist = new { name = track.Artist },
            artistName = track.Artist,
            album = new
            {
                title = string.IsNullOrWhiteSpace(track.Album) ? "Unknown" : track.Album,
                cover_medium = coverUrl,
                cover_big = coverUrl
            },
            albumArtist = track.AlbumArtist,
            duration = (int)Math.Round(durationMs / 1000d, MidpointRounding.AwayFromZero),
            durationMs = durationMs,
            track_total = track.TrackTotal is > 0 ? track.TrackTotal.Value : 0,
            disk_number = track.DiscNumber is > 0 ? track.DiscNumber.Value : 0,
            disk_total = track.DiscTotal is > 0 ? track.DiscTotal.Value : 0,
            release_date = FirstNonEmpty(track.ReleaseDate) ?? string.Empty,
            // Carried as true / false / null. Coalescing an unknown to false would file a track that
            // nobody reported as clean under an explicit rating the record never stated.
            explicit_lyrics = track.Explicit,
            preview = string.Empty,
            link = track.SourceUrl ?? string.Empty,
            sourceUrl = track.SourceUrl ?? string.Empty,
            sourceTrackId = track.QueueUuid,
            track_position = track.TrackNumber is > 0 ? track.TrackNumber.Value : index + 1,
            deezerId = track.DeezerId,
            spotifyId = track.SpotifyId,
            appleId = track.AppleId,
            qobuzId = track.QobuzId,
            tidalId = track.TidalId,
            amazonId = track.AmazonId,
            isrc = track.Isrc,
            quality = track.Quality,
            contentType = string.IsNullOrWhiteSpace(track.ContentType) ? "music" : track.ContentType,
            destinationFolderId = track.DestinationFolderId,
            expectedFinalPath = track.ExpectedFinalPath,
            reason = track.Reason,
            firstUnavailableAtUtc = track.FirstUnavailableAtUtc,
            addedAtUtc = track.AddedAtUtc,
            nextRetryAtUtc = track.NextRetryAtUtc,
            retryInUtc = track.NextRetryAtUtc
        };
    }

    [HttpGet]
    public async Task<IActionResult> GetDownloadQueue()
    {
        try
        {
            var queueData = await GetEngineQueueAsync();
            var refreshStatus = await _serviceProvider
                .GetRequiredService<DeezSpoTag.Web.Services.MediaServerRefreshOutboxService>()
                .GetStatusAsync(HttpContext.RequestAborted);
            return Json(new
            {
                success = true,
                data = queueData,
                mediaServerRefresh = new
                {
                    pending = refreshStatus.Pending,
                    running = refreshStatus.Processing,
                    retryWaiting = refreshStatus.Retry
                }
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error getting download queue");
            return ErrorJson("Failed to load download queue.");
        }
    }

    [HttpPost]
    public async Task<IActionResult> PauseTask([FromBody] CancelDownloadRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        try
        {
            var item = await _queueRepository.GetByUuidAsync(request.Uuid, HttpContext.RequestAborted);
            if (item == null)
            {
                return NotFound(DownloadNotFoundMessage);
            }

            var activityStatus = GetActivityStatus(item.Status);
            if (IsTerminalActivityStatus(activityStatus))
            {
                return BadRequest("Completed, failed, or canceled downloads cannot be paused.");
            }

            if (activityStatus != ActivityStatus.Paused)
            {
                // Route every pausable state through the app so the retry schedule is cleared and
                // the user-pause intent is recorded. A raw status write would strand a scheduled
                // retry and let the processor overwrite the pause with a terminal state.
                await GetDeezSpoTagApp().PauseDownloadAsync(request.Uuid);
            }

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Paused download {Uuid}", LogSanitizer.OneLine(request.Uuid));
            }
            return Json(new { success = true, message = "Download paused" });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error pausing download {Uuid}", LogSanitizer.OneLine(request.Uuid));
            return ErrorJson("Failed to pause download.");
        }
    }

    [HttpPost]
    public async Task<IActionResult> ResumeTask([FromBody] CancelDownloadRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        try
        {
            var item = await _queueRepository.GetByUuidAsync(request.Uuid, HttpContext.RequestAborted);
            if (item == null)
            {
                return NotFound(DownloadNotFoundMessage);
            }

            var activityStatus = GetActivityStatus(item.Status);
            if (activityStatus == ActivityStatus.Paused)
            {
                await _queueRepository.UpdateStatusAsync(request.Uuid, QueuedStatus, error: null, cancellationToken: HttpContext.RequestAborted);
            }
            else if (IsTerminalActivityStatus(activityStatus))
            {
                return BadRequest("Completed, failed, or canceled downloads cannot be resumed.");
            }
            else
            {
                return BadRequest("Only paused downloads can be resumed.");
            }

            await GetDeezSpoTagApp().EnsureQueueProcessorRunningAsync();
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Resumed download {Uuid}", LogSanitizer.OneLine(request.Uuid));
            }
            return Json(new { success = true, message = "Download resumed" });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error resuming download {Uuid}", LogSanitizer.OneLine(request.Uuid));
            return ErrorJson("Failed to resume download.");
        }
    }

    [HttpPost]
    public async Task<IActionResult> CancelTask([FromBody] CancelDownloadRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        try
        {
            var item = await _queueRepository.GetByUuidAsync(request.Uuid, HttpContext.RequestAborted);
            if (item == null)
            {
                return NotFound(DownloadNotFoundMessage);
            }

            if (!CanCancelActivityItem(item))
            {
                return BadRequest("Only active downloads can be canceled.");
            }

            await GetDeezSpoTagApp().CancelDownloadAsync(request.Uuid);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Cancelled download {Uuid}", LogSanitizer.OneLine(request.Uuid));
            }
            return Json(new { success = true, message = "Download cancelled" });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error cancelling download {Uuid}", LogSanitizer.OneLine(request.Uuid));
            return ErrorJson("Failed to cancel download.");
        }
    }

    [HttpPost]
    public async Task<IActionResult> ClearCompleted()
        => await ClearByStatusesAsync(
            CompletedActivityStatuses,
            abandonPendingWatchlistClaims: false,
            "completed",
            "Completed downloads cleared",
            "No completed downloads to clear",
            "Failed to clear completed downloads.");

    [HttpPost]
    public async Task<IActionResult> ClearCanceled()
        => await ClearByStatusesAsync(
            CanceledActivityStatuses,
            abandonPendingWatchlistClaims: true,
            "canceled",
            "Canceled downloads cleared",
            "No canceled downloads to clear",
            "Failed to clear canceled downloads.");

    private async Task<IActionResult> ClearByStatusesAsync(
        IReadOnlyCollection<string> statuses,
        bool abandonPendingWatchlistClaims,
        string logLabel,
        string successMessage,
        string emptyMessage,
        string errorMessage)
    {
        try
        {
            var statusSet = new HashSet<string>(statuses, StringComparer.OrdinalIgnoreCase);
            var beforeTasks = (await _queueRepository.GetTasksAsync(cancellationToken: HttpContext.RequestAborted))
                .Where(item => !string.IsNullOrWhiteSpace(item.QueueUuid)
                    && item.Status is not null
                    && statusSet.Contains(item.Status.Trim()))
                .ToList();
            var hidden = await _queueRepository.MarkActivitiesClearedByStatusesAsync(
                statuses,
                HttpContext.RequestAborted);
            var deleted = await _queueRepository.DeleteClearableByStatusesAsync(
                statuses,
                HttpContext.RequestAborted);
            if (deleted > 0 && beforeTasks.Count > 0)
            {
                var remainingUuids = (await _queueRepository.GetTasksAsync(cancellationToken: HttpContext.RequestAborted))
                    .Select(static item => item.QueueUuid)
                    .Where(static uuid => !string.IsNullOrWhiteSpace(uuid))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var removedUuids = beforeTasks
                    .Select(static item => item.QueueUuid)
                    .Where(uuid => !remainingUuids.Contains(uuid))
                    .ToList();
                await ClearWatchlistQueueStateForRemovedQueueItemsAsync(
                    abandonPendingWatchlistClaims ? removedUuids : [],
                    abandonPendingWatchlistClaims ? [] : removedUuids,
                    HttpContext.RequestAborted);
            }
            if (hidden > 0 || deleted > 0)
            {
                _deezspotagListener.SendRemovedFinishedDownloads();
            }

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Cleared {LogLabel} downloads (removed={Deleted})", logLabel, deleted);
            }
            return Json(new
            {
                success = true,
                message = deleted > 0
                    ? successMessage
                    : hidden > 0
                        ? $"{hidden} download(s) are hidden until their destination move completes; use Clear to remove them."
                        : emptyMessage,
                deleted,
                hidden
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error clearing {LogLabel} downloads", logLabel);
            return ErrorJson(errorMessage);
        }
    }

    [HttpPost]
    public async Task<IActionResult> PauseAll()
    {
        try
        {
            await GetDeezSpoTagApp().PauseQueueAsync();
            await _queueRepository.PauseQueuedAsync();
            _logger.LogInformation("Paused all downloads");
            return Json(new { success = true, message = "All downloads paused" });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error pausing all downloads");
            return ErrorJson("Failed to pause all downloads.");
        }
    }

    [HttpPost]
    public async Task<IActionResult> ResumeAll()
    {
        try
        {
            await _queueRepository.ResumePausedAsync();
            await GetDeezSpoTagApp().EnsureQueueProcessorRunningAsync();
            _logger.LogInformation("Resumed all downloads");
            return Json(new { success = true, message = "All downloads resumed" });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error resuming all downloads");
            return ErrorJson("Failed to resume all downloads.");
        }
    }

    [HttpPost]
    public async Task<IActionResult> CancelAll()
    {
        try
        {
            var tasks = await _queueRepository.GetTasksAsync(cancellationToken: HttpContext.RequestAborted);
            var (canceled, failed) = await CancelActivityItemsAsync(tasks, "CancelAll");

            if (failed > 0)
            {
                _logger.LogWarning("CancelAll completed with partial failures (canceled={Canceled}, failed={Failed})", canceled, failed);
            }
            else
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("Cancelled all downloads (canceled={Canceled})", canceled);
                }
            }

            return Json(new
            {
                success = true,
                message = failed > 0
                    ? $"Canceled {canceled} download(s). {failed} item(s) could not be canceled."
                    : "All downloads cancelled",
                canceled,
                failed
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error cancelling all downloads");
            return ErrorJson("Failed to cancel all downloads.");
        }
    }

    [HttpPost]
    public async Task<IActionResult> DeleteFailed([FromBody] CancelDownloadRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        try
        {
            var item = await _queueRepository.GetByUuidAsync(request.Uuid);
            if (item == null)
            {
                return NotFound(DownloadNotFoundMessage);
            }

            if (!CanDeleteActivityItem(item))
            {
                return BadRequest("Only failed, unavailable, or canceled downloads can be deleted");
            }

            // Delete first and only hide the row once it is really gone. Hiding up front would make a
            // refused delete look successful while leaving an invisible row that still blocks dedupe
            // and can be resurrected by the retry, fallback or post-download recovery paths.
            var deleted = await _queueRepository.DeleteClearableByUuidAsync(request.Uuid);
            if (deleted == 0)
            {
                return Conflict(
                    "Download cannot be removed until its destination move has completed. "
                    + "Use Clear to hide it from this list for now.");
            }

            await _queueRepository.MarkActivitiesClearedByUuidAsync(request.Uuid, HttpContext.RequestAborted);
            await ClearWatchlistQueueStateForRemovedQueueItemsAsync(
                [request.Uuid],
                [],
                HttpContext.RequestAborted);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Removed failed download {Uuid} from queue", LogSanitizer.OneLine(request.Uuid));
            }
            _deezspotagListener.SendRemovedFromQueue(request.Uuid);
            return Json(new { success = true, message = "Download removed from queue", deleted });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error removing failed download {Uuid}", LogSanitizer.OneLine(request.Uuid));
            return ErrorJson("Failed to remove download from queue.");
        }
    }

    [HttpPost]
    public async Task<IActionResult> RetryFailed([FromBody] CancelDownloadRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        try
        {
            if (string.IsNullOrWhiteSpace(request.Uuid))
            {
                return BadRequest("UUID is required");
            }

            var item = await _queueRepository.GetByUuidAsync(request.Uuid);
            if (item == null)
            {
                return NotFound(DownloadNotFoundMessage);
            }

            if (!CanRetryActivityItem(item))
            {
                return BadRequest("Only failed, unavailable, canceled, or partially failed completed downloads can be retried");
            }

            var retryQueued = await GetDeezSpoTagApp().RetryDownloadAsync(request.Uuid, cancellationToken: HttpContext.RequestAborted);
            if (!retryQueued)
            {
                return BadRequest("Retry blocked: this download does not have a valid queue payload.");
            }

            var updated = await _queueRepository.GetByUuidAsync(request.Uuid, HttpContext.RequestAborted);
            var resolvedEngine = updated?.Engine ?? item.Engine ?? string.Empty;
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Retried download: {Uuid} (engine={Engine})",
                    LogSanitizer.OneLine(request.Uuid),
                    LogSanitizer.OneLine(resolvedEngine));
            }
            _activityLog.Info($"Retry queued: {request.Uuid} engine={resolvedEngine}");
            return Json(new { success = true, message = "Download retry initiated successfully", originalUuid = request.Uuid, newUuid = request.Uuid, engine = resolvedEngine });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error retrying download {Uuid}", LogSanitizer.OneLine(request.Uuid));
            _activityLog.Error($"Retry failed: {request.Uuid} {ex.Message}");
            return ErrorJson("Failed to retry download.");
        }
    }

    [HttpPost]
    public async Task<IActionResult> MonitorUnavailable([FromBody] CancelDownloadRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        try
        {
            if (string.IsNullOrWhiteSpace(request.Uuid))
            {
                return BadRequest("UUID is required");
            }

            var item = await _queueRepository.GetByUuidAsync(request.Uuid, HttpContext.RequestAborted);
            if (item == null)
            {
                return NotFound(DownloadNotFoundMessage);
            }

            if (!IsMonitorableUnavailableActivityItem(item))
            {
                return BadRequest("Only unavailable downloads can be monitored.");
            }

            var payload = ParsePayload(item.PayloadJson);
            NormalizePayloadKeys(payload);
            if (IsWatchlistQueuePayload(payload))
            {
                return BadRequest("Monitored playlist unavailable tracks use the existing watchlist unavailable tracking.");
            }

            var repository = _serviceProvider.GetRequiredService<LibraryRepository>();
            if (!repository.IsConfigured)
            {
                return BadRequest("Library database is not configured.");
            }

            var saved = await repository.UpsertManualUnavailableTrackAsync(
                BuildManualUnavailableTrackInput(item, payload),
                HttpContext.RequestAborted);
            if (saved is null)
            {
                return StatusCode(500, "Failed to monitor unavailable track.");
            }

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Added unavailable manual download {Uuid} to unavailable playlist.", LogSanitizer.OneLine(request.Uuid));
            }

            return Json(new { success = true, message = "Unavailable track monitored.", track = saved });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error monitoring unavailable download {Uuid}", LogSanitizer.OneLine(request.Uuid));
            return ErrorJson("Failed to monitor unavailable track.");
        }
    }

    [HttpPost]
    public async Task<IActionResult> ClearAll()
    {
        try
        {
            var tasks = await _queueRepository.GetTasksAsync(cancellationToken: HttpContext.RequestAborted);
            var (canceled, cancelFailed) = await CancelActivityItemsAsync(tasks, "ClearAll");
            var hidden = await _queueRepository.MarkTerminalActivitiesClearedAsync(HttpContext.RequestAborted);
            var deleted = await _queueRepository.DeleteClearableAllAsync(HttpContext.RequestAborted);
            if (deleted > 0)
            {
                var remainingUuids = (await _queueRepository.GetTasksAsync(cancellationToken: HttpContext.RequestAborted))
                    .Select(static item => item.QueueUuid)
                    .Where(static uuid => !string.IsNullOrWhiteSpace(uuid))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var removedItems = tasks
                    .Where(item => !string.IsNullOrWhiteSpace(item.QueueUuid)
                        && !remainingUuids.Contains(item.QueueUuid))
                    .ToList();
                await ClearWatchlistQueueStateForRemovedQueueItemsAsync(
                    removedItems
                        .Where(static item => GetActivityStatus(item.Status) != ActivityStatus.Complete)
                        .Select(static item => item.QueueUuid),
                    removedItems
                        .Where(static item => GetActivityStatus(item.Status) == ActivityStatus.Complete)
                        .Select(static item => item.QueueUuid),
                    HttpContext.RequestAborted);
            }

            if (hidden > 0 || deleted > 0 || canceled > 0)
            {
                _deezspotagListener.SendRemovedAllDownloads(null);
            }

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Cleared all downloads from queue (removed={Deleted}, hidden={Hidden}, canceled={Canceled}, cancelFailed={CancelFailed})",
                    deleted,
                    hidden,
                    canceled,
                    cancelFailed);
            }

            var changed = hidden > 0 || deleted > 0 || canceled > 0;
            var message = changed ? "All downloads cleared" : "Queue is already empty";
            if (cancelFailed > 0)
            {
                message = $"Cleared queue entries and canceled {canceled} active download(s). {cancelFailed} active item(s) could not be canceled.";
            }
            else if (hidden > 0)
            {
                message = $"Cleared {deleted} download(s) and canceled {canceled} active download(s). "
                    + $"{hidden} completed download(s) are hidden until their destination move completes.";
            }

            return Json(new
            {
                success = true,
                message,
                deleted,
                hidden,
                canceled,
                cancelFailed
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error clearing all downloads");
            return ErrorJson("Failed to clear all downloads.");
        }
    }

    [HttpGet]
    public IActionResult GetAccountInfo()
    {
        return Json(new { success = true, data = new Dictionary<string, object>() });
    }

    private async Task<Dictionary<string, object>> GetEngineQueueAsync()
    {
        var settings = _settingsService.LoadSettings();
        var selectedItems = await _queueRepository.GetActivitiesTasksAsync(
            ActivitiesTerminalItemLimit,
            HttpContext.RequestAborted);
        var monitoredUnavailableQueueUuids = await GetManualUnavailableQueueUuidSetAsync(HttpContext.RequestAborted);
        var verificationStore = _serviceProvider.GetService<PublicApiSessionVerificationStore>();
        // Per-provider session state: a verification recorded on one provider (Amazon) must not
        // silence a failure caused by another (Tidal), and a session that is currently usable
        // counts as recovered even when its last recorded verification predates the failure.
        var verifiedAtBySlug = new Dictionary<string, DateTimeOffset?>(StringComparer.OrdinalIgnoreCase);
        var usableSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (verificationStore is not null)
        {
            foreach (var slug in PublicApiSessionVerificationStore.PublicApiSlugs)
            {
                verifiedAtBySlug[slug] = verificationStore.GetLastVerifiedAtUtc(slug);
            }
        }

        var sessionCoordinator = _serviceProvider.GetService<ZarzSignedSessionCoordinator>();
        if (sessionCoordinator is not null)
        {
            foreach (var slug in PublicApiSessionVerificationStore.PublicApiSlugs)
            {
                if (await sessionCoordinator.PeekUsableSessionAsync(slug, HttpContext.RequestAborted))
                {
                    usableSlugs.Add(slug);
                }
            }
        }

        var queue = new Dictionary<string, Dictionary<string, object?>>();
        var queueOrder = new List<string>();

        foreach (var item in selectedItems)
        {
            if (string.IsNullOrWhiteSpace(item.QueueUuid))
            {
                continue;
            }

            var payload = BuildQueuePayload(
                item, settings, monitoredUnavailableQueueUuids, verifiedAtBySlug, usableSlugs);
            queue[item.QueueUuid] = payload;
            queueOrder.Add(item.QueueUuid);
        }

        return new Dictionary<string, object>
        {
            ["queue"] = queue,
            ["queueOrder"] = queueOrder
        };
    }

    private async Task<HashSet<string>> GetManualUnavailableQueueUuidSetAsync(CancellationToken cancellationToken)
    {
        var repository = _serviceProvider.GetService<LibraryRepository>();
        if (repository == null || !repository.IsConfigured)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var records = await repository.GetManualUnavailableTracksAsync(cancellationToken);
        return records
            .Select(record => record.QueueUuid)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsTerminalQueueStatus(string? status)
    {
        return IsTerminalActivityStatus(GetActivityStatus(status));
    }

    private static bool IsTerminalActivityStatus(ActivityStatus status)
    {
        return status is ActivityStatus.Complete
            or ActivityStatus.Unavailable
            or ActivityStatus.Failed
            or ActivityStatus.Canceled;
    }

    private static bool CanPauseActivityItem(DownloadQueueItem item)
    {
        return GetActivityStatus(item.Status) is ActivityStatus.Queued
            or ActivityStatus.Running
            or ActivityStatus.Retrying;
    }

    private static bool CanResumeActivityItem(DownloadQueueItem item)
    {
        return GetActivityStatus(item.Status) == ActivityStatus.Paused;
    }

    private static bool CanCancelActivityItem(DownloadQueueItem item)
    {
        return GetActivityStatus(item.Status) is ActivityStatus.Queued
            or ActivityStatus.Running
            or ActivityStatus.Paused
            or ActivityStatus.Retrying;
    }

    private async Task ClearWatchlistQueueStateForRemovedQueueItemsAsync(
        IEnumerable<string> abandonedQueueUuids,
        IEnumerable<string> completedQueueUuids,
        CancellationToken cancellationToken)
    {
        var abandoned = abandonedQueueUuids
            .Where(static uuid => !string.IsNullOrWhiteSpace(uuid))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var completed = completedQueueUuids
            .Where(static uuid => !string.IsNullOrWhiteSpace(uuid))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (abandoned.Count == 0 && completed.Count == 0)
        {
            return;
        }

        var repository = _serviceProvider.GetService<LibraryRepository>();
        if (repository is null || !repository.IsConfigured)
        {
            return;
        }

        try
        {
            if (abandoned.Count > 0)
            {
                await repository.ClearWatchlistQueueOwnershipForRemovedQueueUuidsAsync(
                    abandoned,
                    abandonPendingClaims: true,
                    cancellationToken);
            }

            if (completed.Count > 0)
            {
                await repository.ClearWatchlistQueueOwnershipForRemovedQueueUuidsAsync(
                    completed,
                    abandonPendingClaims: false,
                    cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The queue rows are already gone, so the clear itself succeeded; only
            // the Watchlist ownership update failed. Run the same removed-queue
            // recovery used at startup/app admission right now (it derives the
            // removed uuids from the live queue, so it also covers partial updates
            // above), instead of leaving stale failed ownership behind until the
            // next restart.
            _logger.LogWarning(
                ex,
                "Cleared {AbandonedCount} abandoned and {CompletedCount} completed queue row(s), but Watchlist ownership could not be updated directly; running removed-queue recovery",
                abandoned.Count,
                completed.Count);
            try
            {
                var reconciler = _serviceProvider.GetService<PlaylistWatchReconciler>();
                if (reconciler is not null)
                {
                    await reconciler.RecoverInvalidPendingWatchClaimsAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception recoveryEx) when (recoveryEx is not OperationCanceledException)
            {
                _logger.LogWarning(
                    recoveryEx,
                    "Removed-queue Watchlist recovery after clear also failed; startup/admission reconciliation will retry it");
            }
        }
    }

    private async Task<(int Canceled, int Failed)> CancelActivityItemsAsync(
        IEnumerable<DownloadQueueItem> tasks,
        string operation)
    {
        var canceled = 0;
        var failed = 0;
        var app = GetDeezSpoTagApp();

        foreach (var task in tasks)
        {
            if (string.IsNullOrWhiteSpace(task.QueueUuid))
            {
                continue;
            }

            if (!CanCancelActivityItem(task))
            {
                continue;
            }

            try
            {
                await app.CancelDownloadAsync(task.QueueUuid);
                canceled++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                _logger.LogWarning(
                    ex,
                    "Failed to cancel download during {Operation} {Uuid}",
                    operation,
                    LogSanitizer.OneLine(task.QueueUuid));
            }
        }

        return (canceled, failed);
    }

    private static bool CanRetryActivityItem(DownloadQueueItem item)
    {
        var activityStatus = GetActivityStatus(item.Status);
        return activityStatus is ActivityStatus.Failed or ActivityStatus.Unavailable or ActivityStatus.Canceled
            || (activityStatus == ActivityStatus.Complete && (item.Failed ?? 0) > 0);
    }

    private static bool CanDeleteActivityItem(DownloadQueueItem item)
    {
        return GetActivityStatus(item.Status) is ActivityStatus.Failed or ActivityStatus.Unavailable or ActivityStatus.Canceled;
    }

    private static bool CanClearActivityItem(DownloadQueueItem item)
    {
        return IsTerminalActivityStatus(GetActivityStatus(item.Status));
    }

    // Monitor eligibility is evidence-based: only rows persisted as unavailable whose
    // saved plan/history proves absence for the enabled selection offer monitoring. A
    // "failed" row whose error text merely mentions unavailability is exactly how a
    // timeout or auth failure got mis-filed as a catalogue miss, and an unavailable row
    // without conclusive saved outcomes offers nothing to monitor.
    private static bool IsMonitorableUnavailableActivityItem(DownloadQueueItem item)
    {
        if (GetActivityStatus(item.Status) != ActivityStatus.Unavailable)
        {
            return false;
        }

        var payload = QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson ?? string.Empty);
        var plan = DownloadExecutionPlan.Read(payload);
        if (plan.Count == 0)
        {
            return false;
        }

        List<FallbackAttempt> history;
        try
        {
            history = (payload["FallbackHistory"] ?? payload["fallbackHistory"])
                ?.Deserialize<List<FallbackAttempt>>() ?? [];
        }
        catch (JsonException)
        {
            return false;
        }

        return FallbackFailureClassifier.IsPlanUnavailable(
            plan, history, QueueSourceSettingsSnapshot.ReadFromPayload(payload),
            QueueSourceSettingsSnapshot.ReadRetryGeneration(payload));
    }

    private DeezSpoTag.Services.Download.Shared.DeezSpoTagApp GetDeezSpoTagApp()
        => _serviceProvider.GetRequiredService<DeezSpoTag.Services.Download.Shared.DeezSpoTagApp>();

    private static Dictionary<string, object?> BuildQueuePayload(
        DownloadQueueItem item,
        DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings,
        IReadOnlySet<string>? monitoredUnavailableQueueUuids = null,
        IReadOnlyDictionary<string, DateTimeOffset?>? verifiedAtBySlug = null,
        IReadOnlySet<string>? usableSlugs = null)
    {
        var parsedPayload = ParsePayload(item.PayloadJson);
        NormalizePayloadKeys(parsedPayload);
        var payload = parsedPayload.ToDictionary(
            entry => entry.Key,
            entry => (object?)entry.Value,
            parsedPayload.Comparer);
        payload["rawStatus"] = item.Status;
        payload["status"] = IsMonitorableUnavailableActivityItem(item)
            ? UnavailableStatus
            : MapStatusForUi(item.Status);
        payload["progress"] = item.Progress ?? 0;
        payload["downloaded"] = item.Downloaded ?? 0;
        payload["failed"] = item.Failed ?? 0;
        payload["engine"] = item.Engine;
        payload["uuid"] = item.QueueUuid;
        payload["canPause"] = CanPauseActivityItem(item);
        payload["canResume"] = CanResumeActivityItem(item);
        payload["canCancel"] = CanCancelActivityItem(item);
        payload["canRetry"] = CanRetryActivityItem(item);
        payload["canDelete"] = CanDeleteActivityItem(item);
        payload["canClear"] = CanClearActivityItem(item);
        payload["canMonitorUnavailable"] = CanMonitorUnavailableItem(item, parsedPayload, monitoredUnavailableQueueUuids);
        if (!string.IsNullOrWhiteSpace(item.Error))
        {
            payload["error"] = item.Error;
        }
        payload["failureMessage"] = BuildDownloadFailureMessage(
            item.PayloadJson, item.Status, item.Error, item.UpdatedAt, verifiedAtBySlug, usableSlugs, item.Engine);
        // Additive retry state comes from persisted scheduler columns, never from message prose.
        payload["retryAttemptCount"] = item.RetryAttemptCount;
        payload["retryNextAtUtc"] = item.RetryNextAtUtc?.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        // A failed row whose durable counter is at or beyond the cap is exhausted even when the
        // cap is zero: no automatic retry timer remains, only explicit manual recovery.
        payload["retryExhausted"] = string.Equals(item.Status, FailedStatus, StringComparison.OrdinalIgnoreCase)
            && item.RetryAttemptCount >= Math.Max(0, settings.MaxRetries);
        payload["failureDetails"] = BuildFailureDetails(item.PayloadJson);
        payload["displayOutcome"] = ResolveQueueDisplayOutcome(item);
        if (!payload.TryGetValue("quality", out var quality) || quality is null || string.IsNullOrWhiteSpace(quality.ToString()))
        {
            payload["quality"] = ResolveSourceQuality(item.Engine, settings);
        }
        return payload;
    }

    /// <summary>
    /// The badge-only plan's additive outcome projection for one queue row. Kept as a thin
    /// adapter so callers use the item's persisted evidence without re-parsing it themselves.
    /// </summary>
    private static string? ResolveQueueDisplayOutcome(DownloadQueueItem item)
        => ResolveDisplayOutcome(item.PayloadJson, item.Status);

    /// <summary>
    /// Audio identities only. Artwork, lyrics and artist ids are deliberately excluded so a
    /// saved presentation id can never masquerade as validated audio acquisition identity.
    /// </summary>
    private static IReadOnlyDictionary<string, string> ReadAcceptedAudioIdentities(JsonObject payload)
    {
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static string? Read(JsonObject payload, string canonical, string legacy)
        {
            foreach (var key in new[] { canonical, legacy })
            {
                if (payload[key] is JsonValue value && value.TryGetValue<string>(out var text)
                    && !string.IsNullOrWhiteSpace(text))
                {
                    return text.Trim();
                }
            }
            return null;
        }

        void Add(string canonical, string legacy)
        {
            var value = Read(payload, canonical, legacy);
            if (!string.IsNullOrWhiteSpace(value)) ids[canonical] = value;
        }

        Add("AmazonId", "amazonId");
        Add("QobuzId", "qobuzId");
        Add("QobuzTrackId", "qobuzTrackId");
        Add("TidalId", "tidalId");
        Add("DeezerId", "deezerId");
        Add("AppleId", "appleId");
        Add("SpotifyId", "spotifyId");
        Add("SoundCloudId", "soundcloudId");
        return ids;
    }

    /// <summary>
    /// Project the stored row into the product outcome shown by the existing badge. This is
    /// display semantics only: the raw lifecycle status, action flags and scheduler columns
    /// are carried unchanged by BuildQueuePayload. Normal lifecycle states have no outcome.
    /// </summary>
    private static string? ResolveDisplayOutcome(string? payloadJson, string status)
    {
        var activityStatus = GetActivityStatus(status);
        if (activityStatus is ActivityStatus.Queued or ActivityStatus.Running or ActivityStatus.Paused
            or ActivityStatus.Complete or ActivityStatus.Canceled)
        {
            return null;
        }

        var payload = QueuePreResolutionPayload.ParseOrEmpty(payloadJson);
        List<DeezSpoTag.Services.Download.Fallback.FallbackAttempt> history;
        try
        {
            history = (payload["FallbackHistory"] ?? payload["fallbackHistory"])
                ?.Deserialize<List<DeezSpoTag.Services.Download.Fallback.FallbackAttempt>>() ?? [];
        }
        catch (JsonException)
        {
            return activityStatus == ActivityStatus.Unavailable ? UnavailableStatus : FailedStatus;
        }

        var generation = QueueSourceSettingsSnapshot.ReadRetryGeneration(payload);
        var snapshot = QueueSourceSettingsSnapshot.ReadFromPayload(payload);

        // Unavailable is considered FIRST, and only through the existing whole-plan reducer:
        // every enabled saved step needs a conclusive current-generation answer.
        if ((activityStatus is ActivityStatus.Failed or ActivityStatus.Unavailable)
            && DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.IsPlanUnavailable(
                DownloadExecutionPlan.Read(payload), history, snapshot, generation))
        {
            return UnavailableStatus;
        }

        // An unanswered lookup/identity/coverage step keeps the row Unresolved even when
        // another step recorded a known-ID acquisition failure.
        if (DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.IsUnresolvedDisplayOutcome(
                history, generation, ReadAcceptedAudioIdentities(payload)))
        {
            return "unresolved";
        }

        return activityStatus == ActivityStatus.Unavailable ? UnavailableStatus : FailedStatus;
    }

    /// <summary>
    /// Current-generation route evidence for the client, without credentials, bodies or secrets.
    /// Legacy attempts with no evidence simply contribute no rows.
    /// </summary>
    private static IReadOnlyList<Dictionary<string, object?>> BuildFailureDetails(string? payloadJson)
    {
        var payload = QueuePreResolutionPayload.ParseOrEmpty(payloadJson);
        var generation = QueueSourceSettingsSnapshot.ReadRetryGeneration(payload);
        List<DeezSpoTag.Services.Download.Fallback.FallbackAttempt> history;
        try
        {
            history = (payload["FallbackHistory"] ?? payload["fallbackHistory"])
                ?.Deserialize<List<DeezSpoTag.Services.Download.Fallback.FallbackAttempt>>() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }

        var steps = DownloadExecutionPlan.Read(payload)
            .ToDictionary(step => step.StepId, StringComparer.OrdinalIgnoreCase);
        var rows = new List<Dictionary<string, object?>>();
        foreach (var attempt in DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier
            .CurrentGenerationAttempts(history, generation))
        {
            steps.TryGetValue(attempt.StepId, out var step);
            foreach (var route in attempt.LookupEvidence ?? [])
            {
                rows.Add(new Dictionary<string, object?>
                {
                    ["stepId"] = attempt.StepId,
                    ["engine"] = step?.Engine,
                    ["quality"] = step?.Quality,
                    ["routeKey"] = route.RouteKey,
                    ["failureClass"] = route.FailureClass,
                    ["httpStatusCode"] = route.HttpStatusCode,
                    ["attemptStage"] = attempt.FailureStage,
                    ["attemptHttpStatusCode"] = attempt.HttpStatusCode,
                    ["providerContract"] = string.IsNullOrWhiteSpace(attempt.ProviderContract)
                        ? null
                        : DeezSpoTag.Core.Security.LogSanitizer.OneLine(attempt.ProviderContract, 160),
                    ["detail"] = string.IsNullOrWhiteSpace(route.Detail)
                        ? null
                        : DeezSpoTag.Core.Security.LogSanitizer.OneLine(route.Detail, 160),
                    ["retryAfterUtc"] = route.RetryAfterUtc?.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
                });
            }
        }

        return rows;
    }

    private static string? BuildDownloadFailureMessage(
        string? payloadJson,
        string status,
        string? error,
        DateTimeOffset? failedAtUtc = null,
        IReadOnlyDictionary<string, DateTimeOffset?>? verifiedAtBySlug = null,
        IReadOnlySet<string>? usableSlugs = null,
        string? rowEngine = null)
    {
        if (GetActivityStatus(status) is not (ActivityStatus.Failed or ActivityStatus.Unavailable or ActivityStatus.Retrying))
            return null;

        var payload = QueuePreResolutionPayload.ParseOrEmpty(payloadJson ?? string.Empty);
        var plan = DownloadExecutionPlan.Read(payload);
        // The card judges the walk the item is actually executing: attempts of the current
        // retry generation. Earlier generations stay in the stored history and logs as
        // diagnostics - a finished generation's terminal answer is not this attempt's verdict.
        var retryGeneration = QueueSourceSettingsSnapshot.ReadRetryGeneration(payload);
        List<FallbackAttempt> history;
        try
        {
            history = FallbackFailureClassifier.CurrentGenerationAttempts(
                (payload["FallbackHistory"] ?? payload["fallbackHistory"])
                    ?.Deserialize<List<FallbackAttempt>>() ?? [],
                retryGeneration).ToList();
            var snapshot = (payload["SourceSettingsSnapshot"] ?? payload["sourceSettingsSnapshot"])
                ?.Deserialize<QueueSourceSettingsSnapshot>();
            if (snapshot is not null)
            {
                var savedSettings = snapshot.ApplyTo(new DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings());
                plan = plan.Where(step => step is not null
                    && DownloadSourceOrder.IsSourceQualityEnabled(savedSettings, step.Engine, step.Quality)).ToList();
                if (plan.Count == 0) return null;
            }
        }
        catch (JsonException) { return null; }

        IEnumerable<FallbackAttempt?> outcomes = plan.Count > 0
            ? plan.Where(step => step is not null).Select(step => history.LastOrDefault(attempt => attempt is not null
                && string.Equals(attempt.StepId, step.StepId, StringComparison.OrdinalIgnoreCase)))
            : history.TakeLast(1);

        // A "Session verification needed" warning is only justified while a public provider the
        // failure involved still needs its session. Attribute the warning to exactly the steps
        // whose outcome was a verification/authentication failure (for plan-less rows, the row's
        // engine), and suppress only when every attributed provider is currently usable or was
        // verified at/after the failure. A verification on one provider (Amazon) must not
        // silence another provider's failure (Tidal), and a provider whose step failed for a
        // non-verification reason must not keep the warning visible.
        var verificationProviders = ResolveVerificationRequiredProviders(plan, outcomes, rowEngine);
        var verificationRecovered = verificationProviders.Count > 0
            && verificationProviders.All(slug => IsPublicProviderRecovered(
                slug, failedAtUtc, verifiedAtBySlug, usableSlugs));

        if (outcomes.Any(attempt => attempt?.ErrorClass is FallbackFailureClassifier.ProviderVerificationRequired
            or FallbackFailureClassifier.AuthenticationRequired)
            && !verificationRecovered)
            return "Session verification needed";

        if (FallbackFailureClassifier.IsPlanUnavailable(plan, history, snapshot: null, retryGeneration))
            return outcomes.Any(attempt => attempt?.ErrorClass == FallbackFailureClassifier.QualityBelowRequested)
                ? "Quality unavailable" : "Unavailable among the enabled services";

        // A transport failure or missing mapping is not evidence that a recording is unavailable.
        // Keep those diagnostics in the stored error/history and logs, not on the download card.
        if (plan.Count == 0 && history.Count == 0)
        {
            var reason = FallbackFailureClassifier.Classify(new InvalidOperationException(error ?? string.Empty));
            if (reason is FallbackFailureClassifier.ProviderVerificationRequired or FallbackFailureClassifier.AuthenticationRequired)
            {
                var rowProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                AddPublicProvider(rowProviders, rowEngine);
                var rowRecovered = rowProviders.Count > 0
                    && rowProviders.All(slug => IsPublicProviderRecovered(
                        slug, failedAtUtc, verifiedAtBySlug, usableSlugs));
                if (!rowRecovered)
                {
                    return "Session verification needed";
                }
            }

            if (reason == FallbackFailureClassifier.QualityBelowRequested)
                return "Quality unavailable";
        }
        return null;
    }

    private static readonly IReadOnlySet<string> PublicProviderSlugs =
        new HashSet<string>(PublicApiSessionVerificationStore.PublicApiSlugs, StringComparer.OrdinalIgnoreCase);

    private static IReadOnlySet<string> ResolveVerificationRequiredProviders(
        List<FallbackPlanStep> plan,
        IEnumerable<FallbackAttempt?> outcomes,
        string? rowEngine)
    {
        var involved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var attempts = outcomes as ICollection<FallbackAttempt?> ?? outcomes.ToList();
        if (plan.Count > 0)
        {
            // The outcomes sequence is parallel to the non-null plan steps: each entry is that
            // step's latest recorded attempt. Only steps whose conclusion demanded verification
            // attribute the warning.
            var stepIndex = 0;
            foreach (var step in plan)
            {
                if (step is null)
                {
                    continue;
                }

                var attempt = stepIndex < attempts.Count ? attempts.ElementAt(stepIndex) : null;
                if (attempt?.ErrorClass is FallbackFailureClassifier.ProviderVerificationRequired
                    or FallbackFailureClassifier.AuthenticationRequired)
                {
                    AddPublicProvider(involved, step.Engine);
                }

                stepIndex++;
            }
        }
        else if (attempts.Any(attempt => attempt?.ErrorClass is FallbackFailureClassifier.ProviderVerificationRequired
            or FallbackFailureClassifier.AuthenticationRequired))
        {
            // History entries carry no engine of their own; the row's engine column is the
            // available attribution for plan-less rows.
            AddPublicProvider(involved, rowEngine);
        }

        return involved;
    }

    private static void AddPublicProvider(HashSet<string> involved, string? engine)
    {
        if (string.IsNullOrWhiteSpace(engine))
        {
            return;
        }

        if (PublicProviderSlugs.Contains(engine))
        {
            involved.Add(engine.Trim().ToLowerInvariant());
        }
    }

    private static bool IsPublicProviderRecovered(
        string slug,
        DateTimeOffset? failedAtUtc,
        IReadOnlyDictionary<string, DateTimeOffset?>? verifiedAtBySlug,
        IReadOnlySet<string>? usableSlugs)
    {
        // A currently usable session is definitive: the provider is reachable right now, even
        // when its last recorded verification predates this failure.
        if (usableSlugs?.Contains(slug) == true)
        {
            return true;
        }

        return verifiedAtBySlug?.TryGetValue(slug, out var verifiedAt) == true
            && verifiedAt is { } verified
            && failedAtUtc is { } failedAt
            && verified >= failedAt;
    }

    private static bool CanMonitorUnavailableItem(
        DownloadQueueItem item,
        IReadOnlyDictionary<string, object> payload,
        IReadOnlySet<string>? monitoredUnavailableQueueUuids)
        => IsMonitorableUnavailableActivityItem(item)
            && !IsWatchlistQueuePayload(payload)
            && (monitoredUnavailableQueueUuids == null || !monitoredUnavailableQueueUuids.Contains(item.QueueUuid));

    private static bool IsWatchlistQueuePayload(IReadOnlyDictionary<string, object> payload)
        => !string.IsNullOrWhiteSpace(GetPayloadString(payload, "watchlistSource", "WatchlistSource"))
            || !string.IsNullOrWhiteSpace(GetPayloadString(payload, "watchlistPlaylistId", "WatchlistPlaylistId"))
            || !string.IsNullOrWhiteSpace(GetPayloadString(payload, "watchlistOrigin", "WatchlistOrigin"));

    internal static ManualUnavailableTrackUpsertInput BuildManualUnavailableTrackInput(
        DownloadQueueItem item,
        IReadOnlyDictionary<string, object> payload)
        => new(
            item.QueueUuid,
            FirstNonEmpty(GetPayloadString(payload, "title", "Title"), item.TrackTitle, "Unknown Track")!,
            FirstNonEmpty(GetPayloadString(payload, "artist", "Artist"), item.ArtistName, "Unknown Artist")!,
            GetPayloadString(payload, "album", "Album"),
            GetPayloadString(payload, "albumArtist", "AlbumArtist", "album_artist"),
            ResolveUnavailableCoverUrl(payload),
            ResolveUnavailableDurationMs(item, payload),
            GetPositivePayloadInt32(payload, "TrackNumber", "trackNumber", "SpotifyTrackNumber", "spotifyTrackNumber"),
            GetPositivePayloadInt32(payload, "TrackTotal", "trackTotal", "SpotifyTotalTracks", "spotifyTotalTracks"),
            GetPositivePayloadInt32(payload, "DiscNumber", "discNumber", "SpotifyDiscNumber", "spotifyDiscNumber"),
            GetPositivePayloadInt32(payload, "DiscTotal", "discTotal"),
            GetPayloadString(payload, "ReleaseDate", "releaseDate", "release_date"),
            GetNullablePayloadBoolean(payload, "Explicit", "explicit", "explicit_lyrics"),
            FirstNonEmpty(GetPayloadString(payload, "isrc", "Isrc"), item.Isrc),
            FirstNonEmpty(GetPayloadString(payload, "engine", "Engine"), item.Engine),
            GetPayloadString(payload, "sourceService", "SourceService"),
            GetPayloadString(payload, "sourceUrl", "SourceUrl", "url", "Url"),
            FirstNonEmpty(GetPayloadString(payload, "deezerId", "DeezerId", "deezerTrackId"), item.DeezerTrackId),
            FirstNonEmpty(GetPayloadString(payload, "spotifyId", "SpotifyId", "spotifyTrackId"), item.SpotifyTrackId),
            FirstNonEmpty(GetPayloadString(payload, "appleId", "AppleId", "appleTrackId"), item.AppleTrackId),
            FirstNonEmpty(GetPayloadString(payload, "qobuzId", "QobuzId", "qobuzTrackId"), item.QobuzTrackId),
            FirstNonEmpty(GetPayloadString(payload, "tidalId", "TidalId", "tidalTrackId"), item.TidalTrackId),
            FirstNonEmpty(GetPayloadString(payload, "amazonId", "AmazonId", "amazonTrackId"), item.AmazonTrackId),
            item.DestinationFolderId,
            ResolveExpectedFinalPathForUnavailableRecord(item, payload),
            GetPayloadString(payload, "quality", "Quality"),
            FirstNonEmpty(GetPayloadString(payload, "contentType", "ContentType"), item.ContentType),
            FirstNonEmpty(item.Error, GetPayloadString(payload, "error", "Error", "errorMessage", "ErrorMessage")),
            item.PayloadJson);

    /// <summary>
    /// The track's own album artwork, resolved by key precedence.
    /// </summary>
    /// <remarks>
    /// The queue payload writes a PLACEHOLDER into "cover" whenever no artwork was found
    /// (<c>QueuePayloadBuilder.DefaultCoverPath</c>), so a plain key lookup hands back a path that is
    /// not a cover at all. Storing it would put the "Unavailable Tracks" playlist image on an
    /// individual track row. The placeholder is skipped so a real cover further down the key list
    /// still wins, and an absent cover stays absent.
    /// </remarks>
    private static string? ResolveUnavailableCoverUrl(IReadOnlyDictionary<string, object> payload)
        => QueuePayloadJsonParser.ReadCoverUrl(
            payload,
            "cover", "Cover", "coverUrl", "CoverUrl", "albumCover", "AlbumCover");

    /// <summary>
    /// The queue row's own duration wins, then a millisecond payload value, then legacy seconds.
    /// </summary>
    /// <remarks>
    /// The seconds path is bounded before multiplying so an absurd payload cannot overflow into a
    /// negative duration. Shared with the legacy backfill so a repaired record and a newly written one
    /// resolve identically.
    /// </remarks>
    private static int? ResolveUnavailableDurationMs(
        DownloadQueueItem item,
        IReadOnlyDictionary<string, object> payload)
        => QueuePayloadJsonParser.ResolveDurationMs(
            payload,
            item.DurationMs,
            ["DurationMs", "durationMs"],
            ["DurationSeconds", "durationSeconds"]);

    private static int? GetPositivePayloadInt32(
        IReadOnlyDictionary<string, object> payload,
        params string[] keys)
        => QueuePayloadJsonParser.ReadPositiveInt32(payload, keys);

    /// <summary>
    /// Accepts a JSON boolean, 0/1, or a boolean string in any casing. Returns null when the payload
    /// says nothing, so an unknown explicit status is stored as unknown rather than as "false".
    /// </summary>
    private static bool? GetNullablePayloadBoolean(
        IReadOnlyDictionary<string, object> payload,
        params string[] keys)
        => QueuePayloadJsonParser.ReadBoolean(payload, keys);

    private static string? ResolveExpectedFinalPathForUnavailableRecord(
        DownloadQueueItem item,
        IReadOnlyDictionary<string, object> payload)
    {
        var expected = GetPayloadString(payload, "expectedFinalOutputPath", "ExpectedFinalOutputPath");
        if (!string.IsNullOrWhiteSpace(expected))
        {
            return expected;
        }

        var finalDestination = ReadFirstFinalDestination(item.FinalDestinationsJson);
        if (!string.IsNullOrWhiteSpace(finalDestination))
        {
            return finalDestination;
        }

        return FirstNonEmpty(GetPayloadString(payload, "filePath", "FilePath"), GetPayloadString(payload, "path", "Path"));
    }

    private static string? ReadFirstFinalDestination(string? finalDestinationsJson)
    {
        if (string.IsNullOrWhiteSpace(finalDestinationsJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(finalDestinationsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var value in document.RootElement.EnumerateObject()
                         .Where(property => property.Value.ValueKind == JsonValueKind.String)
                         .Select(property => property.Value.GetString())
                         .Where(value => !string.IsNullOrWhiteSpace(value)))
            {
                return value;
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            return value!.Trim();
        }

        return null;
    }

    private static string ResolveSourceQuality(string engine, DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings settings)
    {
        return engine switch
        {
            DeezerSource => DownloadSourceOrder.ResolveDeezerBitrate(settings, 0).ToString(),
            "qobuz" => MapQobuzQuality(settings.QobuzQuality),
            "tidal" => MapTidalQuality(settings.TidalQuality),
            "amazon" => "FLAC",
            // A Soulseek quality belongs to the queued file; the payload supplies it when known.
            "soulseek" => "",
            _ => ""
        };
    }

    private static string MapQobuzQuality(string? quality)
    {
        if (quality is null)
        {
            return string.Empty;
        }

        return quality switch
        {
            "5" => "MP3 (320kbps)",
            "6" => "CD Lossless (16-bit/44.1kHz)",
            "7" => "Hi-Res (24-bit/96kHz)",
            "27" => "Max Hi-Res (24-bit/192kHz)",
            _ => quality
        };
    }

    private static string MapTidalQuality(string? quality)
    {
        if (quality is null)
        {
            return string.Empty;
        }

        return quality switch
        {
            "LOW" => "Low (96kbps)",
            "HIGH" => "MP3 (320kbps)",
            "LOSSLESS" => "CD Lossless (16-bit/44.1kHz)",
            "HI_RES" => "Hi-Res (24-bit/96kHz)",
            "HI_RES_LOSSLESS" => "Max Hi-Res (24-bit/192kHz)",
            _ => quality
        };
    }

    private static Dictionary<string, object> ParsePayload(string? payloadJson)
    {
        return QueuePayloadJsonParser.Parse(payloadJson);
    }

    private static void NormalizePayloadKeys(Dictionary<string, object> payload)
    {
        EnsurePayloadField(payload, "title", "Title", "trackTitle", "TrackTitle");
        EnsurePayloadField(payload, ArtistKey, "Artist", "artistName", "ArtistName");
        EnsurePayloadField(payload, "album", "Album", "albumName", "AlbumName");
        EnsurePayloadField(payload, "albumArtist", "AlbumArtist", "album_artist", "Album_Artist");
        var displayCover = QueuePayloadJsonParser.ReadCoverUrl(payload,
            "cover", "Cover", "coverUrl", "CoverUrl", "albumCover", "AlbumCover",
            "displayCoverUrl", "DisplayCoverUrl", "soulseekDisplayCoverUrl", "SoulseekDisplayCoverUrl");
        if (!string.IsNullOrWhiteSpace(displayCover)) payload["cover"] = displayCover;
        EnsurePayloadField(payload, "sourceService", "SourceService", "source_service");
        EnsurePayloadField(payload, "sourceUrl", "SourceUrl", "source_url");
        EnsurePayloadField(payload, "contentType", "ContentType", "content_type");
        EnsurePayloadField(payload, "collectionType", "CollectionType", "collection_type");
        EnsurePayloadField(payload, "quality", QualityTitleKey, "bitrate", "Bitrate");
        EnsurePayloadField(payload, "requestedQuality", "RequestedQuality");
        EnsurePayloadField(payload, "deliveredQuality", "DeliveredQuality");
        EnsurePayloadFieldRaw(payload, "autoIndex", "AutoIndex");
        EnsurePayloadFieldRaw(payload, "fallbackPlan", "FallbackPlan");
        EnsurePayloadFieldRaw(payload, "fallbackHistory", "FallbackHistory");
        EnsurePayloadField(payload, "videoResolution", "VideoResolution", "videoResolutionTier", "VideoResolutionTier");
        EnsurePayloadField(payload, "videoHdr", "VideoHdr");
        EnsurePayloadField(payload, "videoAudioProfile", "VideoAudioProfile");
        EnsurePayloadFieldRaw(payload, "lyricsArtifacts", "LyricsArtifacts");
        EnsurePayloadField(payload, "prefetchArtworkStatus", "PrefetchArtworkStatus", "prefetch_artwork_status");
        EnsurePayloadField(payload, "filePath", "FilePath", "path", "Path");
        EnsurePayloadField(payload, "extrasPath", "ExtrasPath", "extras_path", "Extras_Path");
        if (!payload.ContainsKey(FilesField) && payload.TryGetValue("Files", out var files))
        {
            payload[FilesField] = files;
        }
    }

    private static void EnsurePayloadField(Dictionary<string, object> payload, string target, params string[] candidates)
    {
        if (payload.ContainsKey(target))
        {
            return;
        }

        foreach (var candidate in candidates)
        {
            if (!payload.TryGetValue(candidate, out var value))
            {
                continue;
            }

            var normalized = NormalizePayloadValue(value);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                payload[target] = normalized;
                return;
            }
        }
    }

    private static void EnsurePayloadFieldRaw(Dictionary<string, object> payload, string target, params string[] candidates)
    {
        if (payload.ContainsKey(target))
        {
            return;
        }

        foreach (var candidate in candidates)
        {
            if (!payload.TryGetValue(candidate, out var value))
            {
                continue;
            }

            payload[target] = value;
            return;
        }
    }

    private static string? NormalizePayloadValue(object? value)
    {
        if (value == null)
        {
            return null;
        }

        if (value is JsonElement element)
        {
            return element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number => element.ToString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => element.ToString()
            };
        }

        return value.ToString();
    }

    private static string MapStatusForUi(string status)
    {
        return GetActivityStatus(status) switch
        {
            ActivityStatus.Queued => UiQueuedStatus,
            ActivityStatus.Running => RunningStatus,
            ActivityStatus.Paused => PausedStatus,
            ActivityStatus.Retrying => RetryingStatus,
            ActivityStatus.Complete => UiCompleteStatus,
            ActivityStatus.Unavailable => UnavailableStatus,
            ActivityStatus.Failed => FailedStatus,
            ActivityStatus.Canceled => CanceledStatus,
            _ => UiQueuedStatus
        };
    }

    private static ActivityStatus GetActivityStatus(string? status)
    {
        var normalized = (status ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            ResolvingStatus or QueuedStatus or InQueueStatus => ActivityStatus.Queued,
            RunningStatus or DownloadingStatus => ActivityStatus.Running,
            PausedStatus => ActivityStatus.Paused,
            RetryingStatus or "retry_waiting" => ActivityStatus.Retrying,
            CompletedStatus or CompleteStatus or FinishedStatus or DownloadFinishedStatus or DoneStatus or SuccessStatus or SkippedStatus => ActivityStatus.Complete,
            UnavailableStatus => ActivityStatus.Unavailable,
            FailedStatus or ErrorStatus => ActivityStatus.Failed,
            CanceledStatus or CancelledStatus => ActivityStatus.Canceled,
            _ => ActivityStatus.Queued
        };
    }

    private static string? GetPayloadString(IReadOnlyDictionary<string, object> payload, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!payload.TryGetValue(key, out var value) || value is null)
            {
                continue;
            }

            var normalized = NormalizePayloadValue(value);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                return normalized;
            }
        }

        return null;
    }

    private JsonResult ErrorJson(string message)
    {
        return Json(new { success = false, error = message });
    }
}

internal enum ActivityStatus
{
    Queued,
    Running,
    Paused,
    Retrying,
    Complete,
    Unavailable,
    Failed,
    Canceled
}

public sealed class CancelDownloadRequest
{
    [Required(AllowEmptyStrings = false)]
    public string Uuid { get; set; } = "";
}
