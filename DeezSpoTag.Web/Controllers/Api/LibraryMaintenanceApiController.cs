using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.ArtistLocation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;

namespace DeezSpoTag.Web.Controllers.Api;

[ApiController]
[Route("api/library/maintenance")]
[Authorize]
[Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryToken]
public class LibraryMaintenanceApiController : ControllerBase
{
    private readonly LibraryRepository _repository;
    private readonly LibraryConfigStore _configStore;
    private readonly ILogger<LibraryMaintenanceApiController> _logger;
    private readonly ArtistMetadataAutomationCoordinator _coordinator;
    private readonly LibraryArtistImageQueueService _artistImageQueue;
    private readonly LibrarySpotifyArtistQueueService _spotifyArtistQueue;
    private readonly SpotifyArtistService _spotifyArtists;
    private readonly MusicBrainzArtistLocationService _artistLocations;

    public LibraryMaintenanceApiController(
        LibraryRepository repository,
        LibraryConfigStore configStore,
        ILogger<LibraryMaintenanceApiController> logger,
        ArtistMetadataAutomationCoordinator coordinator,
        LibraryArtistImageQueueService artistImageQueue,
        LibrarySpotifyArtistQueueService spotifyArtistQueue,
        SpotifyArtistService spotifyArtists,
        MusicBrainzArtistLocationService artistLocations)
    {
        _repository = repository;
        _configStore = configStore;
        _logger = logger;
        _coordinator = coordinator;
        _artistImageQueue = artistImageQueue;
        _spotifyArtistQueue = spotifyArtistQueue;
        _spotifyArtists = spotifyArtists;
        _artistLocations = artistLocations;
    }

    [HttpPost("cleanup-missing")]
    public async Task<IActionResult> CleanupMissing([FromQuery] long? folderId = null, CancellationToken cancellationToken = default)
    {
        if (!_repository.IsConfigured)
        {
            return Ok(new { ok = false, reason = "library_db_not_configured", removed = 0 });
        }

        var removed = await _repository.CleanupMissingFilesAsync(folderId, cancellationToken);
        var scopeLabel = await ResolveFolderScopeLabelAsync(folderId, cancellationToken);
        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"{scopeLabel} cleanup removed {removed} missing files."));
        return Ok(new { ok = true, removed });
    }

    [HttpPost("clear")]
    public async Task<IActionResult> ClearLibrary([FromQuery] long? folderId = null, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Library clear request received.");
        if (!_repository.IsConfigured)
        {
            _logger.LogWarning("Library clear skipped because repository is not configured.");
            return Ok(new
            {
                ok = false,
                reason = "library_db_not_configured",
                artistsRemoved = 0,
                albumsRemoved = 0,
                tracksRemoved = 0
            });
        }

        // Once the user confirms a full wipe, a page reload or browser disconnect
        // must not cancel it after queue cleanup but before the database transaction.
        // Folder-scoped maintenance remains cancellable with the request.
        var clearToken = SelectClearCancellationToken(folderId, cancellationToken);
        if (!folderId.HasValue)
        {
            // Full library purge: stop and drop queued artist work first so no worker
            // can write back rows for artist ids this clear is about to delete.
            // Folder-scoped clears keep their local-only behaviour and do not touch
            // global caches or queues.
            // Never report a successful purge if stale queued work could restore it.
            await _coordinator.ClearAllArtistWorkAsync(clearToken);
            await _artistImageQueue.ClearAllAsync(clearToken);
            await _spotifyArtistQueue.ClearAllAsync(clearToken);
        }

        var result = folderId.HasValue
            ? await _repository.ClearFolderLocalContentAsync(folderId.Value, clearToken)
            : await _repository.ClearLibraryDataAsync(clearToken);
        if (!folderId.HasValue)
        {
            _spotifyArtists.ClearLibraryArtistCache();
            _artistLocations.ClearLibraryArtistCache();
        }
        var scopeLabel = await ResolveFolderScopeLabelAsync(folderId, clearToken);
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "{ScopeLabel} clear completed. artists={ArtistsRemoved}, albums={AlbumsRemoved}, tracks={TracksRemoved}",
                scopeLabel,
                result.ArtistsRemoved,
                result.AlbumsRemoved,
                result.TracksRemoved);
        }
        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"{scopeLabel} cleared (metadata only): artists={result.ArtistsRemoved}, albums={result.AlbumsRemoved}, tracks={result.TracksRemoved}."));

        return Ok(new
        {
            ok = true,
            artistsRemoved = result.ArtistsRemoved,
            albumsRemoved = result.AlbumsRemoved,
            tracksRemoved = result.TracksRemoved
        });
    }

    internal static CancellationToken SelectClearCancellationToken(long? folderId, CancellationToken requestToken)
        => folderId.HasValue ? requestToken : CancellationToken.None;

    private async Task<string> ResolveFolderScopeLabelAsync(long? folderId, CancellationToken cancellationToken)
    {
        if (!folderId.HasValue)
        {
            return "Library";
        }

        var folders = await _repository.GetFoldersAsync(cancellationToken);
        var folder = folders.FirstOrDefault(item => item.Id == folderId.Value);
        return folder is null ? $"Folder {folderId.Value}" : $"Folder {folder.DisplayName}";
    }
}
