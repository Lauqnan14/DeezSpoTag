using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services.DiscoverySpotlight;
using Microsoft.AspNetCore.Mvc;

namespace DeezSpoTag.Web.Controllers
{
    public class HomeController : Controller
    {
        private readonly ISettingsService _settingsService;
        private readonly DiscoverySpotlightService _discoverySpotlight;

        public HomeController(ISettingsService settingsService, DiscoverySpotlightService discoverySpotlight)
        {
            _settingsService = settingsService;
            _discoverySpotlight = discoverySpotlight;
        }

        public async Task<IActionResult> Index(CancellationToken cancellationToken)
        {
            var settings = _settingsService.LoadSettings();
            ViewData["SpotifyHomeFeedAutoRefreshEnabled"] = settings.SpotifyHomeFeedAutoRefreshEnabled;
            ViewData["SpotifyHomeFeedAutoRefreshHours"] = settings.SpotifyHomeFeedAutoRefreshHours;
            ViewData["SpotifyHomeFeedCacheEnabled"] = settings.SpotifyHomeFeedCacheEnabled;
            ViewData["DiscoverySpotlightEnabled"] = settings.DiscoverySpotlightEnabled;
            ViewData["DiscoverySpotlightAutoRotate"] = settings.DiscoverySpotlightAutoRotate;
            ViewData["DiscoverySpotlightRotationSeconds"] = Math.Clamp(settings.DiscoverySpotlightRotationSeconds, 5, 60);
            var discoveryCategories = DiscoverySpotlightService.NormalizeCategories(settings.DiscoverySpotlightCategories);
            ViewData["DiscoverySpotlightCategories"] = string.Join(",", DiscoverySpotlightCategories.PhaseOne.Where(discoveryCategories.Contains));
            // Cache-first first paint: GetAsync only serves the in-memory or
            // persisted last-good generation (already filtered to the
            // configured categories) and schedules a background rebuild when
            // due; it never waits on provider calls. The view renders this
            // candidate immediately so the hero is never blank while the
            // client script enhances it.
            var spotlight = await _discoverySpotlight.GetAsync(false, cancellationToken);
            DiscoverySpotlightService.EnsureGenerationIdentity(spotlight);
            ViewData["DiscoverySpotlightGeneration"] = spotlight.GenerationId;
            // GetAsync already returns the server's history-aware order
            // (unseen first); only prefer artwork within that order.
            ViewData["DiscoverySpotlightInitialCandidate"] = spotlight.Enabled
                ? spotlight.Candidates
                    .Where(candidate => !string.IsNullOrWhiteSpace(candidate.Title))
                    .OrderByDescending(candidate => !string.IsNullOrWhiteSpace(candidate.BackdropUrl ?? candidate.ArtworkUrl) || candidate.CollageUrls.Count > 0)
                    .FirstOrDefault()
                : null;
            return View();
        }

        public IActionResult Error()
        {
            return View();
        }

        public IActionResult Connect()
        {
            return View();
        }
    }
}
