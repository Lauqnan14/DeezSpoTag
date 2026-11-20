using DeezSpoTag.Integrations.Jellyfin;
using DeezSpoTag.Integrations.Plex;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;

namespace DeezSpoTag.Web.Controllers.Api;

[ApiController]
[Route("api/media-server")]
[Authorize]
[Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryToken]
public class MediaServerScanApiController : ControllerBase
{
    private readonly PlatformAuthService _authService;
    private readonly PlexApiClient _plexApiClient;
    private readonly JellyfinApiClient _jellyfinApiClient;
    private readonly PlaylistSyncService _playlistSyncService;
    private readonly MediaServerLibraryRefreshService? _refreshService;

    public MediaServerScanApiController(
        PlatformAuthService authService,
        PlexApiClient plexApiClient,
        JellyfinApiClient jellyfinApiClient,
        PlaylistSyncService playlistSyncService,
        MediaServerLibraryRefreshService? refreshService = null)
    {
        _authService = authService;
        _plexApiClient = plexApiClient;
        _jellyfinApiClient = jellyfinApiClient;
        _playlistSyncService = playlistSyncService;
        _refreshService = refreshService;
    }

    /// <summary>
    /// The media servers that are connected right now, in the canonical Plex, Jellyfin, Navidrome
    /// order. This delegates to the same check the sync writers use, so a surface that offers these
    /// can never present a target the writers would reject as unconfigured.
    ///
    /// Callers use it to stay out of the user's way: one connected server is the only answer there
    /// is, so it needs no picking, while several leave a real choice to make.
    /// </summary>
    [HttpGet("connected-servers")]
    public async Task<IActionResult> GetConnectedServers(CancellationToken cancellationToken)
    {
        var connected = await _playlistSyncService.GetConfiguredTargetServicesAsync(cancellationToken);
        return Ok(connected
            .Where(MediaServerTargetServices.Contains)
            .Select(target => new { value = target, label = MediaServerTargetServices.Label(target) }));
    }

    public sealed record MediaServerScanRequest(
        string? Destination,
        long? DestinationFolderId = null,
        IReadOnlyList<string>? ChangedPaths = null);

    [HttpPost("scan")]
    public async Task<IActionResult> Scan(
        [FromBody] MediaServerScanRequest? request,
        CancellationToken cancellationToken)
    {
        var destination = (request?.Destination ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(destination))
        {
            return BadRequest("A destination is required. Automatic scans are destination-scoped.");
        }

        if (string.Equals(destination, "plex", StringComparison.OrdinalIgnoreCase))
        {
            if (request!.DestinationFolderId is not > 0 || request.ChangedPaths is not { Count: > 0 })
            {
                return BadRequest("A Plex scan requires a destination folder and changed paths.");
            }
            var submission = _refreshService is null
                ? null
                : await _refreshService.RequestDestinationLibraryRefreshAsync(
                    "plex", request.DestinationFolderId.Value, request.ChangedPaths, cancellationToken);
            if (submission is null || !submission.AllSucceeded)
            {
                return BadRequest("No destination-scoped Plex library matched the changed paths.");
            }
            return Ok(new { success = true, destination = "plex", refreshed = 1 });
        }

        var state = await _authService.LoadAsync();
        var plex = state.Plex;
        var jellyfin = state.Jellyfin;
        if (!HasConfiguredServer(plex?.Url, plex?.Token) && !HasConfiguredServer(jellyfin?.Url, jellyfin?.ApiKey))
        {
            return BadRequest("No media server is configured.");
        }

        var refreshed = 0;
        var messages = new List<string>();
        if (string.Equals(destination, "jellyfin", StringComparison.OrdinalIgnoreCase)
            && HasConfiguredServer(jellyfin?.Url, jellyfin?.ApiKey))
        {
            var jellyfinUrl = jellyfin!.Url!;
            var jellyfinApiKey = jellyfin.ApiKey!;
            messages.Add(await RefreshJellyfinMessageAsync(jellyfinUrl, jellyfinApiKey, cancellationToken));
        }

        if (refreshed == 0 && messages.Count == 0)
        {
            return Ok(new { success = false, refreshed = 0, message = "No libraries refreshed." });
        }

        return Ok(new { success = true, refreshed, message = string.Join(' ', messages) });
    }

    private static bool HasConfiguredServer(string? url, string? tokenOrKey)
        => !string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(tokenOrKey);

    private async Task<(int Refreshed, string Message)> RefreshPlexAsync(
        string plexUrl,
        string plexToken,
        CancellationToken cancellationToken)
    {
        var sections = await _plexApiClient.GetLibrarySectionsAsync(plexUrl, plexToken, cancellationToken);
        var musicSections = sections
            .Where(section => string.Equals(section.Type, "artist", StringComparison.OrdinalIgnoreCase))
            .Where(section => !section.Title.Contains("audiobook", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (musicSections.Count == 0)
        {
            return (0, "No music libraries found in Plex.");
        }

        var refreshed = 0;
        foreach (var section in musicSections)
        {
            refreshed += await _plexApiClient.RefreshLibraryAsync(plexUrl, plexToken, section.Key, cancellationToken) ? 1 : 0;
        }

        return (refreshed, $"Plex refresh requested for {musicSections.Count} libraries.");
    }

    private async Task<string> RefreshJellyfinMessageAsync(string jellyfinUrl, string jellyfinApiKey, CancellationToken cancellationToken)
    {
        var jellyfinOk = await _jellyfinApiClient.RefreshLibraryAsync(jellyfinUrl, jellyfinApiKey, cancellationToken);
        return jellyfinOk
            ? "Jellyfin refresh requested."
            : "Jellyfin refresh failed.";
    }
}
