using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace DeezSpoTag.Web.Controllers;

[Route("[controller]")]
public class AutoTagController : Controller
{
    private static readonly HashSet<string> RestorableTabTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        "#autotag-profiles-panel",
        "#autotag-folders-panel",
        "#autotag-platforms-panel",
        "#autotag-stage1-panel",
        "#autotag-stage2-panel",
        "#autotag-stage3-panel",
        "#autotag-genre-intelligence-panel",
        "#autotag-technical-panel"
    };

    private readonly UserPreferencesStore _preferences;

    public AutoTagController(UserPreferencesStore preferences)
    {
        _preferences = preferences;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index()
    {
        // AutoTag has no audio playback or download-client UI. Its own stage
        // scripts are loaded by the view, so the shared playback/download
        // bundle can be skipped without changing behaviour here.
        ViewData["IncludePlaybackScripts"] = false;
        ViewData["IncludeDownloadScripts"] = false;

        // Render the remembered tab server-side. A client-only restore always
        // paints Profiles first and then switches, which is visible as a flash.
        var preferences = await _preferences.LoadAsync();
        var remembered = preferences.TabsPreferenceEnabled
            && !string.IsNullOrWhiteSpace(preferences.AutoTagActiveProfileId)
            ? preferences.TabSelections.GetValueOrDefault("tabs:last:/AutoTag:autotagTabs")
            : null;
        ViewData["InitialAutotagTab"] = remembered is not null
            && RestorableTabTargets.Contains(remembered)
                ? remembered
                : null;

        return View();
    }

    [HttpGet("QuickTag")]
    public IActionResult QuickTag()
    {
        return View();
    }
}
