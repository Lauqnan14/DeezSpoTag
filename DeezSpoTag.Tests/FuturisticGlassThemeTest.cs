using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Playwright;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Covers the Futuristic Dark Glassmorphism layer: the preference
/// defaults on (existing stored payloads without the field deserialize as
/// enabled) and an explicit opt-out round-trips through the store, the pre-paint wiring,
/// the atmosphere partial inclusion, the toggle persistence in themes.js,
/// and the scoping of the glass/atmosphere CSS so the retained colour
/// themes are unchanged while the toggle is off. Markup and script are
/// asserted rather than driven through a browser, in line with the other
/// UI guardrails; the store test exercises the real persistence path.
/// </summary>
public sealed class FuturisticGlassThemeTest : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "futuristic-glass-prefs-" + Guid.NewGuid());

    public FuturisticGlassThemeTest() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private UserPreferencesStore Store()
        => new(new TestEnvironment(_root), NullLogger<UserPreferencesStore>.Instance);

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(
        new[] { AppContext.BaseDirectory, "..", "..", "..", ".." }.Concat(parts).ToArray()));

    private static string Css(params string[] parts) =>
        Read(new[] { "DeezSpoTag.Web", "wwwroot", "css" }.Concat(parts).ToArray());

    [Fact]
    public void Preference_DefaultsOn_IncludingPayloadsStoredBeforeTheFieldExisted()
    {
        Assert.True(new UserPreferencesDto().FuturisticGlassEnabled);

        // Payloads saved before this field existed have no
        // futuristicGlassEnabled property; they must deserialize as enabled
        // so existing users get the layer on the next publication.
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var legacy = JsonSerializer.Deserialize<UserPreferencesDto>(
            "{\"theme\":\"purple\"}", options);
        Assert.NotNull(legacy);
        Assert.True(legacy.FuturisticGlassEnabled);
        Assert.Equal("purple", legacy.Theme);
    }

    [Fact]
    public async Task Preference_OptOut_SurvivesSaveAndLoadWithTheme()
    {
        var store = Store();
        await store.SaveAsync(new UserPreferencesDto
        {
            Theme = "purple",
            FuturisticGlassEnabled = false
        });

        var loaded = await store.LoadAsync();
        Assert.False(loaded.FuturisticGlassEnabled);
        Assert.Equal("purple", loaded.Theme);
    }

    [Fact]
    public void HeadAssets_PrePaintAppliesGlassFromPreference_AndLoadsGlassCssAfterSiteCss()
    {
        var head = Read("DeezSpoTag.Web", "Views", "Shared", "_CommonHeadAssets.cshtml");

        Assert.Contains("prefs.futuristicGlassEnabled !== false", head, StringComparison.Ordinal);
        Assert.Contains("root.classList.add('glass-futuristic')", head, StringComparison.Ordinal);
        Assert.Contains("root.setAttribute('data-glass', 'futuristic')", head, StringComparison.Ordinal);

        var siteCss = head.IndexOf("~/css/site.css", StringComparison.Ordinal);
        var atmosphereCss = head.IndexOf("~/css/atmosphere.css", StringComparison.Ordinal);
        var glassCss = head.IndexOf("~/css/futuristic-glass.css", StringComparison.Ordinal);
        Assert.True(siteCss >= 0 && atmosphereCss > siteCss && glassCss > atmosphereCss,
            "atmosphere.css and futuristic-glass.css must load after site.css, in that order");
        Assert.Contains("@AssetUrl.Versioned(ViewContext, Url, \"~/css/atmosphere.css\")", head, StringComparison.Ordinal);
        Assert.Contains("@AssetUrl.Versioned(ViewContext, Url, \"~/css/futuristic-glass.css\")", head, StringComparison.Ordinal);
    }

    [Fact]
    public void Layouts_IncludeAtmosphereOnce_AsDirectBodyChild()
    {
        var layout = Read("DeezSpoTag.Web", "Views", "Shared", "_Layout.cshtml");
        var authLayout = Read("DeezSpoTag.Web", "Views", "Shared", "_AuthLayout.cshtml");
        const string include = "Html.PartialAsync(\"_Atmosphere\")";

        Assert.Equal(1, layout.Split(include).Length - 1);
        Assert.Equal(1, authLayout.Split(include).Length - 1);

        // body:has(> .deezspotag-atmosphere) requires a direct body child:
        // the include must come before the first real content element.
        Assert.True(layout.IndexOf(include, StringComparison.Ordinal)
            < layout.IndexOf("id=\"sidebarToggle\"", StringComparison.Ordinal));
        Assert.True(authLayout.IndexOf(include, StringComparison.Ordinal)
            < authLayout.IndexOf("<main", StringComparison.Ordinal));
    }

    [Fact]
    public void AtmospherePartial_IsDecorativeWithPrefixedUniqueIds()
    {
        var partial = Read("DeezSpoTag.Web", "Views", "Shared", "_Atmosphere.cshtml");

        Assert.Contains("class=\"deezspotag-atmosphere\" aria-hidden=\"true\"", partial, StringComparison.Ordinal);
        Assert.Equal(2, partial.Split("focusable=\"false\"").Length - 1);

        var ids = Regex.Matches(partial, @"\bid=""([^""]+)""").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(ids);
        Assert.All(ids, id => Assert.StartsWith("dst-atmos-", id, StringComparison.Ordinal));
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Layout_ToggleLivesInThemePanelAfterSwatches()
    {
        var layout = Read("DeezSpoTag.Web", "Views", "Shared", "_Layout.cshtml");

        Assert.Contains("id=\"futuristicGlassToggle\"", layout, StringComparison.Ordinal);
        Assert.Contains("Futuristic Dark Glassmorphism", layout, StringComparison.Ordinal);
        Assert.Contains("Glass surfaces + atmosphere over your current theme", layout, StringComparison.Ordinal);
        Assert.True(layout.IndexOf("id=\"futuristicGlassToggle\"", StringComparison.Ordinal)
            > layout.IndexOf("data-theme=\"amoled-inverse\" title=\"AMOLED Inverse\"", StringComparison.Ordinal));
    }

    [Fact]
    public void ThemesJs_PersistsGlassPreferenceAndExposesManagerApi()
    {
        var script = Read("DeezSpoTag.Web", "wwwroot", "js", "themes.js");

        Assert.Contains("prefs.futuristicGlassEnabled === false", script, StringComparison.Ordinal);
        Assert.Contains("UserPrefs.set('futuristicGlassEnabled', value)", script, StringComparison.Ordinal);
        Assert.Contains("root.classList.toggle('glass-futuristic', on)", script, StringComparison.Ordinal);
        Assert.Contains("futuristicGlassChanged", script, StringComparison.Ordinal);
        Assert.Contains("getElementById('futuristicGlassToggle')", script, StringComparison.Ordinal);
        Assert.Contains("getFuturisticGlassEnabled", script, StringComparison.Ordinal);
        Assert.Contains("setFuturisticGlassEnabled", script, StringComparison.Ordinal);
        // The retained theme mechanism is untouched.
        Assert.Contains("availableThemes", script, StringComparison.Ordinal);
        Assert.Contains("'amoled-inverse'", script, StringComparison.Ordinal);
    }

    [Fact]
    public void AtmosphereCss_IsGatedToGlassMode_AndHiddenForForcedColorsAndPrint()
    {
        var css = Css("atmosphere.css");

        Assert.Contains("html:not(.glass-futuristic) .deezspotag-atmosphere { display: none; }",
            css, StringComparison.Ordinal);
        Assert.Contains("pointer-events: none;", css, StringComparison.Ordinal);
        Assert.Contains("--atmosphere-strength: .63;", css, StringComparison.Ordinal);

        var forcedColors = css.IndexOf("@media (forced-colors: active), print", StringComparison.Ordinal);
        var gating = css.IndexOf("html:not(.glass-futuristic)", StringComparison.Ordinal);
        Assert.True(forcedColors > gating,
            "the forced-colors/print hide rule must come after the glass gating rule");
        Assert.Contains(".deezspotag-atmosphere { display: none; }",
            css.Substring(forcedColors), StringComparison.Ordinal);
    }

    [Fact]
    public void GlassCss_EveryRuleIsScopedToGlassMode()
    {
        var css = Css("futuristic-glass.css");

        foreach (var rawLine in css.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('@') || !line.EndsWith('{'))
            {
                continue;
            }

            Assert.True(line.StartsWith("html.glass-futuristic", StringComparison.Ordinal),
                $"Glass CSS selector must be scoped under html.glass-futuristic, got: {line}");
        }
    }

    [Fact]
    public void GlassCss_BlursLargeSurfacesOnly_AndTintsCardsWithoutBlur()
    {
        var css = Css("futuristic-glass.css");

        var sidebar = Regex.Match(css, @"html\.glass-futuristic \.sidebar\s*\{([^}]*)\}");
        Assert.True(sidebar.Success);
        Assert.Contains("backdrop-filter: blur(18px)", sidebar.Groups[1].Value, StringComparison.Ordinal);

        var modal = Regex.Match(css, @"html\.glass-futuristic \.modal-content\s*\{([^}]*)\}");
        Assert.True(modal.Success);
        Assert.Contains("backdrop-filter: blur(22px)", modal.Groups[1].Value, StringComparison.Ordinal);

        var card = Regex.Match(css, @"html\.glass-futuristic \.card\s*\{([^}]*)\}");
        Assert.True(card.Success);
        Assert.Contains("--glass-card", card.Groups[1].Value, StringComparison.Ordinal);
        Assert.DoesNotContain("backdrop-filter", card.Groups[1].Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ActivitiesPauseKeepsItsAmberTreatmentWithGlassEnabled()
    {
        var activities = Read("DeezSpoTag.Web", "Views", "Activities", "Index.cshtml");
        var start = activities.IndexOf("<style>", StringComparison.Ordinal);
        var end = activities.IndexOf("</style>", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync();
        await page.SetContentAsync("""
            <style>:root {
              --warning-color: #ffb020; --bg-tertiary: #10162a;
              --text-secondary: #42c8ed; --border-secondary: #30405a;
              --glass-border: #7799ac66;
            }</style>
            <section class="downloads-tab">
              <button class="action-btn action-btn-amber action-btn-sm" id="pause">
                <span class="action-icon">Ⅱ</span><span>Pause</span>
              </button>
              <button class="action-btn action-btn-sm" id="resume">Resume</button>
            </section>
            """);
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = Css("themes.css") });
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = Css("futuristic-glass.css") });
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = activities.Substring(start + "<style>".Length, end - start - "<style>".Length)
        });

        const string snapshot = """
            () => {
                const pause = getComputedStyle(document.getElementById('pause'));
                const icon = getComputedStyle(document.querySelector('#pause .action-icon'));
                const resume = getComputedStyle(document.getElementById('resume'));
                return [pause.backgroundColor, pause.borderTopColor, pause.color, icon.color, resume.backgroundColor];
            }
            """;
        var baseline = await page.EvaluateAsync<string[]>(snapshot);
        await page.EvaluateAsync("document.documentElement.classList.add('glass-futuristic')");
        var glass = await page.EvaluateAsync<string[]>(snapshot);
        Assert.Equal(baseline[..4], glass[..4]);
        Assert.NotEqual(baseline[4], glass[4]);

        await page.EvaluateAsync("document.documentElement.setAttribute('data-theme', 'amoled-inverse')");
        var inverseGlass = await page.EvaluateAsync<string[]>(snapshot);
        await page.EvaluateAsync("document.documentElement.classList.remove('glass-futuristic')");
        var inverseBaseline = await page.EvaluateAsync<string[]>(snapshot);
        Assert.Equal(inverseBaseline[..4], inverseGlass[..4]);
    }

    [Fact]
    public void GlassCss_KeepsAmoledInverseLight_AndSoftensItsSurfaces()
    {
        var css = Css("futuristic-glass.css");
        var block = Regex.Match(css,
            @"html\.glass-futuristic\[data-theme=""amoled-inverse""\]\s*\{([^}]*)\}");
        Assert.True(block.Success);
        Assert.Contains("--glass-tint: rgb(250 250 250 / .78);", block.Groups[1].Value, StringComparison.Ordinal);
        Assert.Contains("--glass-card: rgb(255 255 255 / .82);", block.Groups[1].Value, StringComparison.Ordinal);
        Assert.Contains("--glass-border: rgb(105 123 148 / .3);", block.Groups[1].Value, StringComparison.Ordinal);
        Assert.DoesNotContain("--bg-primary:", block.Groups[1].Value, StringComparison.Ordinal);
        Assert.DoesNotContain("--primary-color:", block.Groups[1].Value, StringComparison.Ordinal);
        Assert.DoesNotContain("body.theme-amoled-inverse", css, StringComparison.Ordinal);

        var atmosphere = Css("atmosphere.css");
        Assert.Contains("html.glass-futuristic[data-theme=\"amoled-inverse\"] .deezspotag-atmosphere .aurora-corner { display: none; }",
            atmosphere, StringComparison.Ordinal);
        Assert.Contains("radial-gradient(ellipse 55% 42% at 0 0", atmosphere, StringComparison.Ordinal);
        Assert.Contains("radial-gradient(ellipse 52% 40% at 100% 100%", atmosphere, StringComparison.Ordinal);
    }

    [Fact]
    public void GlassCss_FallsBackToOpaqueWithoutTransparency()
    {
        var css = Css("futuristic-glass.css");

        var reduced = css.IndexOf("@media (prefers-reduced-transparency: reduce)", StringComparison.Ordinal);
        Assert.True(reduced >= 0);
        var fallback = css.Substring(reduced);
        Assert.Contains(".deezspotag-atmosphere { display: none; }", fallback, StringComparison.Ordinal);
        Assert.Contains("backdrop-filter: none;", fallback, StringComparison.Ordinal);
        Assert.Contains("@media (forced-colors: active)", css, StringComparison.Ordinal);
    }

    [Fact]
    public void ThemesCss_RetainsOriginalThemes_AndCarriesOnlyTheToggleSwitchStyles()
    {
        var css = Css("themes.css");

        // The retained AMOLED Inverse theme is not overwritten in themes.css.
        var inverse = Regex.Match(css, @"(?m)^\.theme-amoled-inverse\s*\{([^}]*)\}");
        Assert.True(inverse.Success);
        Assert.Contains("--bg-primary: #fafafa;", inverse.Groups[1].Value, StringComparison.Ordinal);
        Assert.DoesNotContain("glass-futuristic", css, StringComparison.Ordinal);

        Assert.Contains(".theme-picker-panel .glass-row", css, StringComparison.Ordinal);
        Assert.Contains(".theme-picker-panel .switch input:checked + i::after", css, StringComparison.Ordinal);
        Assert.Contains("background: var(--bg-primary);", css, StringComparison.Ordinal);
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public TestEnvironment(string root)
        {
            ContentRootPath = root;
            WebRootPath = Path.Combine(root, "wwwroot");
        }

        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; }
        public string EnvironmentName { get; set; } = "Development";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; }
    }
}
