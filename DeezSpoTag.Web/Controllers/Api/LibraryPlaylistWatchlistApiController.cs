using System.Text.Json;
using System.Text.Json.Serialization;
using DeezSpoTag.Integrations;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.Audiomack;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using System;
using Microsoft.AspNetCore.Authorization;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeezSpoTag.Web.Controllers.Api;

/// <summary>Body for setting one library playlist's sync schedule.</summary>
public sealed class PlaylistSyncScheduleRequest
{
    public string? Source { get; set; }

    public string? SourcePlaylistId { get; set; }

    /// <summary>One of Manual, Every15Minutes, Hourly, Every6Hours, Daily.</summary>
    public string? Cadence { get; set; }

    /// <summary>The destinations to mirror this playlist to. Ignored when the cadence is Manual.</summary>
    public List<string>? Targets { get; set; }

    /// <summary>
    /// Tracks that must not be copied out of this playlist to any destination.
    /// <para>
    /// Deliberately separate from the watchlist blocklist. That blocks a track from being added to
    /// a playlist at all; this only stops it being copied out of one that already exists. They are
    /// stored on the schedule rather than in the shared blocklist so excluding a track here cannot
    /// have any effect on how the app collects or tags tracks.
    /// </para>
    /// </summary>
    public List<string>? ExcludedTrackIds { get; set; }

    /// <summary>
    /// Cover art as a data URL. Square and up to 15MB, JPEG/PNG/WebP/GIF so animated artwork
    /// works. Validated server-side as well as in the browser.
    /// </summary>
    public string? ArtworkDataUrl { get; set; }

    /// <summary>The description to send to each destination.</summary>
    public string? Description { get; set; }

    /// <summary>
    /// "mirror" or "append". Saved alongside the schedule so an unattended pass runs the mode the
    /// user chose rather than the default, which is the one that removes tracks.
    /// </summary>
    public string? SyncMode { get; set; }
}

public sealed class LibraryPlaylistWatchlistDependencies
{
    public required LibraryRepository Repository { get; init; }
    public required LibraryConfigStore ConfigStore { get; init; }
    public required PlaylistWatchReconciler PlaylistWatchReconciler { get; init; }
    public required PlaylistSyncService PlaylistSyncService { get; init; }
    public PlaylistSyncTargetRegistry? PlaylistSyncTargetRegistry { get; init; }

    /// <summary>Per-playlist sync schedules. Optional so a deployment without the store still serves.</summary>
    public PlaylistSyncScheduleStore? PlaylistSyncScheduleStore { get; init; }
    public required PlaylistVisualService PlaylistVisualService { get; init; }
    public required DownloadQueueRepository QueueRepository { get; init; }
    public required AutoTagProfileResolutionService ProfileResolutionService { get; init; }
    public required BoomplayMetadataService BoomplayMetadataService { get; init; }
    /// <summary>Optional so existing constructions without Audiomack browse still compile; production DI supplies it.</summary>
    public AudiomackApiClient? AudiomackClient { get; init; }
    public WatchlistFinalizationService? WatchlistFinalizationService { get; init; }
    public WatchlistRunCoordinator? WatchlistRunCoordinator { get; init; }
    public DeezSpoTagSettingsService? SettingsService { get; init; }
    /// <summary>Optional so test constructions without the queue app still compile; production DI supplies it.</summary>
    public DeezSpoTag.Services.Download.Shared.DeezSpoTagApp? QueueApp { get; init; }
}

[Route("api/library/playlists")]
[ApiController]
[Authorize]
[Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryToken]
public partial class WatchlistApiController : ControllerBase
{
    private const string GlobalRoutingTemplateSource = "global";
    private const string GlobalRoutingTemplateSourceId = "__playlist_routing_rules_template__";

    /// <summary>The Tracklist page's shared home-trending sentinel, resolved per provider at check time.</summary>
    private const string HomeTrendingSourceId = "home-trending-songs";

    private static bool IsHomeTrendingSourceId(string? sourceId)
        => string.Equals(sourceId?.Trim(), HomeTrendingSourceId, StringComparison.OrdinalIgnoreCase);
    private const string PlaylistWatchType = "playlist";
    private const string PlaylistWatchlistEntryNotFoundMessage = "Playlist watchlist entry not found.";
    private readonly LibraryRepository _repository;
    private readonly LibraryConfigStore _configStore;
    private readonly PlaylistWatchReconciler _playlistWatchReconciler;
    private readonly PlaylistSyncService _playlistSyncService;
    private readonly PlaylistSyncTargetRegistry? _playlistSyncTargetRegistry;
    private readonly PlaylistSyncScheduleStore? _playlistSyncScheduleStore;
    private readonly PlaylistVisualService _playlistVisualService;
    private readonly DownloadQueueRepository _queueRepository;
    private readonly AutoTagProfileResolutionService _profileResolutionService;
    private readonly BoomplayMetadataService _boomplayMetadataService;
    private readonly AudiomackApiClient? _audiomackClient;
    private readonly WatchlistFinalizationService? _watchlistFinalizationService;
    private readonly WatchlistRunCoordinator? _watchlistCoordinator;
    private readonly DeezSpoTagSettingsService? _settingsService;
    private readonly DeezSpoTag.Services.Download.Shared.DeezSpoTagApp? _queueApp;

    public WatchlistApiController(LibraryPlaylistWatchlistDependencies dependencies)
    {
        _repository = dependencies.Repository;
        _configStore = dependencies.ConfigStore;
        _playlistWatchReconciler = dependencies.PlaylistWatchReconciler;
        _playlistSyncService = dependencies.PlaylistSyncService;
        _playlistSyncTargetRegistry = dependencies.PlaylistSyncTargetRegistry;
        _playlistSyncScheduleStore = dependencies.PlaylistSyncScheduleStore;
        _playlistVisualService = dependencies.PlaylistVisualService;
        _profileResolutionService = dependencies.ProfileResolutionService;
        _boomplayMetadataService = dependencies.BoomplayMetadataService;
        _audiomackClient = dependencies.AudiomackClient;
        _queueRepository = dependencies.QueueRepository;
        _watchlistFinalizationService = dependencies.WatchlistFinalizationService;
        _watchlistCoordinator = dependencies.WatchlistRunCoordinator;
        _queueApp = dependencies.QueueApp;
        _settingsService = dependencies.SettingsService;
    }

    [HttpGet]
    public Task<IActionResult> GetAll(
        CancellationToken cancellationToken,
        [FromQuery] bool refreshFromSource = false,
        [FromQuery] bool includeQueueCounts = true)
        => MeasureEndpointAsync("GetAll", () => GetAllMeasuredCore(cancellationToken, refreshFromSource, includeQueueCounts));

    private async Task<IActionResult> GetAllMeasuredCore(
        CancellationToken cancellationToken,
        bool refreshFromSource = false,
        bool includeQueueCounts = true)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        if (refreshFromSource)
        {
            return BadRequest("Monitored playlist listing is cache-only. Use trigger-check to schedule a rate-limited refresh.");
        }

        var items = await _repository.GetPlaylistWatchlistAsync(cancellationToken);
        if (includeQueueCounts && items.Count > 0)
        {
            var claims = await LoadPendingClaimsAsync(cancellationToken);
            var (queueByUuid, queueStatusAvailable) = await LoadQueueStatesAsync(claims, cancellationToken);
            items = ApplyQueuePresentationCounts(items, claims, queueByUuid, queueStatusAvailable);
        }

        var hydrated = new List<PlaylistWatchlistDto>(items.Count);
        if (items.Count > 0)
        {
            // One artwork-state query for the whole page instead of one per playlist.
            var artworkStates = await _repository.GetPlaylistWatchArtworkStatesAsync(
                items.Select(static item => (item.Source, item.SourceId)).ToList(),
                cancellationToken);
            foreach (var item in items)
            {
                // Artwork rows are written with the playlist's stored source spelling and a
                // trimmed id; the alias-normalized form could name a different row
                // ("itunes" vs "apple"), and an untrimmed id would miss a padded legacy row.
                hydrated.Add(HydratePlaylistVisual(
                    item,
                    artworkStates.GetValueOrDefault($"{item.Source}:{item.SourceId.Trim()}")));
            }
        }
        return Ok(hydrated);
    }

    private async Task<IActionResult> MeasureEndpointAsync(string endpoint, Func<Task<IActionResult>> action)
    {
        ILogger<WatchlistApiController> logger = NullLogger<WatchlistApiController>.Instance;
        try { logger = HttpContext?.RequestServices?.GetService<ILogger<WatchlistApiController>>() ?? logger; }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            // Diagnostic service resolution must never affect the endpoint's operational result.
            System.Diagnostics.Debug.WriteLine(ex.GetType().Name);
        }
        using var measurement = WatchlistPerformanceMeasurement.Start(logger, "endpoint/" + endpoint, endpoint);
        try
        {
            var result = await action();
            measurement.SetOutcome(result is ObjectResult { StatusCode: >= 400 } ? "rejected" : "completed");
            return result;
        }
        catch (OperationCanceledException ex) { measurement.SetOutcome("cancelled"); measurement.SetFailure(ex); throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { measurement.SetOutcome("failed"); measurement.SetFailure(ex); throw; }
    }

    private async Task<IReadOnlyList<PlaylistWatchDownloadClaimDto>> LoadPendingClaimsAsync(
        CancellationToken cancellationToken)
    {
        var claims = await WatchlistPerformanceMeasurement.TimeAsync(
            "claims_lookup",
            () => _repository.GetAllPlaylistWatchDownloadClaimsAsync("pending", cancellationToken));
        WatchlistPerformanceMeasurement.Current?.Increment("claims_read", claims.Count);
        return claims;
    }

    private async Task<(IReadOnlyDictionary<string, WatchlistQueueState> QueueByUuid, bool Available)> LoadQueueStatesAsync(
        IReadOnlyList<PlaylistWatchDownloadClaimDto> claims,
        CancellationToken cancellationToken)
    {
        if (_queueRepository == null)
        {
            return (new Dictionary<string, WatchlistQueueState>(StringComparer.OrdinalIgnoreCase), false);
        }

        var queueUuids = claims
            .Select(static claim => claim.QueueUuid)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        try
        {
            var queueByUuid = await WatchlistPerformanceMeasurement.TimeAsync(
                "queue_lookup",
                () => _queueRepository.GetWatchlistQueueStatesAsync(queueUuids, cancellationToken));
            WatchlistPerformanceMeasurement.Current?.Increment("queue_states_read", queueUuids.Length);
            return (queueByUuid, true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            HttpContext?.RequestServices?.GetService<ILogger<WatchlistApiController>>()?.LogWarning(
                ex,
                "Watchlist queue telemetry is unavailable; preserving persisted playlist counts.");
            return (new Dictionary<string, WatchlistQueueState>(StringComparer.OrdinalIgnoreCase), false);
        }
    }

    private static IReadOnlyList<PlaylistWatchlistDto> ApplyQueuePresentationCounts(
        IReadOnlyList<PlaylistWatchlistDto> playlists,
        IReadOnlyList<PlaylistWatchDownloadClaimDto> claims,
        IReadOnlyDictionary<string, WatchlistQueueState> queueByUuid,
        bool queueStatusAvailable)
    {
        if (!queueStatusAvailable)
        {
            // Without a readable queue there is no evidence of either state; reporting a
            // stale persisted count for one column and zero for the other would disagree
            // with the queueStatusAvailable flag the client uses to explain the zeros.
            return playlists
                .Select(static item => item with { QueuedTrackCount = 0, DownloadingTrackCount = 0 })
                .ToList();
        }

        var claimsByPlaylist = claims.GroupBy(
            claim => $"{claim.Source}:{claim.SourceId}",
            StringComparer.OrdinalIgnoreCase);
        var counts = claimsByPlaylist.ToDictionary(
            group => group.Key,
            group =>
            {
                var active = group
                    .Select(claim => new
                    {
                        claim.TrackSourceId,
                        State = queueByUuid.GetValueOrDefault(claim.QueueUuid)
                    })
                    .Where(entry =>
                        entry.State != null
                        && DownloadQueueRecoveryPolicy.IsWatchlistClaimOwnedByQueue(
                            entry.State,
                            DateTimeOffset.UtcNow))
                    .ToList();
                var downloading = active
                    .Where(entry => NormalizeStatusText(entry.State!.Status) is "running" or "downloading")
                    .Select(entry => entry.TrackSourceId)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();
                var queued = active
                    .Where(entry => NormalizeStatusText(entry.State!.Status) is not ("running" or "downloading"))
                    .Select(entry => entry.TrackSourceId)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();
                return (Queued: queued, Downloading: downloading);
            },
            StringComparer.OrdinalIgnoreCase);

        return playlists
            .Select(item => counts.TryGetValue($"{item.Source}:{item.SourceId}", out var count)
                ? item with { QueuedTrackCount = count.Queued, DownloadingTrackCount = count.Downloading }
                : item with { QueuedTrackCount = 0, DownloadingTrackCount = 0 })
            .ToList();
    }

    [HttpGet("watch-runtime")]
    public Task<IActionResult> GetWatchRuntime(CancellationToken cancellationToken)
        => MeasureEndpointAsync("GetWatchRuntime", () => GetWatchRuntimeMeasuredCore(cancellationToken));

    private async Task<IActionResult> GetWatchRuntimeMeasuredCore(CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var scheduler = await _repository.GetWatchlistSchedulerStateAsync(PlaylistWatchType, cancellationToken);
        var playlists = await _repository.GetPlaylistWatchlistAsync(cancellationToken);
        var pendingClaims = await LoadPendingClaimsAsync(cancellationToken);
        var (queueByUuid, queueStatusAvailable) = await LoadQueueStatesAsync(pendingClaims, cancellationToken);
        var orphanedPendingClaims = queueStatusAvailable
            ? pendingClaims.Count(claim =>
                !queueByUuid.TryGetValue(claim.QueueUuid, out var queueState)
                || !DownloadQueueRecoveryPolicy.IsWatchlistClaimOwnedByQueue(queueState, DateTimeOffset.UtcNow))
            : (int?)null;
        var hydratedPlaylists = new List<PlaylistWatchlistDto>(playlists.Count);
        var artworkStates = await _repository.GetPlaylistWatchArtworkStatesAsync(
            playlists.Select(static playlist => (playlist.Source, playlist.SourceId)).ToList(),
            cancellationToken);
        foreach (var playlist in ApplyQueuePresentationCounts(playlists, pendingClaims, queueByUuid, queueStatusAvailable))
        {
            // Artwork rows are written with the playlist's stored source spelling and a
            // trimmed id; the alias-normalized form could name a different row
            // ("itunes" vs "apple"), and an untrimmed id would miss a padded legacy row.
            var key = $"{playlist.Source}:{playlist.SourceId.Trim()}";
            hydratedPlaylists.Add(HydratePlaylistVisual(playlist, artworkStates.GetValueOrDefault(key)));
        }
        playlists = hydratedPlaylists;
        var syncJobs = await _repository.GetWatchlistSyncJobStatusCountsAsync(cancellationToken);
        var pendingReconciliationRequests = await _repository.GetWatchlistReconciliationRequestCountAsync(cancellationToken);
        var finalizationBacklog = await _repository.GetWatchlistFinalizationBacklogCountsAsync(cancellationToken);
        var runtime = _watchlistCoordinator?.GetRuntimeHealth();
        if (runtime != null)
        {
            runtime = runtime with { PendingReconciliationRequests = pendingReconciliationRequests };
        }

        // Live platform progress only exists in memory (gone after a restart). When it
        // is absent, fall back to the snapshot persisted at the last cycle completion
        // so the Sources rows keep the same definition as the Checked row.
        IReadOnlyList<WatchlistPlatformProgress> platformsForPayload = runtime?.PlatformProgress ?? [];
        if (platformsForPayload.Count == 0 && !string.IsNullOrWhiteSpace(scheduler?.LastCyclePlatformsJson))
        {
            try
            {
                platformsForPayload = JsonSerializer.Deserialize<IReadOnlyList<WatchlistPlatformProgress>>(scheduler.LastCyclePlatformsJson) ?? [];
            }
            catch (JsonException)
            {
                platformsForPayload = [];
            }
        }
        var sources = playlists
            .Select(item => WatchlistPreferenceNormalizer.PlaylistSource(item.Source))
            .Where(source => !string.IsNullOrWhiteSpace(source))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(source => source, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var circuits = new List<object>(sources.Count);
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var circuit = await _repository.GetWatchlistSourceCircuitStateAsync(PlaylistWatchType, source, cancellationToken);
            if (circuit == null)
            {
                continue;
            }

            circuits.Add(new
            {
                source = circuit.Source,
                isOpen = circuit.IsOpen,
                openUntilUtc = circuit.OpenUntilUtc,
                reason = circuit.Reason,
                fingerprint = circuit.Fingerprint,
                failureCount = circuit.FailureCount
            });
        }

        var drift = await _repository.DetectWatchlistStateDriftAsync(
            WatchlistPostDownloadSyncService.MaxSyncAttempts,
            cancellationToken);
        var targetCircuits = new List<object>();
        foreach (var target in new[] { "plex", "jellyfin", "navidrome" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetCircuit = await _repository.GetWatchlistTargetCircuitStateAsync(target, cancellationToken);
            if (targetCircuit == null)
            {
                continue;
            }

            targetCircuits.Add(new
            {
                targetService = targetCircuit.TargetService,
                isOpen = targetCircuit.IsOpen,
                openUntilUtc = targetCircuit.OpenUntilUtc,
                reason = targetCircuit.Reason,
                failureCount = targetCircuit.FailureCount
            });
        }

        var connectedTargets = _playlistSyncService is null
            ? new List<string>()
            : (await _playlistSyncService.GetConfiguredTargetServicesAsync(cancellationToken))
                .Select(static target => target.ToLowerInvariant())
                .Where(static target => target is "plex" or "jellyfin" or "navidrome")
                .ToList();

        return Ok(new
        {
            playlists,
            connectedTargets,
            queueStatusAvailable,
            scheduler = scheduler == null
                ? null
                : new
                {
                    watchType = scheduler.WatchType,
                    // The active item is only meaningful as a pair. Mapping a half-written
                    // row honestly means reporting neither field rather than a source the
                    // UI could match with a missing id (or an id with no source).
                    activeSource = string.IsNullOrWhiteSpace(scheduler.ActiveSourceId) ? null : scheduler.ActiveSource,
                    activeSourceId = string.IsNullOrWhiteSpace(scheduler.ActiveSource) ? null : scheduler.ActiveSourceId,
                    activeStartedUtc = scheduler.ActiveStartedUtc,
                    lastProgressUtc = scheduler.LastProgressUtc,
                    cycleStatus = scheduler.CycleStatus,
                    cycleStartedUtc = scheduler.CycleStartedUtc,
                    cycleCompletedUtc = scheduler.CycleCompletedUtc,
                    nextCycleUtc = scheduler.NextCycleUtc,
                    lastCycleTrackChanges = scheduler.LastCycleTrackChanges,
                    lastCycleArtworkChanges = scheduler.LastCycleArtworkChanges
                },
            circuits,
            targetCircuits,
            // Platform-level snapshot progress, so the UI reports one line per platform instead of
            // an activity message per playlist head request. Live in-memory progress while a
            // cycle runs; the snapshot persisted at the last cycle completion otherwise.
            platforms = platformsForPayload
                .Select(static platform => new
                {
                    source = platform.Source,
                    label = platform.Label,
                    summary = platform.Summary,
                    totalPlaylists = platform.TotalPlaylists,
                    headsChecked = platform.HeadsChecked,
                    unchanged = platform.Unchanged,
                    changed = platform.Changed,
                    @new = platform.New,
                    requiresExpansion = platform.RequiresExpansion,
                    failed = platform.Failed,
                    completed = platform.Completed,
                    incomplete = platform.Incomplete,
                    headPhaseMs = platform.HeadPhaseMs,
                    totalMs = platform.TotalMs,
                    startedUtc = platform.StartedUtc,
                    completedUtc = platform.CompletedUtc
                })
                .ToList() ?? [],
            stateDrift = new
            {
                hasDrift = drift.HasDrift,
                total = drift.Total,
                appliedWithoutMembership = drift.AppliedWithoutMembership,
                membershipWithoutApplied = drift.MembershipWithoutApplied,
                orphanedMembership = drift.OrphanedMembership,
                membershipForUnconfiguredTarget = drift.MembershipForUnconfiguredTarget,
                blockedBelowAttemptCap = drift.BlockedBelowAttemptCap
            },
            runtime,
            claims = new
            {
                pending = pendingClaims.Count,
                orphanedPending = orphanedPendingClaims
            },
            targetSyncJobs = syncJobs,
            watchEnabled = _settingsService?.LoadSettings().WatchEnabled ?? true,
            finalization = new
            {
                pendingRetry = finalizationBacklog.PendingRetry,
                processing = finalizationBacklog.Processing,
                blocked = finalizationBacklog.Blocked,
                obsolete = finalizationBacklog.Obsolete,
                completed = finalizationBacklog.Completed,
                unresolved = finalizationBacklog.Unresolved
            },
            // Problems cover enabled playlists only (destination folder selected);
            // disabled playlists can never download, so their counts are not problems.
            presentation = new
            {
                review = playlists.Where(static item => item.DestinationFolderId is > 0).Sum(static item => item.ReviewTrackCount ?? 0),
                missing = playlists.Where(static item => item.DestinationFolderId is > 0).Sum(static item => item.MissingTrackCount ?? 0),
                mappingRetry = playlists.Where(static item => item.DestinationFolderId is > 0).Sum(static item => item.MappingRetryCount ?? 0),
                blocked = playlists.Where(static item => item.DestinationFolderId is > 0).Sum(static item => item.BlockedTrackCount ?? 0),
                failed = playlists.Where(static item => item.DestinationFolderId is > 0).Sum(static item => item.FailedTrackCount ?? 0),
                queued = playlists.Where(static item => item.DestinationFolderId is > 0).Sum(static item => item.QueuedTrackCount ?? 0),
                downloading = playlists.Where(static item => item.DestinationFolderId is > 0).Sum(static item => item.DownloadingTrackCount ?? 0)
            },
            utcNow = DateTimeOffset.UtcNow
        });
    }

    private PlaylistWatchlistDto HydratePlaylistVisual(
        PlaylistWatchlistDto item,
        PlaylistWatchArtworkStateDto? artworkState)
    {
        var visual = _playlistVisualService.GetStoredVisual(item.Source, item.SourceId);
        if (visual is null || string.IsNullOrWhiteSpace(visual.Url))
        {
            return IsLocalPlaylistVisualUrl(item.ImageUrl)
                ? item with { ImageUrl = null }
                : item;
        }

        // "Artwork changed" is a persisted inspection event (a new visual replaced a
        // previously stored one), not the cover file's write time: a just-added
        // playlist's first download is recent but is not a change.
        return item with
        {
            ImageUrl = visual.Url,
            ArtworkChangedUtc = artworkState?.ArtworkChangedUtc
        };
    }

    private static bool IsLocalPlaylistVisualUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Contains("/api/library/playlists/", StringComparison.OrdinalIgnoreCase)
            && value.Contains("/visual", StringComparison.OrdinalIgnoreCase);
    }

    [HttpGet("{source}/{sourceId}")]
    public async Task<IActionResult> GetStatus(string source, string sourceId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        var normalizedSourceId = (sourceId ?? string.Empty).Trim();
        var playlist = await FindWatchlistItemAsync(normalizedSource, normalizedSourceId, cancellationToken);
        var activeVisual = playlist is null
            ? null
            : _playlistVisualService.GetStoredVisual(playlist.Source, playlist.SourceId);
        return Ok(new
        {
            watching = playlist != null,
            sourceUrl = playlist?.SourceUrl,
            sourceStorefront = playlist?.SourceStorefront,
            imageUrl = string.IsNullOrWhiteSpace(activeVisual?.Url) ? null : activeVisual.Url
        });
    }

    [HttpGet("{source}/{sourceId}/sync-jobs")]
    public async Task<IActionResult> GetTargetSyncJobs(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        if (!await _repository.IsPlaylistWatchlistedAsync(normalizedSource, sourceId, cancellationToken))
        {
            return NotFound(PlaylistWatchlistEntryNotFoundMessage);
        }

        var preference = await _repository.GetPlaylistWatchPreferenceAsync(
            normalizedSource,
            sourceId,
            cancellationToken);
        var jobs = await _repository.GetWatchlistSyncJobsAsync(
            normalizedSource,
            sourceId,
            cancellationToken);
        var artworkStates = (await _repository.GetPlaylistWatchArtworkTargetStatesAsync(
                normalizedSource,
                sourceId,
                cancellationToken))
            .ToDictionary(
                static state => state.TargetService,
                StringComparer.OrdinalIgnoreCase);
        var trackStatuses = await _repository.GetPlaylistWatchTrackStatusesAsync(
            normalizedSource,
            sourceId,
            cancellationToken);
        var incompleteTargets = trackStatuses
            .SelectMany(status => (status.MissingTargetServices ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(target => target.ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var jobsByTarget = jobs
            .GroupBy(job => job.TargetService, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.Select(job => new
                {
                    job.TrackId,
                    job.Status,
                    job.AttemptCount,
                    job.NextAttemptUtc,
                    job.LastError
                }).ToList(),
                StringComparer.OrdinalIgnoreCase);
        var configuredTargets = await _playlistSyncService.ResolveTargetServicesAsync(preference, cancellationToken);

        var targets = configuredTargets
            .Select(target => target.Trim().ToLowerInvariant())
            .Where(target => target is "plex" or "jellyfin" or "navidrome")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var identityWork = new Dictionary<string, (bool Pending, bool Failed)>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            identityWork[target] = await _repository.GetPlaylistWatchTargetIdentityWorkStateAsync(
                normalizedSource, sourceId, target, cancellationToken);
        }

        return Ok(targets.Select(target =>
        {
            var playlistId = target switch
            {
                "plex" => preference?.PlexPlaylistId,
                "jellyfin" => preference?.JellyfinPlaylistId,
                "navidrome" => preference?.NavidromePlaylistId,
                _ => null
            };
            var targetJobs = jobsByTarget.GetValueOrDefault(target, []);
            var targetIdentityWork = identityWork[target];
            var artworkState = artworkStates.GetValueOrDefault(target);
            var artworkJob = targetJobs.FirstOrDefault(job =>
                job.TrackId.StartsWith("artwork:", StringComparison.OrdinalIgnoreCase));
            var desiredArtworkRevision = preference?.UpdateArtwork == true
                ? _playlistVisualService.GetTargetArtworkRevision(normalizedSource, sourceId, target)
                : null;
            return new
            {
                Target = target,
                PlaylistId = playlistId,
                State = ResolveTargetSyncState(
                    targetJobs.Select(job => job.Status),
                    incompleteTargets.Contains(target),
                    !string.IsNullOrWhiteSpace(playlistId),
                    targetIdentityWork.Pending,
                    targetIdentityWork.Failed),
                Jobs = targetJobs,
                ArtworkStatus = ResolveArtworkTargetState(
                    preference?.UpdateArtwork == true,
                    desiredArtworkRevision,
                    artworkState,
                    artworkJob?.Status),
                ArtworkRevision = desiredArtworkRevision,
                ArtworkAppliedRevision = artworkState?.AppliedRevision,
                ArtworkLastError = artworkState?.LastError ?? artworkJob?.LastError,
                ArtworkLastAttemptUtc = artworkState?.LastAttemptUtc
            };
        }).ToList());
    }

    private static string ResolveArtworkTargetState(
        bool updateArtwork,
        string? desiredRevision,
        PlaylistWatchArtworkTargetStateDto? state,
        string? jobStatus)
    {
        if (!updateArtwork)
        {
            return "disabled";
        }

        if (string.IsNullOrWhiteSpace(desiredRevision))
        {
            return "unavailable";
        }

        if (state is not null
            && string.Equals(state.Status, "applied", StringComparison.OrdinalIgnoreCase)
            && string.Equals(state.AppliedRevision, desiredRevision, StringComparison.Ordinal))
        {
            return "applied";
        }

        if (string.Equals(jobStatus, "processing", StringComparison.OrdinalIgnoreCase))
        {
            return "processing";
        }

        if (string.Equals(jobStatus, "pending", StringComparison.OrdinalIgnoreCase)
            || string.Equals(jobStatus, "retry", StringComparison.OrdinalIgnoreCase))
        {
            return "pending";
        }

        if (string.Equals(jobStatus, "blocked", StringComparison.OrdinalIgnoreCase))
        {
            return "blocked";
        }

        if (string.Equals(state?.Status, "failed", StringComparison.OrdinalIgnoreCase))
        {
            return "failed";
        }

        return "pending";
    }

    private static string ResolveTargetSyncState(
        IEnumerable<string> jobStatuses,
        bool membershipIncomplete,
        bool hasPlaylistBinding,
        bool identityWorkPending,
        bool identityWorkFailed)
    {
        var statuses = jobStatuses.Select(status => status ?? string.Empty).ToList();
        if (statuses.Any(status => string.Equals(status, "processing", StringComparison.OrdinalIgnoreCase)))
        {
            return "processing";
        }
        if (statuses.Any(status => string.Equals(status, "blocked", StringComparison.OrdinalIgnoreCase)))
        {
            return "blocked";
        }
        // Waiting represents queued/retrying work only. A completed/failed job or a missing
        // membership with no job at all is not work in progress and must not be shown as Waiting.
        if (statuses.Any(status =>
                string.Equals(status, "pending", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "retry", StringComparison.OrdinalIgnoreCase)))
        {
            return "waiting";
        }
        if (membershipIncomplete)
        {
            if (identityWorkPending)
            {
                return "waiting";
            }
            return statuses.Any(status =>
                string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "canceled", StringComparison.OrdinalIgnoreCase))
                || identityWorkFailed
                ? "failed"
                : "incomplete";
        }
        if (statuses.Any(status =>
                string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "canceled", StringComparison.OrdinalIgnoreCase)))
        {
            return "failed";
        }
        return hasPlaylistBinding ? "completed" : "not_scheduled";
    }

    public sealed record PlaylistWatchlistRequest(
        string Source,
        string SourceId,
        string Name,
        string? ImageUrl,
        string? Description,
        int? TrackCount,
        string? SourceUrl = null,
        string? SourceStorefront = null);
    public sealed record PlaylistWatchlistPriorityRequest(string Source, string SourceId);

    [HttpPost]
    public async Task<IActionResult> Add([FromBody] PlaylistWatchlistRequest request, CancellationToken cancellationToken)
    {
        if (request is null
            || string.IsNullOrWhiteSpace(request.Source)
            || string.IsNullOrWhiteSpace(request.SourceId)
            || string.IsNullOrWhiteSpace(request.Name))
        {
            return BadRequest("Playlist source, id, and name are required.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(request.Source);
        var normalizedSourceId = request.SourceId.Trim();
        var sourceUrl = string.IsNullOrWhiteSpace(request.SourceUrl) ? null : request.SourceUrl.Trim();
        var sourceStorefront = string.IsNullOrWhiteSpace(request.SourceStorefront)
            ? null
            : request.SourceStorefront.Trim().ToLowerInvariant();
        if (string.Equals(normalizedSource, AppleSource, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(sourceUrl))
            {
                if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var appleUri)
                    || !string.Equals(appleUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(appleUri.Host, "music.apple.com", StringComparison.OrdinalIgnoreCase))
                {
                    return BadRequest("Apple playlist URL must use https://music.apple.com.");
                }

                sourceStorefront = appleUri.AbsolutePath
                    .Split('/', StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault()?
                    .Trim()
                    .ToLowerInvariant();
            }

            if (string.IsNullOrWhiteSpace(sourceStorefront))
            {
                return BadRequest("Apple playlist storefront is required.");
            }

            if (IsHomeTrendingSourceId(normalizedSourceId))
            {
                // Virtual trending feed: there is no underlying Apple playlist URL to persist.
                sourceUrl = null;
            }
            else if (string.IsNullOrWhiteSpace(sourceUrl))
            {
                sourceUrl = $"https://music.apple.com/{sourceStorefront}/playlist/{Uri.EscapeDataString(normalizedSourceId)}";
            }
        }
        else if (normalizedSource == "ytmusic")
        {
            if (IsHomeTrendingSourceId(normalizedSourceId))
            {
                // Virtual trending feed: the watchlist adapter resolves the market's
                // Trending 20 playlist at check time, so persist the sentinel as-is
                // instead of forcing it through collection-id normalization.
                sourceUrl = null;
                sourceStorefront = null;
            }
            else
            {
                try
                {
                    normalizedSourceId = DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient.NormalizeCollectionId(normalizedSourceId, "playlist");
                    var expectedUrl = "https://music.youtube.com/playlist?list=" + normalizedSourceId[2..];
                    if (sourceUrl is not null && sourceUrl != expectedUrl) return BadRequest("YouTube Music playlist URL does not match its ID.");
                    sourceUrl = expectedUrl;
                    sourceStorefront = null;
                }
                catch (ArgumentException ex) { return BadRequest(ex.Message); }
            }
        }
        else if (string.Equals(normalizedSource, AudiomackApiClient.SourceName, StringComparison.OrdinalIgnoreCase))
        {
            if (AudiomackIdNormalizer.TryParseAudiomackUrl(normalizedSourceId, out var audiomackLink)
                && string.Equals(audiomackLink.Type, "playlist", StringComparison.Ordinal))
            {
                // Slug-based Audiomack URLs resolve to the numeric playlist id the watchlist
                // adapter fetches by, mirroring Boomplay's content-id resolution.
                sourceUrl = audiomackLink.CanonicalUrl;
                var details = _audiomackClient is null
                    ? null
                    : await _audiomackClient.GetPlaylistDetailsAsync(audiomackLink.ArtistSlug, audiomackLink.Slug, cancellationToken);
                if (string.IsNullOrWhiteSpace(details?.Id))
                {
                    return BadRequest("Audiomack playlist id could not be resolved.");
                }

                normalizedSourceId = details.Id.Trim();
                sourceUrl = details.CanonicalUrl ?? sourceUrl;
            }
            else if (!string.IsNullOrWhiteSpace(sourceUrl)
                     && AudiomackIdNormalizer.TryParseAudiomackUrl(sourceUrl, out var audiomackSourceLink)
                     && string.Equals(audiomackSourceLink.Type, "playlist", StringComparison.Ordinal))
            {
                sourceUrl = audiomackSourceLink.CanonicalUrl;
            }
            else
            {
                sourceUrl = null;
            }

            // For the virtual home-trending feed, persist the chart market the user was
            // shown (the browser-derived country); the watchlist chart read falls back
            // to the configured country when it is absent.
            sourceStorefront = IsHomeTrendingSourceId(normalizedSourceId)
                ? AudiomackMarketResolver.NormalizeConfiguredCountry(request.SourceStorefront)
                : null;
        }
        else if (!string.Equals(normalizedSource, "boomplay", StringComparison.OrdinalIgnoreCase))
        {
            sourceUrl = null;
            sourceStorefront = null;
        }

        if (string.Equals(normalizedSource, "boomplay", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(sourceUrl))
            {
                sourceUrl = $"https://www.boomplay.com/playlists/{Uri.EscapeDataString(normalizedSourceId)}";
            }
            else if (!BoomplayMetadataService.TryParseBoomplayUrl(sourceUrl, out var sourceType, out _)
                     || !string.Equals(sourceType, "playlist", StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest("Boomplay playlist URL is invalid.");
            }

            string? resolvedSourceId;
            try
            {
                resolvedSourceId = await _boomplayMetadataService.ResolveContentIdAsync(
                    "playlist",
                    normalizedSourceId,
                    cancellationToken);
            }
            catch (BoomplaySourceException ex)
            {
                return BadRequest(new { error = ex.FailureCode });
            }
            if (string.IsNullOrWhiteSpace(resolvedSourceId))
            {
                return BadRequest("Boomplay playlist id could not be resolved.");
            }

            normalizedSourceId = resolvedSourceId;
        }

        var added = await _repository.AddPlaylistWatchlistAsync(
            normalizedSource,
            normalizedSourceId,
            new PlaylistWatchlistMetadataInput(
                request.Name,
                request.ImageUrl,
                request.Description,
                request.TrackCount,
                SourceUrl: sourceUrl,
                SourceStorefront: sourceStorefront),
            cancellationToken);

        if (added is null)
        {
            return StatusCode(500, "Failed to add playlist watchlist entry.");
        }

        await ApplyGlobalRoutingTemplateToPlaylistAsync(
            normalizedSource,
            normalizedSourceId,
            cancellationToken);

        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"Playlist watchlist added: {request.Name}."));

        if (_watchlistCoordinator != null)
        {
            await _watchlistCoordinator.TriggerPlaylistOnceAsync(added.Source, added.SourceId, cancellationToken);
        }

        return Ok(added);
    }

    [HttpPost("priority-order")]
    public async Task<IActionResult> UpdatePriorityOrder([FromBody] IReadOnlyList<PlaylistWatchlistPriorityRequest>? request, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        if (request == null || request.Count == 0)
        {
            return BadRequest("Playlist priority order is required.");
        }

        var watchlist = await _repository.GetPlaylistWatchlistAsync(cancellationToken);
        // Case-insensitive keys can collide when two monitored rows differ only by case;
        // ToDictionary would throw and turn a bad request into a 500.
        var existingByKey = new Dictionary<string, PlaylistWatchlistDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in watchlist)
        {
            // Legacy rows can keep surrounding whitespace in the stored id; the request
            // side is trimmed, so the key must be too or that row could never reorder.
            var key = $"{WatchlistPreferenceNormalizer.PlaylistSource(item.Source)}:{item.SourceId.Trim()}";
            if (!existingByKey.TryAdd(key, item))
            {
                return BadRequest("Monitored playlists contain source ids that differ only by case; remove one before reordering.");
            }
        }
        if (request.Count != existingByKey.Count)
        {
            return BadRequest("Playlist priority order must include every monitored playlist.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var priorities = new List<(string Source, string SourceId, int SyncPriority)>(request.Count);
        for (var index = 0; index < request.Count; index++)
        {
            var item = request[index];
            if (item == null
                || string.IsNullOrWhiteSpace(item.Source)
                || string.IsNullOrWhiteSpace(item.SourceId))
            {
                return BadRequest("Playlist source and id are required.");
            }

            // Match on the normalized key but persist the stored spelling, so a
            // request with surrounding whitespace or different casing updates the
            // real row instead of silently doing nothing.
            var key = $"{WatchlistPreferenceNormalizer.PlaylistSource(item.Source)}:{item.SourceId.Trim()}";
            if (!existingByKey.TryGetValue(key, out var existing))
            {
                return BadRequest("Playlist priority order contains a playlist that is not monitored.");
            }

            if (!seen.Add($"{existing.Source}:{existing.SourceId.Trim()}"))
            {
                return BadRequest("Playlist priority order contains duplicate playlists.");
            }

            priorities.Add((
                existing.Source,
                existing.SourceId,
                index + 1));
        }

        var updatedRows = await _repository.UpdatePlaylistWatchlistPrioritiesAsync(priorities, cancellationToken);
        if (updatedRows != priorities.Count)
        {
            // A row that vanished (or a case-colliding legacy duplicate) means the order was
            // not fully applied; reporting Ok would claim a reorder that did not happen.
            return Conflict("Playlist priority order could not be applied; the monitored playlist list changed.");
        }

        var updated = await _repository.GetPlaylistWatchlistAsync(cancellationToken);
        _watchlistCoordinator?.ResetPlaylistRuntimeStateForAll(updated);
        // No run request: priority changes apply from the next authorized cycle and must
        // not launch a full snapshot run on their own.
        return Ok(new
        {
            updated = priorities.Count
        });
    }

    public sealed record PlaylistWatchPreferenceRequest(
        string Source,
        string SourceId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<long?> FolderId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<long?> AtmosFolderId,
        string? Service,
        List<string>? SyncTargets,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<string?> PreferredEngine,
        DownloadEngineOrderSettings? DownloadEngineOrder,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<string?> DownloadVariantMode,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PatchValue<string?> SyncMode,
        bool? UpdateArtwork,
        bool? ReuseSavedArtwork,
        List<PlaylistTrackRoutingRule>? RoutingRules = null,
        List<PlaylistTrackBlockRule>? BlockRules = null);

    [HttpGet("preferences")]
    public async Task<IActionResult> GetPreferences(CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var items = await _repository.GetPlaylistWatchPreferencesAsync(cancellationToken);
        var monitored = (await _repository.GetPlaylistWatchlistAsync(cancellationToken))
            // Preferences store a trimmed id, so a padded legacy watchlist row must be
            // trimmed here too or its own preference is hidden as orphaned.
            .Select(item => $"{WatchlistPreferenceNormalizer.PlaylistSource(item.Source)}:{item.SourceId.Trim()}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The global routing template is an internal storage row, and a preference left
        // behind by a removed playlist is not a monitored playlist's settings: neither
        // belongs in the UI's preference list.
        var visible = items.Where(item =>
            !string.Equals(item.Source, GlobalRoutingTemplateSource, StringComparison.OrdinalIgnoreCase)
            && monitored.Contains($"{WatchlistPreferenceNormalizer.PlaylistSource(item.Source)}:{item.SourceId.Trim()}"))
            .ToList();
        return Ok(visible);
    }

    [HttpGet("preferences/{source}/{sourceId}")]
    public async Task<IActionResult> GetPreference(string source, string sourceId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        var item = await _repository.GetPlaylistWatchPreferenceAsync(normalizedSource, sourceId, cancellationToken);
        return item is null ? Ok(new { }) : Ok(item);
    }

    [HttpPost("preferences")]
    public async Task<IActionResult> SavePreferences([FromBody] List<PlaylistWatchPreferenceRequest> requests, CancellationToken cancellationToken)
    {
        if (requests is null || requests.Count == 0)
        {
            return BadRequest("No playlist preferences provided.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var validFolderIds = await GetValidFolderIdsAsync(cancellationToken);
        // Validate the whole batch before writing anything: a partially applied batch that
        // still answers 400 leaves the caller unable to tell which items were saved.
        foreach (var request in requests)
        {
            var validationError = ValidatePlaylistPreferenceRequest(request, validFolderIds);
            if (validationError != null)
            {
                return BadRequest(validationError);
            }
        }

        // A preference for a playlist that is not monitored would only be hidden again by
        // the preference listing, so the batch is refused instead of storing invisible rows.
        var monitoredItems = new List<PlaylistWatchlistDto>(requests.Count);
        foreach (var request in requests)
        {
            var monitoredItem = await FindWatchlistItemAsync(request.Source, request.SourceId, cancellationToken);
            if (monitoredItem is null)
            {
                return BadRequest(
                    $"Playlist {WatchlistPreferenceNormalizer.PlaylistSource(request.Source)}:{request.SourceId.Trim()} is not monitored.");
            }

            monitoredItems.Add(monitoredItem);
        }

        var connectedTargets = await _playlistSyncService.GetConfiguredTargetServicesAsync(cancellationToken);
        var plans = new List<PreparedPreferenceSave>(requests.Count);
        for (var index = 0; index < requests.Count; index++)
        {
            var plan = await PreparePreferenceSaveAsync(
                requests[index], monitoredItems[index], connectedTargets, cancellationToken);
            if (plan is null)
            {
                // Unreachable today (the request key was validated above); a null plan can
                // only mean a malformed key, which is a client error, not a server fault.
                return BadRequest("Playlist source and id are required.");
            }

            plans.Add(plan);
        }

        // One transaction for the whole batch: if any row fails, no row is saved, so a caller
        // never has to infer which half of the list landed.
        var saved = await _repository.UpsertPlaylistWatchPreferencesAsync(
            plans.Select(static plan => plan.Input).ToList(),
            cancellationToken);
        if (saved.Count != plans.Count || saved.Any(static item => item is null))
        {
            return StatusCode(500, "Failed to save playlist preference.");
        }

        for (var index = 0; index < plans.Count; index++)
        {
            if (saved[index] is { } preference)
            {
                await SaveSinglePreferenceAsync(plans[index], preference, cancellationToken);
            }
        }

        // No run request: saving preferences (including a first destination) takes
        // effect from the next authorized cycle or a manual check.
        return Ok(saved);
    }

    /// <summary>
    /// Finishes one saved preference by provisioning its target playlist containers.
    /// </summary>
    private async Task SaveSinglePreferenceAsync(
        PreparedPreferenceSave plan,
        PlaylistWatchPreferenceDto preference,
        CancellationToken cancellationToken)
    {
        // Create the destination playlist container (name/description/artwork) on every
        // newly-configured target immediately, instead of waiting for the first batch of
        // tracks to download and the periodic reconciliation pass to happen to run. A
        // playlist without a destination folder is disabled by the coordinator, so it has
        // nothing to sync and no container to create.
        if (plan.Item is { } item && preference.DestinationFolderId is > 0)
        {
            try
            {
                await _playlistSyncService.EnsureTargetPlaylistContainersAsync(item, preference, cancellationToken);
            }
            catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                // Best-effort -- the normal reconciliation/target-sync pipeline will retry
                // container creation on its own schedule if this attempt fails.
            }
        }
    }

    private sealed record PreparedPreferenceSave(
        LibraryRepository.PlaylistWatchPreferenceUpsertInput Input,
        PlaylistWatchlistDto? Item);

    private async Task<PreparedPreferenceSave?> PreparePreferenceSaveAsync(
        PlaylistWatchPreferenceRequest request,
        PlaylistWatchlistDto monitoredItem,
        IReadOnlyList<string> connectedTargets,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Source) || string.IsNullOrWhiteSpace(request.SourceId))
        {
            return null;
        }

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(monitoredItem.Source);
        // The monitored row owns the stored spelling. Saving under the request's spelling
        // would create a second preference row that the coordinator - which keys by the
        // stored playlist - never sees.
        var sourceId = monitoredItem.SourceId;
        var existing = await _repository.GetPlaylistWatchPreferenceAsync(normalizedSource, sourceId, cancellationToken);
        var normalizedArtwork = NormalizeArtworkPreference(
            request.ReuseSavedArtwork ?? existing?.ReuseSavedArtwork ?? false);
        var preferredEngine = WatchlistPreferenceNormalizer.PreferredEngine(request.PreferredEngine.Value);
        var preferredEngineIsCustom = string.Equals(preferredEngine, DownloadSourceCatalog.Custom, StringComparison.Ordinal);
        // The order column is written only when an order is actually persisted, or when
        // leaving Custom deliberately clears a stored one.
        var downloadEngineOrderSpecified = request.DownloadEngineOrder != null
            || (request.PreferredEngine.IsSpecified && !preferredEngineIsCustom);
        var downloadEngineOrder = preferredEngineIsCustom && request.DownloadEngineOrder is { } requestedOrder
            ? NormalizePlaylistDownloadEngineOrder(requestedOrder)
            : null;
        var syncTargets = NormalizePlaylistSyncTargets(request.SyncTargets, request.Service, existing)
            .Where(target => connectedTargets.Contains(target, StringComparer.OrdinalIgnoreCase)).ToList();
        var legacyService = syncTargets.Count > 0
            ? syncTargets[0]
            : "none";

        // Explicit JSON null is a clear for the PatchValue fields: PatchValue marks every
        // present token as specified, so a null variant/sync field is written as null while
        // an absent property keeps the stored value. Routing/block rule lists are plain
        // nullable lists - null there is indistinguishable from omission and keeps the
        // stored rules.
        return new PreparedPreferenceSave(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                normalizedSource,
                sourceId,
                request.FolderId.Value,
                legacyService,
                syncTargets,
                preferredEngine,
                downloadEngineOrder,
                request.DownloadVariantMode.IsSpecified
                    ? WatchlistPreferenceNormalizer.DownloadVariantMode(request.DownloadVariantMode.Value)
                    : null,
                request.SyncMode.IsSpecified
                    ? WatchlistPreferenceNormalizer.SyncMode(request.SyncMode.Value)
                    : null,
                normalizedArtwork.UpdateArtwork,
                normalizedArtwork.ReuseSavedArtwork,
                request.RoutingRules == null
                    ? null
                    : WatchlistPreferenceNormalizer.RoutingRules(request.RoutingRules),
                request.BlockRules == null
                    ? null
                    : WatchlistPreferenceNormalizer.BlockRules(request.BlockRules),
                request.AtmosFolderId.Value,
                DestinationFolderIdSpecified: request.FolderId.IsSpecified,
                AtmosDestinationFolderIdSpecified: request.AtmosFolderId.IsSpecified,
                PreferredEngineSpecified: request.PreferredEngine.IsSpecified,
                DownloadEngineOrderSpecified: downloadEngineOrderSpecified,
                DownloadVariantModeSpecified: request.DownloadVariantMode.IsSpecified,
                SyncModeSpecified: request.SyncMode.IsSpecified,
                RoutingRulesSpecified: request.RoutingRules != null,
                IgnoreRulesSpecified: request.BlockRules != null),
            monitoredItem);
    }

    [HttpDelete("{source}/{sourceId}")]
    public async Task<IActionResult> Remove(string source, string sourceId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        var removed = await _repository.RemovePlaylistWatchlistAsync(normalizedSource, sourceId, cancellationToken);
        if (removed)
        {
            _watchlistCoordinator?.ResetPlaylistRuntimeState(normalizedSource, sourceId);
            _playlistVisualService.DeleteStoredVisuals(normalizedSource, sourceId);
        }
        return Ok(new { removed });
    }

    [HttpPost("trigger-check")]
    public async Task<IActionResult> TriggerAll(CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var items = await _repository.GetPlaylistWatchlistAsync(cancellationToken);
        var trigger = _watchlistCoordinator == null
            ? null
            : await _watchlistCoordinator.TriggerRunOnceAsync(cancellationToken);

        return Ok(new { queued = trigger?.Scheduled == true, pending = items.Count, status = trigger?.Status.ToString() });
    }

    [HttpPost("trigger-check/{source}/{sourceId}")]
    public async Task<IActionResult> TriggerOne(string source, string sourceId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var item = await FindWatchlistItemAsync(source, sourceId, cancellationToken);
        if (item == null)
        {
            return NotFound(PlaylistWatchlistEntryNotFoundMessage);
        }

        var trigger = _watchlistCoordinator == null
            ? null
            : await _watchlistCoordinator.TriggerPlaylistOnceAsync(item.Source, item.SourceId, cancellationToken);

        return Ok(new { triggered = trigger?.Scheduled == true ? 1 : 0, status = trigger?.Status.ToString() });
    }

    [HttpPost("reset-runtime")]
    public async Task<IActionResult> ResetRuntime(CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        if (_watchlistCoordinator == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Watchlist coordinator is unavailable.");
        }

        var result = await _watchlistCoordinator.ResetRuntimeAsync(cancellationToken);
        var cleanup = result.Cleanup;

        return Ok(new
        {
            reset = true,
            reconciliationRequestsCleared = cleanup.ReconciliationRequestsDeleted,
            targetSyncJobsCleared = cleanup.SyncJobsDeleted,
            finalizationRowsCleared = cleanup.FinalizationOutboxDeleted,
            claimsCleared = cleanup.ClaimsDeleted,
            schedulerRowsCleared = cleanup.SchedulerRowsDeleted,
            sourceCircuitsCleared = cleanup.SourceCircuitsDeleted,
            targetCircuitsCleared = cleanup.TargetCircuitsDeleted,
            playlistStatesCleared = cleanup.PlaylistStatesDeleted,
            artistStatesCleared = cleanup.ArtistStatesDeleted,
            triggered = result.TriggerStatus is not WatchlistTriggerStatus.Disabled,
            triggerStatus = result.TriggerStatus.ToString()
        });
    }

    [HttpPost("{source}/{sourceId}/reset-runtime")]
    public async Task<IActionResult> ResetPlaylistRuntime(string source, string sourceId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var item = await FindWatchlistItemAsync(source, sourceId, cancellationToken);
        if (item == null)
        {
            return NotFound(PlaylistWatchlistEntryNotFoundMessage);
        }

        if (await IsPlaylistRunActiveAsync(item.Source, item.SourceId, cancellationToken))
        {
            // The coordinator owns this playlist right now; writing its durable state
            // underneath the active run would let the run overwrite the reset.
            return Conflict(new { message = "A watchlist run is processing this playlist. Retry when it finishes." });
        }

        await ResetPlaylistPersistentStateAsync(item.Source, item.SourceId, cancellationToken);
        var repairedFinalizations = _watchlistFinalizationService == null
            ? 0
            : await _watchlistFinalizationService.RepairPlaylistAsync(item, cancellationToken);
        if (_watchlistCoordinator != null)
        {
            await _watchlistCoordinator.ResetSourceCircuitAsync(item.Source, cancellationToken);
        }
        _watchlistCoordinator?.ResetPlaylistRuntimeState(item.Source, item.SourceId);
        var recoveredClaims = await _playlistWatchReconciler.RecoverInvalidPendingWatchClaimsAsync(cancellationToken);

        // No run request: a per-playlist reset applies from the next authorized cycle.
        // (Resetting the whole Watchlist runtime remains an authorized trigger.)
        return Ok(new
        {
            reset = true,
            source = item.Source,
            sourceId = item.SourceId,
            recoveredClaims,
            repairedFinalizations,
            triggered = false,
            triggerStatus = (string?)null
        });
    }

    [HttpPost("{source}/{sourceId}/reset-and-skip")]
    public async Task<IActionResult> ResetPlaylistAndSkip(string source, string sourceId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var item = await FindWatchlistItemAsync(source, sourceId, cancellationToken);
        if (item == null)
        {
            return NotFound(PlaylistWatchlistEntryNotFoundMessage);
        }

        var watchlist = await _repository.GetPlaylistWatchlistAsync(cancellationToken);
        if (watchlist.Count == 0)
        {
            return Ok(new { reset = true, skipped = false, reason = "No monitored playlists." });
        }

        if (await IsPlaylistRunActiveAsync(item.Source, item.SourceId, cancellationToken))
        {
            return Conflict(new { message = "A watchlist run is processing this playlist. Retry when it finishes." });
        }

        await ResetPlaylistPersistentStateAsync(item.Source, item.SourceId, cancellationToken);
        if (_watchlistCoordinator != null)
        {
            await _watchlistCoordinator.ResetSourceCircuitAsync(item.Source, cancellationToken);
        }
        _watchlistCoordinator?.ResetPlaylistRuntimeState(item.Source, item.SourceId);

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(item.Source);
        var currentIndex = -1;
        for (var index = 0; index < watchlist.Count; index++)
        {
            var entry = watchlist[index];
            if (string.Equals(entry.Source, normalizedSource, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.SourceId, item.SourceId, StringComparison.OrdinalIgnoreCase))
            {
                currentIndex = index;
                break;
            }
        }

        PlaylistWatchlistDto? next = null;
        if (currentIndex >= 0 && watchlist.Count > 1)
        {
            next = watchlist[(currentIndex + 1) % watchlist.Count];
            if (string.Equals(next.Source, normalizedSource, StringComparison.OrdinalIgnoreCase)
                && string.Equals(next.SourceId, item.SourceId, StringComparison.OrdinalIgnoreCase))
            {
                next = null;
            }
        }

        // No run request: reset-and-skip advances the user's attention to the next
        // playlist in the list, but must not launch a full snapshot cycle.
        return Ok(new
        {
            reset = true,
            skipped = next != null,
            nextSource = next?.Source,
            nextSourceId = next?.SourceId,
            triggered = false,
            triggerStatus = (string?)null
        });
    }

    [HttpPost("{source}/{sourceId}/sync")]
    public async Task<IActionResult> Sync(string source, string sourceId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var item = await FindWatchlistItemAsync(source, sourceId, cancellationToken);
        if (item == null)
        {
            return NotFound(PlaylistWatchlistEntryNotFoundMessage);
        }

        var repairNotifications = _watchlistFinalizationService == null
            ? 0
            : await _watchlistFinalizationService.RepairPlaylistAsync(
                item,
                cancellationToken);
        var reconciliation = await _playlistWatchReconciler.ReconcilePlaylistAsync(
            item,
            cancellationToken,
            forceMediaServerSync: true);
        var preference = await _repository.GetPlaylistWatchPreferenceAsync(item.Source, item.SourceId, cancellationToken);
        var candidates = await _playlistWatchReconciler.GetCachedPlaylistTrackCandidatesAsync(
            item.Source,
            item.SourceId,
            cancellationToken);
        var result = await _playlistSyncService.SyncAvailablePlaylistTracksAsync(
            item,
            preference,
            candidates,
            force: true,
            cancellationToken);
        return Ok(new
        {
            RepairNotifications = repairNotifications,
            reconciliation.Success,
            reconciliation.Message,
            reconciliation.SourceTracks,
            reconciliation.IgnoredTracks,
            reconciliation.LocalTracks,
            reconciliation.QueuedTracks,
            reconciliation.CompletedTracks,
            reconciliation.FailedTracks,
            PlaylistId = result.PlaylistId,
            SyncedTracks = result.SyncedTracks,
            LocalMatches = result.LocalMatches,
            TargetMatches = result.TargetMatches,
            MissingTracks = result.MissingTracks,
            MetadataMatches = result.MetadataMatches,
            SearchMatches = result.SearchMatches,
            SyncMessage = result.Message
        });
    }

    public sealed record PlaylistMergeSourceRequest(string Source, string SourceId);

    public sealed record PlaylistMergeRequest(
        List<PlaylistMergeSourceRequest> Playlists,
        string? Name,
        string? Description,
        string? ArtworkDataUrl,
        string? ArtworkSource,
        string? ArtworkSourceId,
        string? SyncMode,
        bool? SyncToPlex,
        bool? SyncToJellyfin,
        bool? SyncToNavidrome,
        string? ExistingPlexPlaylistId,
        string? ExistingJellyfinPlaylistId,
        string? ExistingNavidromePlaylistId);

    /// <summary>
    /// The servers that can actually receive a sync right now. The merge panel uses this so it
    /// never offers a target the per-target writers would reject as unconfigured, which
    /// previously surfaced as a silent or partial failure.
    /// </summary>
    /// <summary>
    /// Connected servers, shared by the merge panel and the per-playlist sync menus so the two
    /// can never disagree about what is available.
    /// </summary>
    /// <summary>
    /// Reads one library playlist's sync schedule.
    /// </summary>
    [HttpGet("sync-schedule")]
    public async Task<IActionResult> GetSyncSchedule(
        [FromQuery] string source,
        [FromQuery] string sourceId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(sourceId))
        {
            return BadRequest("A schedule needs a source and a playlist id.");
        }

        if (_playlistSyncScheduleStore is null)
        {
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new { message = "Playlist schedules are not available in this deployment." });
        }

        var entry = await _playlistSyncScheduleStore.GetAsync(source, sourceId, cancellationToken);
        return Ok(entry is null
            ? new
            {
                cadence = "manual",
                targets = Array.Empty<string>(),
                excludedTrackIds = Array.Empty<string>(),
                description = default(string?),
                syncMode = default(string?),
                hasArtwork = false,
            }
            : new
            {
                cadence = entry.Cadence.ToString(),
                targets = entry.Targets,
                excludedTrackIds = entry.ExcludedTrackIds,
                description = entry.Description,
                syncMode = entry.SyncMode,
                hasArtwork = entry.Artwork is { Length: > 0 },
                lastRunAtUtc = entry.LastRunAtUtc,
                lastRunMessage = entry.LastRunMessage,
                lastRunSucceeded = entry.LastRunSucceeded,
                nextRunAtUtc = entry.Cadence == PlaylistSyncCadence.Manual ? null : entry.NextRunAtUtc,
            });
    }

    /// <summary>
    /// Sets one library playlist's sync schedule.
    /// <para>
    /// A playlist is only ever synced on a schedule to destinations the user picked here. A cadence
    /// with no destinations is refused rather than stored, because a schedule that could fire with
    /// nowhere to send the playlist would report success while doing nothing.
    /// </para>
    /// </summary>
    [HttpPost("sync-schedule")]
    public async Task<IActionResult> SetSyncSchedule(
        [FromBody] PlaylistSyncScheduleRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null
            || string.IsNullOrWhiteSpace(request.Source)
            || string.IsNullOrWhiteSpace(request.SourcePlaylistId))
        {
            return BadRequest("A schedule needs a source and a playlist id.");
        }

        if (_playlistSyncScheduleStore is null)
        {
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new { message = "Playlist schedules are not available in this deployment." });
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(request.Source);
        var normalizedSourceId = request.SourcePlaylistId.Trim();

        // A schedule for a playlist that is not monitored would fire forever with
        // nothing to read, so it is refused rather than stored. The monitored row keeps
        // its stored spelling, so a caller that differs only by case must still match.
        var monitored = await FindWatchlistItemAsync(normalizedSource, normalizedSourceId, cancellationToken);
        if (monitored is null)
        {
            return NotFound(PlaylistWatchlistEntryNotFoundMessage);
        }

        if (!Enum.TryParse<PlaylistSyncCadence>(request.Cadence, ignoreCase: true, out var cadence)
            || !Enum.IsDefined(cadence))
        {
            return BadRequest("That sync frequency is not one this app offers.");
        }

        if (cadence != PlaylistSyncCadence.Manual)
        {
            if (request.Targets is null || request.Targets.Count == 0)
            {
                return BadRequest("Choose at least one destination to sync this playlist to.");
            }

            // Only destinations this deployment can actually write to are accepted. Silently storing
            // an unknown id would produce a schedule that fails on every pass, and the user would see
            // repeated failures for a destination they thought was connected.
            var known = (await _playlistSyncService.GetConfiguredTargetServicesAsync(cancellationToken))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unknown = request.Targets
                .Where(target => !string.IsNullOrWhiteSpace(target))
                .Select(target => target.Trim())
                .Where(target => !known.Contains(target))
                .ToList();
            if (unknown.Count > 0)
            {
                return BadRequest(
                    $"Not a connected destination: {string.Join(", ", unknown)}.");
            }
        }

        // The artwork and description are validated by the store, which throws a plain
        // ArgumentException for a bad type, an oversized upload or a mode that is not one this app
        // offers. Those are client mistakes, so they become a 400 with the reason rather than a 500.
        PlaylistSyncScheduleEntry entry;
        try
        {
            // Key the schedule by the monitored row's spelling: the scheduler's watched
            // check reads the stored watchlist key, so saving the request's casing would
            // make the entry unrecognizable to it.
            entry = await _playlistSyncScheduleStore.SaveAsync(
                monitored.Source,
                monitored.SourceId,
                cadence,
                request.Targets,
                request.ExcludedTrackIds,
                request.ArtworkDataUrl,
                request.Description,
                request.SyncMode,
                cancellationToken);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }

        return Ok(new
        {
            cadence = entry.Cadence.ToString(),
            targets = entry.Targets,
            excludedTrackIds = entry.ExcludedTrackIds,
            description = entry.Description,
            syncMode = entry.SyncMode,
            hasArtwork = entry.Artwork is { Length: > 0 },
            nextRunAtUtc = entry.Cadence == PlaylistSyncCadence.Manual ? null : entry.NextRunAtUtc,
        });
    }

    [HttpGet("sync-targets")]
    public async Task<IActionResult> GetSyncTargets(CancellationToken cancellationToken)
    {
        var targets = await _playlistSyncService.GetConfiguredTargetServicesAsync(cancellationToken);
        // The kind is returned so a caller can offer platforms without also offering the
        // self-hosted servers, which those surfaces sync through other paths.
        return Ok(targets.Select(target => new
        {
            value = target,
            kind = _playlistSyncTargetRegistry?.Find(target)?.TargetKind.ToString().ToLowerInvariant()
                   ?? (PlaylistTargetPresentation.IsLibraryServer(target)
                       ? PlaylistTargetPresentation.LibraryKind
                       : PlaylistTargetPresentation.PlatformKind),
            label = PlaylistTargetPresentation.Label(target)
        }));
    }

    [HttpGet("merge-target-servers")]
    public async Task<IActionResult> GetMergeTargetServers(CancellationToken cancellationToken)
    {
        var targets = await _playlistSyncService.GetConfiguredTargetServicesAsync(cancellationToken);
        return Ok(targets.Select(target => new
        {
            value = target,
            label = PlaylistTargetPresentation.Label(target)
        }));
    }

    [HttpGet("merge-target-playlists")]
    public async Task<IActionResult> GetMergeTargetPlaylists([FromQuery] string? target, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedTarget = string.IsNullOrWhiteSpace(target)
            ? string.Empty
            : target.Trim().ToLowerInvariant();
        if (!string.Equals(normalizedTarget, "plex", StringComparison.Ordinal)
            && !string.Equals(normalizedTarget, "jellyfin", StringComparison.Ordinal)
            && !string.Equals(normalizedTarget, "navidrome", StringComparison.Ordinal))
        {
            return BadRequest("target must be 'plex', 'jellyfin', or 'navidrome'.");
        }

        var playlists = await _playlistSyncService.GetTargetPlaylistsAsync(normalizedTarget, cancellationToken);
        return Ok(playlists);
    }

    [HttpPost("merge-sync")]
    public async Task<IActionResult> MergeSync([FromBody] PlaylistMergeRequest request, CancellationToken cancellationToken)
    {
        if (request is null || request.Playlists is null || request.Playlists.Count < 2)
        {
            return BadRequest("Select at least two monitored playlists to merge.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedSelections = request.Playlists
            .Where(selection => selection is not null)
            .Select(selection => selection!)
            .Where(selection => !string.IsNullOrWhiteSpace(selection.Source)
                && !string.IsNullOrWhiteSpace(selection.SourceId))
            .Select(selection => new
            {
                Source = WatchlistPreferenceNormalizer.PlaylistSource(selection.Source),
                SourceId = selection.SourceId.Trim()
            })
            .Distinct()
            .ToList();
        if (normalizedSelections.Count < 2)
        {
            return BadRequest("Select at least two valid monitored playlists to merge.");
        }

        var syncToPlex = request.SyncToPlex == true;
        var syncToJellyfin = request.SyncToJellyfin == true;
        var syncToNavidrome = request.SyncToNavidrome == true;
        if (!syncToPlex && !syncToJellyfin && !syncToNavidrome)
        {
            return BadRequest("Select Plex, Jellyfin, or Navidrome as a merge target.");
        }

        var allItems = await _repository.GetPlaylistWatchlistAsync(cancellationToken);
        var selectedSources = new List<PlaylistSyncService.PlaylistMergeSourceInput>(normalizedSelections.Count);
        var missingSelections = new List<string>();

        foreach (var selection in normalizedSelections)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var item = allItems.FirstOrDefault(entry =>
                string.Equals(entry.Source, selection.Source, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.SourceId, selection.SourceId, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                missingSelections.Add($"{selection.Source}:{selection.SourceId}");
                continue;
            }

            var preference = await _repository.GetPlaylistWatchPreferenceAsync(
                item.Source,
                item.SourceId,
                cancellationToken);
            var candidates = await _playlistWatchReconciler.GetPlaylistTrackCandidatesAsync(
                item.Source,
                item.SourceId,
                cancellationToken);
            selectedSources.Add(new PlaylistSyncService.PlaylistMergeSourceInput(item, preference, candidates));
        }

        if (missingSelections.Count > 0)
        {
            return NotFound(new
            {
                message = "One or more selected playlists are no longer monitored.",
                missing = missingSelections
            });
        }

        var sourceUserName = User?.Identity?.Name?.Trim();
        var result = await _playlistSyncService.MergeAndSyncPlaylistsAsync(
            selectedSources,
            new PlaylistSyncService.PlaylistMergeSyncRequest(
                request.Name,
                request.Description,
                request.ArtworkDataUrl,
                request.ArtworkSource,
                request.ArtworkSourceId,
                sourceUserName,
                request.SyncMode,
                syncToPlex,
                syncToJellyfin,
                syncToNavidrome,
                request.ExistingPlexPlaylistId,
                request.ExistingJellyfinPlaylistId,
                request.ExistingNavidromePlaylistId),
            cancellationToken);

        if (!result.Success)
        {
            return BadRequest(result);
        }

        return Ok(result);
    }

    [HttpPost("{source}/{sourceId}/refresh-artwork")]
    public async Task<IActionResult> RefreshArtwork(string source, string sourceId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var item = await FindWatchlistItemAsync(source, sourceId, cancellationToken);
        if (item == null)
        {
            return NotFound(PlaylistWatchlistEntryNotFoundMessage);
        }

        var previousRevision = _playlistVisualService.GetActiveArtworkRevision(item.Source, item.SourceId);
        var refreshedItem = await _playlistWatchReconciler.RefreshPlaylistMetadataOnlyAsync(
            item,
            cancellationToken,
            forceArtworkRefresh: true);
        var currentRevision = _playlistVisualService.GetActiveArtworkRevision(item.Source, item.SourceId);
        var artworkChanged = !string.IsNullOrWhiteSpace(currentRevision)
            && !string.Equals(previousRevision, currentRevision, StringComparison.OrdinalIgnoreCase);
        var artworkSync = artworkChanged
            ? await SyncArtworkForWatchlistItemAsync(refreshedItem, cancellationToken)
            : null;
        return Ok(new { refreshed = true, artworkChanged, artworkSync });
    }

    [HttpGet("{source}/{sourceId}/visual")]
    public IActionResult GetVisual(string source, string sourceId, [FromQuery] string? file = null)
    {
        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        var visual = string.IsNullOrWhiteSpace(file)
            ? _playlistVisualService.GetStoredVisual(normalizedSource, sourceId)
            : _playlistVisualService.GetStoredVisuals(normalizedSource, sourceId)
                .FirstOrDefault(item => string.Equals(Path.GetFileName(item.FilePath), file, StringComparison.OrdinalIgnoreCase));
        if (visual == null || !System.IO.File.Exists(visual.FilePath))
        {
            return NotFound();
        }

        // This endpoint is [Authorize]d: a shared/public cache must never store one
        // user's playlist artwork and serve it to another.
        Response.Headers.CacheControl = "private, max-age=3600";
        return PhysicalFile(visual.FilePath, visual.ContentType);
    }

    [HttpGet("{source}/{sourceId}/visuals")]
    public IActionResult GetVisuals(string source, string sourceId)
    {
        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        var items = _playlistVisualService.GetStoredVisuals(normalizedSource, sourceId)
            .Select(item => new
            {
                fileName = Path.GetFileName(item.FilePath),
                url = item.Url,
                isActive = item.IsActive
            })
            .ToList();
        return Ok(items);
    }

    public sealed record PlaylistVisualSelectRequest(string FileName);

    [HttpPost("{source}/{sourceId}/visuals/select")]
    public async Task<IActionResult> SelectVisual(string source, string sourceId, [FromBody] PlaylistVisualSelectRequest request, CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.FileName))
        {
            return BadRequest("FileName is required.");
        }

        // A stored visual is a bare file name in the playlist's visual folder. A value with
        // a separator is a path traversal attempt, not a stored visual.
        var fileName = request.FileName.Trim();
        if (!string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal)
            || fileName.IndexOf('\\') >= 0)
        {
            return BadRequest("FileName must be a single stored visual file name.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        var previousRevision = _playlistVisualService.GetActiveArtworkRevision(normalizedSource, sourceId);
        var updated = _playlistVisualService.SetActiveVisual(normalizedSource, sourceId, fileName);
        if (!updated)
        {
            return NotFound("Playlist visual not found.");
        }

        var activeVisual = _playlistVisualService.GetStoredVisual(normalizedSource, sourceId);
        if (activeVisual != null)
        {
            await _repository.UpdatePlaylistWatchlistMetadataAsync(
                normalizedSource,
                sourceId,
                new PlaylistWatchlistMetadataInput(
                    null,
                    activeVisual.Url,
                    null,
                    null),
                cancellationToken);
        }

        var item = await FindWatchlistItemAsync(normalizedSource, sourceId, cancellationToken);
        var currentRevision = _playlistVisualService.GetActiveArtworkRevision(normalizedSource, sourceId);
        var artworkChanged = !string.IsNullOrWhiteSpace(currentRevision)
            && !string.Equals(previousRevision, currentRevision, StringComparison.OrdinalIgnoreCase);
        var artworkSync = artworkChanged && item != null && activeVisual != null
            ? await SyncArtworkForWatchlistItemAsync(item with { ImageUrl = activeVisual.Url }, cancellationToken)
            : null;

        return Ok(new { updated = true, imageUrl = activeVisual?.Url, artworkChanged, artworkSync });
    }

    [HttpGet("{source}/{sourceId}/routing-rules")]
    public async Task<IActionResult> GetRoutingRules(string source, string sourceId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        var pref = await _repository.GetPlaylistWatchPreferenceAsync(normalizedSource, sourceId, cancellationToken);
        return Ok(pref?.RoutingRules ?? Array.Empty<PlaylistTrackRoutingRule>());
    }

    [HttpPost("{source}/{sourceId}/routing-rules")]
    public async Task<IActionResult> SaveRoutingRules(string source, string sourceId, [FromBody] List<PlaylistTrackRoutingRule> rules, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        // The preference write refuses an empty key with an ArgumentException; validate here
        // so a malformed route is a client error instead of a 500.
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(sourceId))
        {
            return BadRequest("Playlist source and id are required.");
        }

        var normalizedRules = WatchlistPreferenceNormalizer.RoutingRules(rules);
        var validFolderIds = await GetValidFolderIdsAsync(cancellationToken);
        if (normalizedRules?.Any(rule => !validFolderIds.Contains(rule.DestinationFolderId)) == true)
        {
            return BadRequest("Routing destination folder was not found or is disabled.");
        }

        await UpsertWatchPreferenceRulesAsync(
            source,
            sourceId,
            normalizedRules,
            ignoreRules: null,
            cancellationToken,
            replaceRoutingRules: true);

        return Ok(new { saved = normalizedRules?.Count ?? 0 });
    }

    [HttpPost("{source}/{sourceId}/routing-rules/apply-globally")]
    public async Task<IActionResult> ApplyRoutingRulesGlobally(string source, string sourceId, [FromBody] List<PlaylistTrackRoutingRule> rules, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedRules = WatchlistPreferenceNormalizer.RoutingRules(rules);
        var validFolderIds = await GetValidFolderIdsAsync(cancellationToken);
        if (normalizedRules?.Any(rule => !validFolderIds.Contains(rule.DestinationFolderId)) == true)
        {
            return BadRequest("Routing destination folder was not found or is disabled.");
        }

        await SaveGlobalRoutingTemplateAsync(normalizedRules, cancellationToken);

        var watchlist = await _repository.GetPlaylistWatchlistAsync(cancellationToken);
        foreach (var item in watchlist)
        {
            var existing = await _repository.GetPlaylistWatchPreferenceAsync(
                WatchlistPreferenceNormalizer.PlaylistSource(item.Source),
                item.SourceId,
                cancellationToken);
            var applicableRules = FilterGlobalRoutingRulesForPreference(normalizedRules, existing);
            await UpsertWatchPreferenceRulesAsync(
                item.Source,
                item.SourceId,
                applicableRules,
                ignoreRules: null,
                cancellationToken,
                replaceRoutingRules: true);
        }

        return Ok(new
        {
            appliedRules = normalizedRules?.Count ?? 0,
            playlistsUpdated = watchlist.Count
        });
    }

    private async Task SaveGlobalRoutingTemplateAsync(
        IReadOnlyList<PlaylistTrackRoutingRule>? routingRules,
        CancellationToken cancellationToken)
    {
        var existing = await _repository.GetPlaylistWatchPreferenceAsync(
            GlobalRoutingTemplateSource,
            GlobalRoutingTemplateSourceId,
            cancellationToken);
        var normalizedArtwork = NormalizeArtworkPreference(existing?.ReuseSavedArtwork ?? false);
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                GlobalRoutingTemplateSource,
                GlobalRoutingTemplateSourceId,
                DestinationFolderId: null,
                Service: null,
                SyncTargets: null,
                PreferredEngine: null,
                DownloadEngineOrder: null,
                DownloadVariantMode: null,
                SyncMode: null,
                UpdateArtwork: normalizedArtwork.UpdateArtwork,
                ReuseSavedArtwork: normalizedArtwork.ReuseSavedArtwork,
                RoutingRules: routingRules,
                IgnoreRules: existing?.IgnoreRules,
                AtmosDestinationFolderId: null),
            cancellationToken);
    }

    private async Task ApplyGlobalRoutingTemplateToPlaylistAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
    {
        var template = await _repository.GetPlaylistWatchPreferenceAsync(
            GlobalRoutingTemplateSource,
            GlobalRoutingTemplateSourceId,
            cancellationToken);
        var templateRules = template?.RoutingRules;
        if (templateRules == null || templateRules.Count == 0)
        {
            return;
        }

        var existing = await _repository.GetPlaylistWatchPreferenceAsync(source, sourceId, cancellationToken);
        var applicableRules = FilterGlobalRoutingRulesForPreference(templateRules, existing);
        if (applicableRules == null || applicableRules.Count == 0)
        {
            return;
        }

        await UpsertWatchPreferenceRulesAsync(
            source,
            sourceId,
            applicableRules,
            ignoreRules: null,
            cancellationToken,
            replaceRoutingRules: true);
    }

    private static List<PlaylistTrackRoutingRule>? FilterGlobalRoutingRulesForPreference(
        IReadOnlyList<PlaylistTrackRoutingRule>? rules,
        PlaylistWatchPreferenceDto? preference)
    {
        if (rules == null || rules.Count == 0)
        {
            return null;
        }

        var configuredDestinationFolderIds = new HashSet<long>();
        if (preference?.DestinationFolderId is long destinationFolderId && destinationFolderId > 0)
        {
            configuredDestinationFolderIds.Add(destinationFolderId);
        }

        if (preference?.AtmosDestinationFolderId is long atmosDestinationFolderId && atmosDestinationFolderId > 0)
        {
            configuredDestinationFolderIds.Add(atmosDestinationFolderId);
        }

        var filtered = rules
            .Where(rule => !configuredDestinationFolderIds.Contains(rule.DestinationFolderId))
            .Select((rule, index) => rule with { Order = index })
            .ToList();

        return filtered.Count == 0 ? null : filtered;
    }

    [HttpGet("{source}/{sourceId}/ignore-rules")]
    public async Task<IActionResult> GetIgnoreRules(string source, string sourceId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        var pref = await _repository.GetPlaylistWatchPreferenceAsync(normalizedSource, sourceId, cancellationToken);
        return Ok(pref?.IgnoreRules ?? Array.Empty<PlaylistTrackBlockRule>());
    }

    [HttpPost("{source}/{sourceId}/ignore-rules")]
    public async Task<IActionResult> SaveIgnoreRules(string source, string sourceId, [FromBody] List<PlaylistTrackBlockRule> rules, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        // The preference write refuses an empty key with an ArgumentException; validate here
        // so a malformed route is a client error instead of a 500.
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(sourceId))
        {
            return BadRequest("Playlist source and id are required.");
        }

        var normalizedRules = WatchlistPreferenceNormalizer.BlockRules(rules);
        await UpsertWatchPreferenceRulesAsync(source, sourceId, routingRules: null, normalizedRules, cancellationToken);

        return Ok(new { saved = normalizedRules?.Count ?? 0 });
    }

    [HttpGet("{source}/{sourceId}/tracks")]
    public async Task<IActionResult> GetTrackCandidates(string source, string sourceId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return BadRequest("Playlist source id is required.");
        }

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        var normalizedSourceId = sourceId.Trim();
        var playlist = await FindWatchlistItemAsync(normalizedSource, normalizedSourceId, cancellationToken);
        // The monitored row owns the stored spelling; the candidate cache and ledger rows
        // were written under it, so reading them with the request's casing would miss.
        var lookupSource = playlist?.Source ?? normalizedSource;
        var lookupSourceId = playlist?.SourceId ?? normalizedSourceId;
        var candidates = await _playlistWatchReconciler.GetCachedPlaylistTrackCandidatesAsync(
            lookupSource,
            lookupSourceId,
            cancellationToken);
        if (playlist == null)
        {
            return Ok(candidates);
        }

        var persistedStatuses = await _repository.GetPlaylistWatchTrackStatusesAsync(lookupSource, lookupSourceId, cancellationToken);
        var connectedTargets = await _playlistSyncService.GetConfiguredTargetServicesAsync(cancellationToken);
        persistedStatuses = persistedStatuses.Select(status => ApplyConnectedTargetStatus(status, connectedTargets)).ToList();
        var statusByTrackId = persistedStatuses
            .Where(static item => !string.IsNullOrWhiteSpace(item.TrackSourceId))
            .GroupBy(static item => item.TrackSourceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static group => group.Key,
                static group => group.OrderByDescending(item => item.UpdatedAt).First(),
                StringComparer.OrdinalIgnoreCase);
        var ignoredTrackIds = await _repository.GetPlaylistWatchIgnoredTrackIdsAsync(lookupSource, lookupSourceId, cancellationToken);
        var claims = await _repository.GetPlaylistWatchDownloadClaimsForPlaylistAsync(lookupSource, lookupSourceId, status: null, cancellationToken);
        var claimsByTrackId = claims
            .Where(static item => !string.IsNullOrWhiteSpace(item.TrackSourceId))
            .GroupBy(static item => item.TrackSourceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.ToList(), StringComparer.OrdinalIgnoreCase);
        // Only the claimed queue rows are needed to resolve each track's live state;
        // loading the whole queue here scales with every download ever made.
        var claimedQueueUuids = claims
            .Select(static claim => claim.QueueUuid)
            .Where(static uuid => !string.IsNullOrWhiteSpace(uuid))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var queueStatesByUuid = await WatchlistPerformanceMeasurement.TimeAsync(
            "queue_lookup",
            () => _queueRepository.GetWatchlistQueueStatesAsync(claimedQueueUuids, cancellationToken));

        return Ok(candidates.Select(candidate =>
        {
            var trackSourceId = candidate.TrackSourceId ?? string.Empty;
            statusByTrackId.TryGetValue(trackSourceId, out var persistedStatus);
            claimsByTrackId.TryGetValue(trackSourceId, out var trackClaims);
            var queueTask = ResolveCurrentQueueTask(
                trackClaims,
                queueStatesByUuid);
            var locationStatus = ResolvePlaylistTrackLocationStatus(
                ignoredTrackIds.Contains(trackSourceId),
                persistedStatus,
                queueTask?.Status);
            return new
            {
                candidate.TrackSourceId,
                candidate.Isrc,
                candidate.Title,
                candidate.Artist,
                candidate.Album,
                candidate.ReleaseYear,
                candidate.Explicit,
                candidate.Genres,
                candidate.DurationMs,
                candidate.DeezerId,
                candidate.MappingStatus,
                candidate.MappingError,
                Resolvable = PlaylistCandidateContract.IsResolvable(normalizedSource, candidate),
                LocationStatus = locationStatus.Status,
                LocationStatusLabel = locationStatus.Label,
                LocationStatusDetail = locationStatus.Detail,
                InLocalLibrary = persistedStatus?.LocalTrackId.HasValue == true,
                InTargetServer = string.Equals(
                    persistedStatus?.SyncStatus,
                    "playlist_synced",
                    StringComparison.OrdinalIgnoreCase),
                TargetService = persistedStatus?.TargetService ?? string.Empty,
                SyncedTargetServices = persistedStatus?.SyncedTargetServices ?? string.Empty,
                MissingTargetServices = persistedStatus?.MissingTargetServices ?? string.Empty,
                TargetItemId = persistedStatus?.TargetItemId ?? string.Empty,
                IdentityStatus = persistedStatus?.IdentityStatus ?? string.Empty,
                RedirectTrackSourceId = persistedStatus?.RedirectTrackSourceId ?? string.Empty,
                RedirectReason = persistedStatus?.RedirectReason ?? string.Empty,
                WatchStatus = queueTask?.Status ?? string.Empty
            };
        }).ToList());
    }

    internal static PlaylistWatchTrackStatusDto ApplyConnectedTargetStatus(
        PlaylistWatchTrackStatusDto status, IReadOnlyList<string> connectedTargets)
    {
        string Filter(string? value) => string.Join(", ", (value ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(target => connectedTargets.Contains(target, StringComparer.OrdinalIgnoreCase)));
        var synced = Filter(status.SyncedTargetServices);
        var missing = Filter(status.MissingTargetServices);
        return status with
        {
            TargetService = Filter(status.TargetService),
            SyncedTargetServices = synced,
            MissingTargetServices = missing,
            SyncStatus = missing.Length == 0
                ? (synced.Length > 0
                    ? "playlist_synced"
                    : status.SyncStatus is "playlist_synced" or "pending" ? null : status.SyncStatus)
                : status.SyncStatus
        };
    }

    internal static PlaylistTrackLocationStatus ResolvePlaylistTrackLocationStatus(
        bool ignored,
        PlaylistWatchTrackStatusDto? persistedStatus,
        string? liveQueueStatus)
    {
        if (ignored)
        {
            return new PlaylistTrackLocationStatus("blocked", "Blocked", "Ignored or blocked by monitored playlist rules.");
        }

        var queueStatus = NormalizeStatusText(liveQueueStatus);
        var queueState = ResolveQueueLocationStatus(queueStatus);
        if (queueState != null && IsActiveQueueStatus(queueStatus))
        {
            return queueState;
        }

        var persistedState = ResolveCachedTrackLocationStatus(persistedStatus);
        if (persistedState.Status != "missing")
        {
            return persistedState;
        }

        return queueState ?? persistedState;
    }

    private static bool IsActiveQueueStatus(string status)
        => status is "queued" or "inqueue" or "pending" or "running" or "downloading" or "paused" or "retrying";

    private static string NormalizeStatusText(string? status)
        => string.IsNullOrWhiteSpace(status) ? string.Empty : status.Trim().ToLowerInvariant();

    private static WatchlistQueueState? ResolveCurrentQueueTask(
        IReadOnlyList<PlaylistWatchDownloadClaimDto>? claims,
        IReadOnlyDictionary<string, WatchlistQueueState> queueStatesByUuid)
    {
        var claimedTasks = claims?
            .Select(claim => queueStatesByUuid.GetValueOrDefault(claim.QueueUuid))
            .Where(static task => task != null)
            .Cast<WatchlistQueueState>()
            .ToList();
        return (claimedTasks ?? [])
            .Where(static task => ResolveQueueLocationStatus(NormalizeStatusText(task.Status)) != null)
            .OrderBy(static task => QueueStatusPriority(task.Status))
            .ThenByDescending(static task => task.UpdatedAt)
            .FirstOrDefault();
    }

    private static int QueueStatusPriority(string? status)
        => NormalizeStatusText(status) switch
        {
            "running" or "downloading" => 0,
            "queued" or "inqueue" or "pending" or "paused" or "retrying" => 1,
            "failed" or "canceled" or "cancelled" => 2,
            _ => 3
        };

    private static PlaylistTrackLocationStatus? ResolveQueueLocationStatus(string? status)
    {
        return status switch
        {
            "queued" or "inqueue" or "pending" => new PlaylistTrackLocationStatus("queued", "Queued", "Waiting in the download queue."),
            "running" or "downloading" => new PlaylistTrackLocationStatus("downloading", "Downloading", "Currently downloading."),
            "paused" => new PlaylistTrackLocationStatus("paused", "Paused", "Queued download is paused."),
            "retrying" => new PlaylistTrackLocationStatus("retrying", "Retrying", "Queued download is waiting for retry."),
            "failed" => new PlaylistTrackLocationStatus("failed", "Failed", "Queued download failed."),
            "canceled" or "cancelled" => new PlaylistTrackLocationStatus("cancelled", "Cancelled", "Queued download was cancelled."),
            _ => null
        };
    }

    internal sealed record PlaylistTrackLocationStatus(
        string Status,
        string Label,
        string Detail);

    private static PlaylistTrackLocationStatus ResolveCachedTrackLocationStatus(PlaylistWatchTrackStatusDto? status)
    {
        var syncStatus = NormalizeStatusText(status?.SyncStatus);
        var identityStatus = NormalizeStatusText(status?.IdentityStatus);
        if (identityStatus == "review" || syncStatus == "review")
        {
            return new PlaylistTrackLocationStatus(
                "review",
                "Review",
                status?.IdentityReason ?? "Downloaded audio identity requires review.");
        }

        if (syncStatus == "playlist_synced")
        {
            return identityStatus == "redirected"
                ? new PlaylistTrackLocationStatus(
                    "redirected",
                    "Redirected",
                    status?.RedirectReason ?? "A verified equivalent track was synced.")
                : new PlaylistTrackLocationStatus(
                    "synced",
                    "Synced",
                    $"Verified in {status?.TargetService ?? "the target server"} playlist.");
        }

        // Same State-column design on every platform: a file that has not downloaded
        // (missing, or a stale failed/canceled watch status with no live queue claim)
        // renders blank. Only downloaded/synced/library and the explicit play states
        // (review, unmapped, mapping_retry, unavailable, live queue states) get a pill.
        if ((syncStatus is "missing" or "failed" or "canceled" or "cancelled")
            && status?.LocalTrackId.HasValue != true
            && NormalizeStatusText(status?.Status) != "downloaded")
        {
            return new PlaylistTrackLocationStatus(
                "missing",
                "Missing",
                "Not downloaded and not currently queued.");
        }

        if (syncStatus == "unmapped")
        {
            return new PlaylistTrackLocationStatus(
                "unmapped",
                "Unmapped",
                "Not available on Spotify, Deezer, Apple Music, Qobuz, Tidal or Amazon. This track cannot be downloaded.");
        }

        if (status?.LocalTrackId.HasValue == true)
        {
            return new PlaylistTrackLocationStatus(
                "library",
                "In Library",
                "Available in the local library.");
        }

        if (syncStatus == "mapping_retry")
        {
            return new PlaylistTrackLocationStatus(
                "mapping_retry",
                "Mapping retry",
                status?.IdentityReason ?? "Waiting for a Deezer mapping before this track can be queued.");
        }

        var normalized = NormalizeStatusText(status?.Status);
        if (normalized == "downloaded")
        {
            return new PlaylistTrackLocationStatus(
                "downloaded",
                "Downloaded",
                "Downloaded and waiting for enrichment/final library verification.");
        }

        if (normalized is "completed" or "complete")
        {
            if (status?.LocalTrackId.HasValue != true)
            {
                return new PlaylistTrackLocationStatus(
                    "missing",
                    "Missing",
                    "Not present in the indexed library.");
            }

            return new PlaylistTrackLocationStatus(
                "library",
                "In Library",
                "Available locally but not yet verified in the target playlist.");
        }

        if (normalized == "unavailable")
        {
            var detail = status?.UnavailableNextRecheckUtc is { } nextRecheck
                ? $"Unavailable from enabled sources. Recheck after {nextRecheck.ToLocalTime():g}."
                : "Unavailable from enabled sources. Availability recheck scheduled.";
            return new PlaylistTrackLocationStatus("unavailable", "Unavailable", detail);
        }

        var queueState = ResolveQueueLocationStatus(normalized);
        if (queueState != null && normalized is "failed" or "canceled" or "cancelled")
        {
            return queueState;
        }

        return new PlaylistTrackLocationStatus("missing", "Missing", "Not downloaded and not currently queued.");
    }

    public sealed record PlaylistWatchIgnoreRequest(string TrackSourceId, string? Isrc);

    [HttpGet("{source}/{sourceId}/ignore")]
    public async Task<IActionResult> GetIgnoreList(string source, string sourceId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        var ignored = await _repository.GetPlaylistWatchIgnoredTrackIdsAsync(normalizedSource, sourceId, cancellationToken);
        return Ok(ignored);
    }

    [HttpGet("blocked-track-details")]
    public async Task<IActionResult> GetBlockedTrackDetails(CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var ignoredTracks = await _repository.GetPlaylistWatchIgnoredTracksAsync(cancellationToken);
        var rows = await _playlistWatchReconciler.GetBlockedTrackDetailsAsync(ignoredTracks, cancellationToken);
        return Ok(rows);
    }

    [HttpGet("{source}/{sourceId}/ignore-details")]
    public async Task<IActionResult> GetIgnoreListDetails(string source, string sourceId, CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        var ignored = await _repository.GetPlaylistWatchIgnoredTrackIdsAsync(normalizedSource, sourceId, cancellationToken);
        if (ignored.Count == 0)
        {
            return Ok(Array.Empty<object>());
        }

        var candidates = (await _playlistWatchReconciler.GetCachedPlaylistTrackCandidatesAsync(
                normalizedSource,
                sourceId,
                cancellationToken))
            .ToDictionary(candidate => candidate.TrackSourceId, StringComparer.OrdinalIgnoreCase);

        var rows = ignored.Select(trackSourceId =>
        {
            candidates.TryGetValue(trackSourceId, out var candidate);
            return new
            {
                trackSourceId,
                title = string.IsNullOrWhiteSpace(candidate?.Title) ? trackSourceId : candidate.Title,
                artist = candidate?.Artist ?? string.Empty,
                album = candidate?.Album ?? string.Empty,
                isrc = candidate?.Isrc ?? string.Empty
            };
        }).ToList();
        return Ok(rows);
    }

    [HttpPost("{source}/{sourceId}/ignore")]
    public async Task<IActionResult> AddIgnore(string source, string sourceId, [FromBody] PlaylistWatchIgnoreRequest request, CancellationToken cancellationToken)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.TrackSourceId))
        {
            return BadRequest("TrackSourceId is required.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        await _repository.AddPlaylistWatchIgnoredTracksAsync(
            normalizedSource,
            sourceId,
            new List<PlaylistWatchIgnoreInsert> { new(request.TrackSourceId, request.Isrc) },
            cancellationToken);

        // Scheduling state: this membership becomes ineligible for future admission,
        // including an entry that already sits in the missing ledger. The write is
        // per membership, so a shared missing record is never rewritten for others.
        await _repository.UpdatePlaylistWatchTrackStatusAsync(
            normalizedSource,
            sourceId,
            request.TrackSourceId.Trim(),
            "blocked",
            cancellationToken);

        // Queued work owned solely by this membership is cancelled through the
        // existing cancellation path; shared work keeps running for its other owners.
        await CancelQueuedWorkIgnoredByMembershipAsync(
            normalizedSource,
            sourceId,
            request.TrackSourceId.Trim(),
            cancellationToken);

        return Ok(new { added = 1 });
    }

    private async Task CancelQueuedWorkIgnoredByMembershipAsync(
        string source,
        string sourceId,
        string trackSourceId,
        CancellationToken cancellationToken)
    {
        var claims = await _repository.GetPlaylistWatchDownloadClaimsForPlaylistAsync(
            source, sourceId, "pending", cancellationToken);
        foreach (var claim in claims.Where(item =>
                     string.Equals(item.TrackSourceId, trackSourceId, StringComparison.OrdinalIgnoreCase)))
        {
            var sameQueueClaims = await _repository.GetPlaylistWatchDownloadClaimsAsync(
                claim.QueueUuid, "pending", cancellationToken);
            var soleOwner = sameQueueClaims.All(other =>
                string.Equals(other.TrackSourceId, trackSourceId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(other.Source, claim.Source, StringComparison.OrdinalIgnoreCase)
                && string.Equals(other.SourceId, claim.SourceId, StringComparison.OrdinalIgnoreCase));
            if (soleOwner)
            {
                if (_queueApp is not null)
                {
                    await _queueApp.CancelDownloadAsync(claim.QueueUuid);
                }

                await _repository.UpdatePlaylistWatchDownloadClaimStatusAsync(
                    claim.QueueUuid, claim.Source, claim.SourceId, claim.TrackSourceId,
                    "cancelled", cancellationToken);
            }
            else
            {
                // Another legitimate owner needs the file: release only this
                // membership's claim, leaving the shared missing record intact.
                await _repository.ReleasePlaylistWatchDownloadClaimAsync(
                    claim.QueueUuid, claim.Source, claim.SourceId, claim.TrackSourceId,
                    cancellationToken);
            }
        }
    }

    [HttpDelete("{source}/{sourceId}/ignore/{trackSourceId}")]
    public async Task<IActionResult> RemoveIgnore(string source, string sourceId, string trackSourceId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(trackSourceId))
        {
            return BadRequest("TrackSourceId is required.");
        }

        if (!_repository.IsConfigured)
        {
            return DatabaseNotConfigured();
        }

        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        var removed = await _repository.RemovePlaylistWatchIgnoredTrackAsync(normalizedSource, sourceId, trackSourceId, cancellationToken);
        if (removed)
        {
            // Eligibility is restored by the existing reconciliation process, subject
            // to any remaining blocks (global blocklist, unavailable windows).
            if (_watchlistCoordinator is not null)
            {
                await _watchlistCoordinator.TriggerPlaylistOnceAsync(
                    normalizedSource, sourceId, cancellationToken);
            }
        }

        return Ok(new { removed });
    }

    private ObjectResult DatabaseNotConfigured()
    {
        return StatusCode(503, new { error = "Library DB not configured." });
    }

    private async Task<PlaylistWatchlistDto?> FindWatchlistItemAsync(string source, string sourceId, CancellationToken cancellationToken)
    {
        // One indexed row instead of materializing the whole watchlist for every lookup.
        var item = await _repository.GetPlaylistWatchlistEntryAsync(source, sourceId, cancellationToken);
        if (item != null || string.IsNullOrWhiteSpace(sourceId))
        {
            return item;
        }

        // Stored ids keep the spelling they were added with; a caller that differs only by
        // case still addresses the same playlist instead of getting a spurious 404.
        return await _repository.GetPlaylistWatchlistEntryAsync(
            source, sourceId, cancellationToken, ignoreSourceIdCase: true);
    }

    private async Task<PlaylistSyncResult?> SyncArtworkForWatchlistItemAsync(
        PlaylistWatchlistDto item,
        CancellationToken cancellationToken)
    {
        var preference = await _repository.GetPlaylistWatchPreferenceAsync(
            WatchlistPreferenceNormalizer.PlaylistSource(item.Source),
            item.SourceId,
            cancellationToken);
        return await _playlistSyncService.SyncPlaylistArtworkOnlyAsync(
            item,
            preference,
            cancellationToken);
    }

    private async Task UpsertWatchPreferenceRulesAsync(
        string source,
        string sourceId,
        IReadOnlyList<PlaylistTrackRoutingRule>? routingRules,
        IReadOnlyList<PlaylistTrackBlockRule>? ignoreRules,
        CancellationToken cancellationToken,
        bool replaceRoutingRules = false)
    {
        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        var existing = await _repository.GetPlaylistWatchPreferenceAsync(normalizedSource, sourceId, cancellationToken);
        var normalizedArtwork = NormalizeArtworkPreference(
            existing?.ReuseSavedArtwork ?? false);
        await _repository.UpsertPlaylistWatchPreferenceAsync(
            new LibraryRepository.PlaylistWatchPreferenceUpsertInput(
                normalizedSource,
                sourceId,
                existing?.DestinationFolderId,
                existing?.Service,
                existing?.SyncTargets,
                existing?.PreferredEngine,
                existing?.DownloadEngineOrder,
                existing?.DownloadVariantMode,
                existing?.SyncMode,
                normalizedArtwork.UpdateArtwork,
                normalizedArtwork.ReuseSavedArtwork,
                replaceRoutingRules ? routingRules : routingRules ?? existing?.RoutingRules,
                ignoreRules ?? existing?.IgnoreRules,
                existing?.AtmosDestinationFolderId),
            cancellationToken);
    }

    private static DownloadEngineOrderSettings NormalizePlaylistDownloadEngineOrder(DownloadEngineOrderSettings? configured)
    {
        var normalized = DownloadSourceOrder.NormalizeDownloadEngineOrderSettings(configured);
        normalized.Enabled = true;
        return normalized;
    }

    /// <summary>
    /// True while the coordinator is actively processing this playlist. The scheduler row is
    /// the durable projection of the coordinator's current item, so it is the only gate a
    /// controller can read without owning the coordinator's in-process lock.
    /// </summary>
    /// <remarks>
    /// Residual TOCTOU: the read and the reset that follows are not atomic, so a run that
    /// starts between them can still write state after the reset. The run's own snapshot
    /// reconciliation is idempotent and a later reset repairs the result, so the check is a
    /// race-narrowing guard rather than a mutual exclusion primitive.
    /// </remarks>
    private async Task<bool> IsPlaylistRunActiveAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
    {
        var scheduler = await _repository.GetWatchlistSchedulerStateAsync(PlaylistWatchType, cancellationToken);
        if (scheduler is null || string.IsNullOrWhiteSpace(scheduler.ActiveSourceId))
        {
            return false;
        }

        return string.Equals(
                   WatchlistPreferenceNormalizer.PlaylistSource(scheduler.ActiveSource),
                   WatchlistPreferenceNormalizer.PlaylistSource(source),
                   StringComparison.OrdinalIgnoreCase)
               && string.Equals(
                   scheduler.ActiveSourceId.Trim(),
                   sourceId.Trim(),
                   StringComparison.OrdinalIgnoreCase);
    }

    private async Task ResetPlaylistPersistentStateAsync(
        string source,
        string sourceId,
        CancellationToken cancellationToken)
    {
        var normalizedSource = WatchlistPreferenceNormalizer.PlaylistSource(source);
        await _playlistWatchReconciler.UpdatePlaylistStateAsync(
            normalizedSource,
            sourceId,
            trackCount: null,
            snapshotId: null,
            state: WatchlistPlaylistState.Pending,
            lastRunMessage: "Manual runtime reset.",
            nextAttemptUtc: null,
            consecutiveFailures: 0,
            cancellationToken,
            touchLastChecked: false);
        await _repository.ClearPlaylistWatchTargetSyncStateAsync(normalizedSource, sourceId, cancellationToken);
    }

    private static (bool UpdateArtwork, bool ReuseSavedArtwork) NormalizeArtworkPreference(bool reuseSavedArtwork)
    {
        if (reuseSavedArtwork)
        {
            return (false, true);
        }

        // Keep exactly one option selected when reuse is not selected.
        return (true, false);
    }

    private async Task<HashSet<long>> GetValidFolderIdsAsync(CancellationToken cancellationToken)
        => await WatchlistDestinationFolderResolver.GetValidFolderIdsAsync(_profileResolutionService, cancellationToken);

    private static string? ValidatePlaylistPreferenceRequest(
        PlaylistWatchPreferenceRequest request,
        HashSet<long> validFolderIds)
    {
        if (request is null)
        {
            return "Playlist preference request is required.";
        }

        if (string.IsNullOrWhiteSpace(request.Source) || string.IsNullOrWhiteSpace(request.SourceId))
        {
            return "Playlist source and id are required.";
        }

        if (request.FolderId.IsSpecified
            && request.FolderId.Value is long folderId
            && !validFolderIds.Contains(folderId))
        {
            return "Destination folder was not found or is disabled.";
        }

        if (request.AtmosFolderId.IsSpecified
            && request.AtmosFolderId.Value is long atmosFolderId
            && !validFolderIds.Contains(atmosFolderId))
        {
            return "Atmos destination folder was not found or is disabled.";
        }

        var routingRules = WatchlistPreferenceNormalizer.RoutingRules(request.RoutingRules);
        if (routingRules?.Any(rule => !validFolderIds.Contains(rule.DestinationFolderId)) == true)
        {
            return "Routing destination folder was not found or is disabled.";
        }

        // A non-null unknown value is a typo, not a request to clear: the normalizers map
        // unknown text to null, which would silently erase the stored choice. Explicit
        // JSON null stays a clear and is not rejected here.
        if (request.DownloadVariantMode.IsSpecified
            && !string.IsNullOrWhiteSpace(request.DownloadVariantMode.Value)
            && WatchlistPreferenceNormalizer.DownloadVariantMode(request.DownloadVariantMode.Value) is null)
        {
            return $"'{request.DownloadVariantMode.Value.Trim()}' is not a download variant mode this app offers.";
        }

        if (request.SyncMode.IsSpecified
            && !string.IsNullOrWhiteSpace(request.SyncMode.Value)
            && WatchlistPreferenceNormalizer.SyncMode(request.SyncMode.Value) is null)
        {
            return $"'{request.SyncMode.Value.Trim()}' is not a sync mode this app offers.";
        }

        var requestedEngine = request.PreferredEngine.Value;
        if (request.PreferredEngine.IsSpecified
            && !string.IsNullOrWhiteSpace(requestedEngine)
            && !DownloadSourceCatalog.IsSourcePolicy(requestedEngine))
        {
            return $"'{requestedEngine.Trim()}' is not a download engine this app offers.";
        }

        var preferredEngine = WatchlistPreferenceNormalizer.PreferredEngine(requestedEngine);
        if (request.DownloadEngineOrder != null
            && !string.Equals(preferredEngine, DownloadSourceCatalog.Custom, StringComparison.Ordinal))
        {
            // An order only has meaning with the Custom engine; accepting it silently would
            // either drop it or leave an order no engine selection can display. Playlist
            // saves stay strict: the engine must accompany the order in the same request
            // (the artist patch endpoint instead falls back to its stored row).
            return "A custom download source order requires the Custom engine.";
        }

        if (string.Equals(preferredEngine, DownloadSourceCatalog.Custom, StringComparison.Ordinal)
            && request.DownloadEngineOrder is { } order)
        {
            // Validate a copy with the order enabled: the stored order is always enabled,
            // and flipping the flag on the request object would mutate the caller's input.
            var validationOrder = new DownloadEngineOrderSettings
            {
                Enabled = true,
                Engines = order.Engines
            };
            var orderValidation = DownloadSourceOrder.ValidateDownloadEngineOrderSettings(validationOrder);
            if (!orderValidation.IsValid)
            {
                return orderValidation.Error ?? "Custom download source order is invalid.";
            }
        }

        return null;
    }

    private static IReadOnlyList<string> NormalizePlaylistSyncTargets(
        IReadOnlyList<string>? requestedTargets,
        string? requestedService,
        PlaylistWatchPreferenceDto? existing)
    {
        // A provided list is authoritative, including an explicitly empty one (sync
        // off). Only an omitted list falls back to the legacy single-service field.
        var candidates = requestedTargets is not null
            ? requestedTargets
            : BuildLegacyPlaylistSyncTargetCandidates(requestedService, existing);
        var normalized = new List<string>(3);
        foreach (var candidate in candidates)
        {
            var service = WatchlistPreferenceNormalizer.IncomingText(candidate);
            if (string.IsNullOrWhiteSpace(service)
                || string.Equals(service, "none", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains(service, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(service, "plex", StringComparison.OrdinalIgnoreCase)
                || string.Equals(service, "jellyfin", StringComparison.OrdinalIgnoreCase)
                || string.Equals(service, "navidrome", StringComparison.OrdinalIgnoreCase))
            {
                normalized.Add(service);
            }
        }

        return normalized;
    }

    private static IReadOnlyList<string> BuildLegacyPlaylistSyncTargetCandidates(
        string? requestedService,
        PlaylistWatchPreferenceDto? existing)
    {
        if (!string.IsNullOrWhiteSpace(requestedService))
        {
            return [requestedService];
        }

        if (existing?.SyncTargets is { Count: > 0 })
        {
            return existing.SyncTargets;
        }

        if (!string.IsNullOrWhiteSpace(existing?.Service))
        {
            return [existing.Service];
        }

        return ["plex"];
    }

}
