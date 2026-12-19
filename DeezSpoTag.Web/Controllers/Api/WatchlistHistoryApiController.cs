using DeezSpoTag.Services.Library;
using Microsoft.AspNetCore.Mvc;

namespace DeezSpoTag.Web.Controllers.Api;

public partial class WatchlistApiController
{
    [HttpGet("~/api/history/watchlist")]
    public async Task<IActionResult> GetHistory(
        [FromQuery] int? limit,
        [FromQuery] int? offset,
        [FromQuery] long? sinceId,
        [FromQuery] string? source,
        [FromQuery] string? sourceId,
        [FromQuery] string? status,
        [FromQuery] string? fromUtc,
        [FromQuery] string? toUtc,
        [FromQuery] string? playlist,
        CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return StatusCode(503, new { error = "Library DB not configured." });
        }

        var cappedLimit = Math.Clamp(limit ?? 50, 1, 200);
        var safeOffset = Math.Max(offset ?? 0, 0);
        var safeSinceId = Math.Max(sinceId ?? 0, 0);

        if (!TryParseHistoryDate(fromUtc, out var from)
            || !TryParseHistoryDate(toUtc, out var to))
        {
            return BadRequest(new { error = "fromUtc and toUtc must be valid ISO-8601 dates." });
        }

        if (safeSinceId > 0)
        {
            // Incremental updates obey the same filters as the paged query; otherwise a
            // realtime event from another source/outcome/date would enter a filtered view.
            var changedEntries = await _repository.GetWatchlistHistorySinceAsync(
                safeSinceId, cappedLimit, cancellationToken, source, sourceId, status, from, to, playlist);
            var changedTotal = await _repository.GetWatchlistHistoryCountAsync(
                cancellationToken, source, sourceId, status, from, to, playlist);
            return Ok(new { entries = changedEntries, total = changedTotal, limit = cappedLimit, offset = 0, sinceId = safeSinceId });
        }
        var entries = await _repository.GetWatchlistHistoryAsync(
            cappedLimit, safeOffset, cancellationToken, source, sourceId, status, from, to, playlist);
        var total = await _repository.GetWatchlistHistoryCountAsync(cancellationToken, source, sourceId, status, from, to, playlist);
        return Ok(new { entries, total, limit = cappedLimit, offset = safeOffset });
    }

    [HttpGet("~/api/history/watchlist/runs")]
    public async Task<IActionResult> GetPlaylistWatchCheckRuns(
        [FromQuery] int? limit,
        [FromQuery] int? offset,
        [FromQuery] string? source,
        [FromQuery] string? sourceId,
        [FromQuery] string? status,
        [FromQuery] string? fromUtc,
        [FromQuery] string? toUtc,
        [FromQuery] string? playlist,
        CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return StatusCode(503, new { error = "Library DB not configured." });
        }

        var cappedLimit = Math.Clamp(limit ?? 50, 1, 200);
        var safeOffset = Math.Max(offset ?? 0, 0);
        if (!TryParseHistoryDate(fromUtc, out var from)
            || !TryParseHistoryDate(toUtc, out var to))
        {
            return BadRequest(new { error = "fromUtc and toUtc must be valid ISO-8601 dates." });
        }
        var entries = await _repository.GetPlaylistWatchCheckRunsAsync(
            cappedLimit, safeOffset, cancellationToken, source, sourceId, status, from, to, playlist);
        var total = await _repository.GetPlaylistWatchCheckRunCountAsync(cancellationToken, source, sourceId, status, from, to, playlist);
        return Ok(new { entries, total, limit = cappedLimit, offset = safeOffset });
    }

    [HttpGet("~/api/history/watchlist/runs/{runId:long}")]
    public async Task<IActionResult> GetPlaylistWatchCheckRun(
        long runId,
        [FromQuery] int? limit,
        [FromQuery] int? offset,
        [FromQuery] string? category,
        CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return StatusCode(503, new { error = "Library DB not configured." });
        }

        var run = await _repository.GetPlaylistWatchCheckRunAsync(runId, cancellationToken);
        if (run is null)
        {
            return NotFound(new { error = "Watchlist check run not found." });
        }

        var cappedLimit = Math.Clamp(limit ?? 200, 1, 500);
        var safeOffset = Math.Max(offset ?? 0, 0);
        var tracks = await _repository.GetPlaylistWatchCheckTrackEventsAsync(
            runId, cappedLimit, safeOffset, category, cancellationToken);
        var totalTracks = await _repository.GetPlaylistWatchCheckTrackEventCountAsync(runId, category, cancellationToken);
        var currentDelivery = await _repository.GetPlaylistWatchCurrentDeliveryAsync(run.Source, run.SourceId, cancellationToken);
        return Ok(new
        {
            run,
            tracks,
            totalTracks,
            currentDelivery,
            limit = cappedLimit,
            offset = safeOffset
        });
    }

    [HttpGet("~/api/history/watchlist/runs/{runId:long}/tracks")]
    public async Task<IActionResult> GetPlaylistWatchCheckRunTracks(
        long runId,
        [FromQuery] int? limit,
        [FromQuery] int? offset,
        [FromQuery] string? category,
        CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return StatusCode(503, new { error = "Library DB not configured." });
        }

        var run = await _repository.GetPlaylistWatchCheckRunAsync(runId, cancellationToken);
        if (run is null)
        {
            return NotFound(new { error = "Watchlist check run not found." });
        }

        var cappedLimit = Math.Clamp(limit ?? 200, 1, 500);
        var safeOffset = Math.Max(offset ?? 0, 0);
        var tracks = await _repository.GetPlaylistWatchCheckTrackEventsAsync(
            runId, cappedLimit, safeOffset, category, cancellationToken);
        var total = await _repository.GetPlaylistWatchCheckTrackEventCountAsync(runId, category, cancellationToken);
        return Ok(new { entries = tracks, total, limit = cappedLimit, offset = safeOffset });
    }

    [HttpGet("~/api/history/watchlist/current-delivery")]
    public async Task<IActionResult> GetPlaylistWatchCurrentDelivery(
        [FromQuery] string? source,
        [FromQuery] string? sourceId,
        CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return StatusCode(503, new { error = "Library DB not configured." });
        }

        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(sourceId))
        {
            return BadRequest(new { error = "source and sourceId are required." });
        }

        var delivery = await _repository.GetPlaylistWatchCurrentDeliveryAsync(source, sourceId, cancellationToken);
        return delivery is null
            ? NotFound(new { error = "Playlist delivery state not found." })
            : Ok(delivery);
    }

    private static bool TryParseHistoryDate(string? value, out DateTimeOffset? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (!DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var result))
        {
            return false;
        }

        parsed = result;
        return true;
    }
}
