using Microsoft.AspNetCore.Mvc;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;

namespace DeezSpoTag.Web.Controllers;
[Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryToken]

public class ArtistController : Controller
{
    private readonly ILogger<ArtistController> _logger;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly DownloadIntentService _intentService;
    private readonly LibraryRepository _libraryRepository;

    public ArtistController(
        ILogger<ArtistController> logger,
        DeezSpoTagSettingsService settingsService,
        DownloadIntentService intentService,
        LibraryRepository libraryRepository)
    {
        _logger = logger;
        _settingsService = settingsService;
        _intentService = intentService;
        _libraryRepository = libraryRepository;
    }

    public async Task<IActionResult> Index(string id, string? source = null, CancellationToken cancellationToken = default)
    {
        if (string.Equals(source, "spotify", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(id) && _libraryRepository.IsConfigured)
        {
            var localId = await _libraryRepository.GetArtistIdBySourceIdAsync("spotify", id, cancellationToken);
            if (localId.HasValue)
            {
                var identities = await _libraryRepository.GetArtistSourceIdentitiesAsync(localId.Value, "spotify", cancellationToken);
                var accepted = identities.Any(identity => identity.SourceId == id
                    && identity.VerificationState is "verified" or "user_confirmed");
                if (accepted && await _libraryRepository.GetArtistAsync(localId.Value, cancellationToken) != null)
                {
                    return Redirect($"/Library/Artist/{localId.Value}");
                }
            }
        }

        ViewData["ArtistId"] = id ?? "";
        ViewData["Source"] = source ?? "deezer";
        return View();
    }

    /// <summary>
    /// Download artist action
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Download(string id)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        try
        {
            if (string.IsNullOrEmpty(id))
            {
                return BadRequest("Artist ID is required");
            }

            var settings = _settingsService.LoadSettings();
            var preferredEngine = ManualDownloadPreferenceResolver.ResolvePreferredEngine(settings);
            var url = $"https://www.deezer.com/artist/{id}";
            var intent = new DownloadIntent
            {
                SourceService = "deezer",
                SourceUrl = url,
                PreferredEngine = preferredEngine,
                ContentType = "music"
            };
            var result = await _intentService.EnqueueManualAsync(intent, CancellationToken.None);
            var queued = result.Queued
                .Select(static uuid => new Dictionary<string, object> { ["uuid"] = uuid })
                .ToList();
            return DeezerQueueActionResultHelper.FromQueued(this, queued);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return DeezerQueueActionResultHelper.FromError(this, _logger, ex, "Error initiating artist download: ArtistId");
        }
    }

}
