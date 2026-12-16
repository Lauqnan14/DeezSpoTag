using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services.DiscoverySpotlight;
using Microsoft.Playwright;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class DiscoverySpotlightGuardrailTest
{
    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Join(TestSourcePaths.RepositoryRoot, Path.Join(parts)));

    private static string RuleFor(string css, string selector)
    {
        var ruleAt = css.IndexOf(selector, StringComparison.Ordinal);
        Assert.True(ruleAt >= 0, $"CSS selector is missing: {selector}");
        var ruleEnd = css.IndexOf('}', ruleAt);
        Assert.True(ruleEnd > ruleAt, $"CSS rule is not closed: {selector}");
        return css.Substring(ruleAt, ruleEnd - ruleAt + 1);
    }

    [Fact]
    public void SidebarMenuItemsFollowRequestedOrder()
    {
        var layout = Read("DeezSpoTag.Web", "Views", "Shared", "_Layout.cshtml");
        var expected = new[]
        {
            "Home", "Library", "Activities", "Media Management", "Settings",
            "AutoTag", "Login", "Statistics", "About"
        };

        var previous = -1;
        foreach (var item in expected)
        {
            var at = layout.IndexOf($"data-tooltip=\"{item}\"", StringComparison.Ordinal);
            Assert.True(at > previous, $"sidebar item '{item}' must follow the requested order");
            previous = at;
        }

        // Utility entries remain below the main list, before Themes.
        var notifications = layout.IndexOf("data-tooltip=\"Notifications\"", StringComparison.Ordinal);
        Assert.True(notifications > previous, "Notifications must remain below About");
    }

    [Fact]
    public void SpotlightSitsBetweenSearchAndExistingHomeSections()
    {
        var view = Read("DeezSpoTag.Web", "Views", "Home", "Index.cshtml");
        var searchAt = view.IndexOf("unified-search-input", StringComparison.Ordinal);
        var spotlightAt = view.IndexOf("id=\"discoverySpotlight\"", StringComparison.Ordinal);
        var sectionsAt = view.IndexOf("id=\"home-sections\"", StringComparison.Ordinal);
        Assert.True(searchAt >= 0 && spotlightAt > searchAt && sectionsAt > spotlightAt,
            "Discovery Spotlight must render after universal search and before existing home sections.");
        Assert.Contains("discovery-spotlight.css", view, StringComparison.Ordinal);
        Assert.Contains("discovery-spotlight.js", view, StringComparison.Ordinal);
        Assert.DoesNotContain("Up Next", view, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Curated for you", view, StringComparison.Ordinal);
        Assert.Contains("Preferences\n            <svg", view, StringComparison.Ordinal);
        // The visible heading is gone; the section keeps its accessible
        // name and Preferences keeps its spot below the search card while
        // the artwork boundary moves up underneath it.
        Assert.DoesNotContain("<h2>Discovery Spotlight</h2>", view, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Discovery Spotlight\"", view, StringComparison.Ordinal);
        var headRule = RuleFor(Read("DeezSpoTag.Web", "wwwroot", "css", "discovery-spotlight.css"), ".discovery-section-head {");
        Assert.Contains("position: absolute;", headRule, StringComparison.Ordinal);
        Assert.Contains("top: 22px;", headRule, StringComparison.Ordinal);
        Assert.Contains("justify-content: flex-end;", headRule, StringComparison.Ordinal);
    }

    [Fact]
    public void HeroFirstPaintIsServerRenderedFromPersistedGeneration()
    {
        var controller = Read("DeezSpoTag.Web", "Controllers", "HomeController.cs");
        Assert.Contains("await _discoverySpotlight.GetAsync(false, cancellationToken)", controller, StringComparison.Ordinal);
        Assert.Contains("DiscoverySpotlightInitialCandidate", controller, StringComparison.Ordinal);

        var service = Read("DeezSpoTag.Web", "Services", "DiscoverySpotlight", "DiscoverySpotlightService.cs");
        Assert.Contains("PersistedGenerationType = \"discovery-spotlight-generation\"", service, StringComparison.Ordinal);
        Assert.Contains("TryRestorePersistedGenerationAsync", service, StringComparison.Ordinal);
        Assert.Contains("PersistGenerationAsync(built", service, StringComparison.Ordinal);
        // Restoration filters through the normal serve path (settings
        // categories + soundtrack eligibility), never provider calls.
        Assert.Contains("await TryRestorePersistedGenerationAsync(scopeKey, cancellationToken)", service, StringComparison.Ordinal);

        var view = Read("DeezSpoTag.Web", "Views", "Home", "Index.cshtml");
        Assert.Contains("data-canonical-key=\"@initialKey\"", view, StringComparison.Ordinal);
        Assert.Contains("Preparing discoveries", view, StringComparison.Ordinal);
        Assert.Contains("discovery-waiting", view, StringComparison.Ordinal);
        Assert.Contains("style=\"@(spotlightEnabled ? null : \"display:none\")\"", view, StringComparison.Ordinal);

        Assert.Contains("BuildAppleCandidatesAsync", service, StringComparison.Ordinal);
        Assert.Contains("BuildYouTubeTrendingCandidates", service, StringComparison.Ordinal);
        Assert.Contains("BuildDeezerDiscoverCandidates", service, StringComparison.Ordinal);
        Assert.Contains("BuildAudiomackCandidatesAsync", service, StringComparison.Ordinal);
        Assert.Contains("GetChartSongsAsync", service, StringComparison.Ordinal);
        Assert.Contains("GetChartPlaylistsAsync", service, StringComparison.Ordinal);
        Assert.Contains("RecordImpressionAsync", service, StringComparison.Ordinal);
        Assert.Contains("ImportLegacyHistoryAsync", service, StringComparison.Ordinal);
        Assert.Contains("RefreshIfDueAsync", service, StringComparison.Ordinal);
        Assert.Contains("OrderByUnseen", service, StringComparison.Ordinal);
        Assert.Contains("FilterOutLocalLibraryContent", service, StringComparison.Ordinal);
        Assert.Contains("GetLocalContentIndexAsync", service, StringComparison.Ordinal);
        Assert.Contains("IsInLocalLibrary", service, StringComparison.Ordinal);

        var client = Read("DeezSpoTag.Web", "wwwroot", "js", "discovery-spotlight.js");
        Assert.Contains("serverRenderedKey", client, StringComparison.Ordinal);
        Assert.Contains("async function adoptQueue", client, StringComparison.Ordinal);
        Assert.Contains("Render first, enhance after", client, StringComparison.Ordinal);
        Assert.Contains("/api/discovery-spotlight/impressions", client, StringComparison.Ordinal);
        Assert.Contains("migrateLegacyHistory", client, StringComparison.Ordinal);
        Assert.DoesNotContain("async function clientCandidates", client, StringComparison.Ordinal);
        Assert.DoesNotContain("function buildQueue", client, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServerRenderedHeroStaysVisibleWhileFeedsAndArtworkAreSlow()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 1280, Height = 900 }
        });
        await page.SetContentAsync("""
            <section class="discovery-spotlight" id="discoverySpotlight" data-discovery-generation="gen-1" data-discovery-rotation-seconds="15">
              <div class="discovery-ambient" id="discoveryAmbient" aria-hidden="true"></div>
              <div class="home-section-title discovery-section-head"><button type="button" class="discovery-prefs-link" id="discoveryPrefsBtn">Preferences</button></div>
              <div class="hero-shell"><article class="hero" id="discoveryHero" tabindex="0">
                <div class="hero-stage" id="discoveryStage">
                  <div class="hero-scene active" data-feature="srv" data-canonical-key="srv">
                    <div class="hero-artbg"><img src="/slow.png" alt=""></div>
                    <div class="hero-content"><h3>Server First</h3><p class="hero-sub">Ready on request</p></div>
                  </div>
                </div>
                <div class="hero-footer" id="discoveryControls"></div>
              </article></div>
            </section>
            """);
        await page.EvaluateAsync("() => { document.querySelector('.hero-scene.active').dataset.firstPaintIdentity = 'unchanged'; }");
        await page.EvaluateAsync("""
            () => {
                Math.random = () => .999;
                window.Image = class {
                    naturalWidth = 640;
                    naturalHeight = 640;
                    set src(value) { this.url = value; }
                    decode() { return this.url.includes('slow.png') ? new Promise(() => {}) : Promise.resolve(); }
                };
                window.FaceDetector = class {
                    async detect() { return [{ boundingBox: { x: 240, y: 80, width: 100, height: 100 } }]; }
                };
                const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
                window.fetch = async url => {
                    if (String(url).includes('/api/discovery-spotlight')) {
                        await delay(400);
                        return { ok: true, json: async () => ({ stale: false, generationId: 'gen-1', expiresAtUtc: '2026-12-13T12:00:00Z', generatedAtUtc: '2026-12-13T08:00:00Z', candidates: [
                            { id: 'srv', canonicalKey: 'srv', title: 'Server First', subtitle: 'Ready on request', category: 'trending', sourceSection: 'srv', score: 10, artworkUrl: '/slow.png', backdropUrl: '/slow.png', actions: [] },
                            { id: 'second', canonicalKey: 'second', title: 'Second', category: 'trending', sourceSection: 'second', score: 9, artworkUrl: '/fast.png', actions: [] }
                        ] }) };
                    }
                    // Supplemental feeds never answer: they must not block
                    // the staged server adopt or the first interactive hero.
                    return new Promise(() => {});
                };
            }
            """);
        await page.AddScriptTagAsync(new PageAddScriptTagOptions
        {
            Content = Read("DeezSpoTag.Web", "wwwroot", "js", "discovery-spotlight.js")
        });
        // Before any fetch resolves, the server-rendered slide is on screen.
        Assert.Equal("Server First", await page.Locator(".hero-scene.active h3").TextContentAsync());
        // Controls appear once the server queue adopts, even though the
        // artwork analysis (slow.png) and every supplemental feed hang.
        await page.WaitForSelectorAsync(".hero-controls [data-action='next']",
            new PageWaitForSelectorOptions { Timeout = 15000 });
        Assert.Equal("01 / 02", (await page.Locator(".hero-slidecount").TextContentAsync())?.Trim());
        Assert.Equal(0, await page.Locator(".hero-dot").CountAsync());
        Assert.Equal("Server First", await page.Locator(".hero-scene.active h3").TextContentAsync());
        Assert.Equal("unchanged", await page.Locator(".hero-scene.active").GetAttributeAsync("data-first-paint-identity"));
        Assert.Equal(1, await page.Locator(".hero-scene").CountAsync());
    }

    [Fact]
    public async Task OpeningCandidateAdoptionKeepsServerDomScene()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync();
        await page.SetContentAsync("""
            <section id="discoverySpotlight" data-discovery-generation="gen-1">
              <div id="discoveryAmbient"></div>
              <article id="discoveryHero"><div id="discoveryStage">
                <div class="hero-scene active" data-feature="opening" data-canonical-key="opening" data-first-paint="yes">
                  <div class="hero-content"><h3>Opening candidate</h3></div>
                </div>
              </div><div id="discoveryControls"></div></article>
            </section>
            """);
        await page.EvaluateAsync("""
            () => {
                Math.random = () => .999;
                const candidates = Array.from({ length: 25 }, (_, i) => ({
                    id: `other-${i}`, canonicalKey: `other-${i}`, title: `Other ${i}`,
                    category: 'trending', sourceSection: `other-${i}`, score: 100 - i
                }));
                candidates.push({
                    id: 'opening', canonicalKey: 'opening', title: 'Opening candidate',
                    category: 'trending', sourceSection: 'opening', score: -100
                });
                window.fetch = async url => ({
                    ok: true,
                    json: async () => String(url).includes('/api/discovery-spotlight')
                        ? { stale: false, generationId: 'gen-1', expiresAtUtc: '2026-12-13T12:00:00Z', generatedAtUtc: '2026-12-13T08:00:00Z', candidates }
                        : { sections: [] }
                });
            }
            """);
        await page.AddScriptTagAsync(new PageAddScriptTagOptions
        {
            Content = Read("DeezSpoTag.Web", "wwwroot", "js", "discovery-spotlight.js")
        });
        await page.WaitForSelectorAsync(".hero-slidecount",
            new PageWaitForSelectorOptions { Timeout = 15000 });
        Assert.Equal("26 / 26", (await page.Locator(".hero-slidecount").TextContentAsync())?.Trim());
        Assert.Equal(0, await page.Locator(".hero-dot").CountAsync());
        Assert.Equal("yes", await page.Locator(".hero-scene.active").GetAttributeAsync("data-first-paint"));
        Assert.Equal("Opening candidate", await page.Locator(".hero-scene.active h3").TextContentAsync());
    }

    [Fact]
    public async Task TrendingFiltersShareHeadingRowAndUseApplicationPlatformIcons()
    {
        var js = Read("DeezSpoTag.Web", "wwwroot", "js", "home-index.js");
        var css = Read("DeezSpoTag.Web", "wwwroot", "css", "home-index.css");
        Assert.Contains("renderHomeTrendingHeading(titleHtml)", js, StringComparison.Ordinal);
        Assert.Contains("renderHomeTrendingHeading('<div class=\"home-section-title\">Trending Songs</div>')", js, StringComparison.Ordinal);
        Assert.Contains("meta.isTrendingSongs && !isChannelPage ? renderHomeTrendingHeading(titleHtml) : titleHtml", js, StringComparison.Ordinal);
        Assert.Contains("globalThis.DeezSpoTag?.resolvePlatformIcon?.('applemusic'", js, StringComparison.Ordinal);
        Assert.Contains("data-platform-icon=\"applemusic\"", js, StringComparison.Ordinal);
        Assert.Contains("spotify.png", js, StringComparison.Ordinal);
        Assert.Contains("applemusic-dark.png", js, StringComparison.Ordinal);
        Assert.Contains("youtube-music.png", js, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"${name}\"", js, StringComparison.Ordinal);
        Assert.Contains("justify-content: space-between;", RuleFor(css, ".home-trending-heading {"), StringComparison.Ordinal);
        Assert.Contains("transform: skewX(-20deg);", RuleFor(css, ".home-trending-providers .home-filter-btn::before {"), StringComparison.Ordinal);
        Assert.Contains("linear-gradient(180deg", RuleFor(css, ".home-trending-providers button[aria-pressed=\"true\"]::before {"), StringComparison.Ordinal);
        Assert.Contains("min(l, 0.64)", RuleFor(css, ".home-trending-providers button[aria-pressed=\"true\"]::before {"), StringComparison.Ordinal);
        foreach (var icon in new[] { "spotify.png", "applemusic-dark.png", "applemusic-light.png", "youtube-music.png" })
            Assert.True(File.Exists(Path.Join(TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "wwwroot", "images", "icons", icon)), icon);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 390, Height = 844 }
        });
        await page.SetContentAsync("""
            <style>:root { --primary-color: #39ff14; --bg-secondary: #101418; --border-secondary: #2a2f36; --text-primary: #ffffff; --text-muted: #9aa3ad; }</style>
            <div class="home-trending-heading">
              <button class="home-section-title home-section-title--action">Trending songs</button>
              <div class="home-trending-providers">
                <button class="home-filter-btn" aria-label="Spotify" aria-pressed="true"><img alt="" src="/images/icons/spotify.png"><span>Spotify</span></button>
                <button class="home-filter-btn" aria-label="Apple Music"><img alt="" src="/images/icons/applemusic-dark.png"><span>Apple Music</span></button>
                <button class="home-filter-btn" aria-label="YouTube Music"><img alt="" src="/images/icons/youtube-music.png"><span>YouTube Music</span></button>
              </div>
            </div>
            """);
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = File.ReadAllText(Path.Join(TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "wwwroot", "css", "home-index.css"))
        });
        var geometry = await page.EvaluateAsync<double[]>("""
        () => {
            const heading = document.querySelector('.home-trending-heading');
            const title = heading.querySelector('.home-section-title').getBoundingClientRect();
            const providers = heading.querySelector('.home-trending-providers');
            const buttons = providers.getBoundingClientRect();
            const btns = [...providers.querySelectorAll('.home-filter-btn')];
            const icon = providers.querySelector('.home-filter-btn img').getBoundingClientRect();
            return [title.top, buttons.top, title.right, buttons.left, heading.scrollWidth, heading.clientWidth,
                title.bottom, buttons.width, heading.clientWidth,
                Math.min(...btns.map(b => b.getBoundingClientRect().height)),
                Math.min(...btns.map(b => b.getBoundingClientRect().width)),
                icon.width];
        }
        """);
        var pillTransform = await page.EvaluateAsync<string>("""
            () => getComputedStyle(document.querySelector('.home-trending-providers .home-filter-btn'), '::before').transform
            """);
        Assert.NotEqual("none", pillTransform);
        Assert.True(geometry[1] >= geometry[6] - 2, "mobile filters must sit below the Trending songs title on their own full-width row");
        Assert.InRange(Math.Abs(geometry[7] - geometry[8]), 0, 2);
        Assert.True(geometry[9] >= 44, $"mobile filter touch targets must be at least 44px tall, got {geometry[9]}px");
        Assert.True(geometry[10] >= 44, $"mobile filter touch targets must be easy to tap, got {geometry[10]}px wide");
        Assert.True(geometry[11] >= 20, $"mobile filter icons must be enlarged, got {geometry[11]}px");
        Assert.True(geometry[4] <= geometry[5], $"Trending songs row must not overflow the mobile viewport (scrollWidth={geometry[4]}, clientWidth={geometry[5]})");
        var pillBackground = await page.EvaluateAsync<string>("""
            () => getComputedStyle(document.querySelector('.home-trending-providers .home-filter-btn'), '::before').backgroundImage
            """);
        Assert.Contains("oklch(0.64", pillBackground, StringComparison.Ordinal);
    }

    [Fact]
    public void HeroIsBorderlessAndAmbientIsNonInteractive()
    {
        var css = Read("DeezSpoTag.Web", "wwwroot", "css", "discovery-spotlight.css");
        var hero = RuleFor(css, ".hero {");
        Assert.Contains("background: none;", hero, StringComparison.Ordinal);
        Assert.Contains("border: 0;", hero, StringComparison.Ordinal);
        Assert.Contains("border-radius: 0;", hero, StringComparison.Ordinal);
        Assert.Contains("box-shadow: none;", hero, StringComparison.Ordinal);

        // Preferences is plain text only: no pill surface over the artwork.
        var prefs = RuleFor(css, ".discovery-prefs-link {");
        Assert.Contains("background: transparent;", prefs, StringComparison.Ordinal);
        Assert.Contains("border: 0;", prefs, StringComparison.Ordinal);
        Assert.Contains("box-shadow: none;", prefs, StringComparison.Ordinal);
        Assert.Contains("padding: 0;", prefs, StringComparison.Ordinal);
        Assert.DoesNotContain("border-radius", prefs, StringComparison.Ordinal);
        Assert.DoesNotContain("backdrop-filter", prefs, StringComparison.Ordinal);

        var ambient = RuleFor(css, ".discovery-ambient {");
        Assert.Contains("pointer-events: none;", ambient, StringComparison.Ordinal);
        Assert.Contains("mask-image: linear-gradient(to bottom", ambient, StringComparison.Ordinal);
        Assert.Contains("@media (prefers-reduced-motion: reduce)", css, StringComparison.Ordinal);
        Assert.Contains("amoled-inverse", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReferenceBleedArtworkReachesHeroEdgeWithoutFloatingCard()
    {
        var css = Read("DeezSpoTag.Web", "wwwroot", "css", "discovery-spotlight.css");
        var js = Read("DeezSpoTag.Web", "wwwroot", "js", "discovery-spotlight.js");
        Assert.Contains("object-position: var(--art-focus-x, 72%) var(--art-focus-y, 6%);", RuleFor(css, ".hero-artbg img {"), StringComparison.Ordinal);
        Assert.Contains("applyFocalPoint", js, StringComparison.Ordinal);
        Assert.Contains("focalPointFor", js, StringComparison.Ordinal);
        Assert.Contains("FaceDetector", js, StringComparison.Ordinal);
        Assert.Contains("/js/vendor/pico.js", js, StringComparison.Ordinal);
        Assert.Contains("/js/vendor/facefinder.bin", js, StringComparison.Ordinal);
        Assert.Contains("run_cascade", js, StringComparison.Ordinal);
        Assert.Contains("--art-focus-x", js, StringComparison.Ordinal);
        Assert.Contains("layout === 'collage'", js, StringComparison.Ordinal);
        Assert.DoesNotContain("hero-artbg-blur", js, StringComparison.Ordinal);
        Assert.DoesNotContain(".hero-artbg-blur", css, StringComparison.Ordinal);
        Assert.DoesNotContain("hero-artfade", js, StringComparison.Ordinal);
        Assert.DoesNotContain(".hero-artfade", css, StringComparison.Ordinal);
        Assert.DoesNotContain(".hero-progress", css, StringComparison.Ordinal);
        Assert.DoesNotContain("discoveryProgressBar", js, StringComparison.Ordinal);
        Assert.DoesNotContain("hero-progress", Read("DeezSpoTag.Web", "Views", "Home", "Index.cshtml"), StringComparison.Ordinal);
        Assert.Contains("linear-gradient(180deg, #000 0%, #000 85%, transparent 100%)", RuleFor(css, ".hero-artbg {"), StringComparison.Ordinal);
        Assert.Contains("top: 0;", RuleFor(css, ".hero-artbg {"), StringComparison.Ordinal);
        Assert.Contains("top: 0;", RuleFor(css, ".hero-artbg img {"), StringComparison.Ordinal);
        Assert.Contains("const maxDim = 640;", js, StringComparison.Ordinal);
        Assert.Contains("(col + (size / 2)) / width", js, StringComparison.Ordinal);
        Assert.Contains("(row + (size / 2)) / height", js, StringComparison.Ordinal);
        Assert.Contains("detection[3] >= 3", js, StringComparison.Ordinal);
        Assert.Contains("rowCounts.findIndex", js, StringComparison.Ordinal);
        Assert.Contains("g >= b", js, StringComparison.Ordinal);
        Assert.DoesNotContain("(fy * 100) - 18", js, StringComparison.Ordinal);
        Assert.Contains("transparent 0%, rgba(0, 0, 0, .16) 28%, rgba(0, 0, 0, .65) 58%, #000 82%", RuleFor(css, ".hero-artbg img {"), StringComparison.Ordinal);
        Assert.Contains("transparent 0%, rgba(0, 0, 0, .16) 28%, rgba(0, 0, 0, .65) 58%, #000 82%", RuleFor(css, ".hero-scene.collage .hero-visual {"), StringComparison.Ordinal);
        Assert.DoesNotContain("ytmusic:videos", js, StringComparison.Ordinal);
        Assert.DoesNotContain("/api/youtube/browse/sections", js, StringComparison.Ordinal);
        Assert.DoesNotContain("rotate(-5deg)", css, StringComparison.Ordinal);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 1280, Height = 900 }
        });
        await page.SetContentAsync("""
            <style>:root { --primary-color:#00a8ff; --secondary-color:#ff8a3d; --bg-primary:#050914; --bg-secondary:#0a1222; --border-secondary:#26334d; --text-primary:#fff; --text-secondary:#c7d2e4; --text-muted:#8fa0b8; }</style>
            <article class="hero" id="standardHero" style="width:1180px;height:400px">
              <div class="hero-stage"><div class="hero-scene active">
                <div class="hero-artbg"><img alt=""></div>
                <div class="hero-content"><h3>Standard</h3></div>
                <div class="hero-visual"><img alt=""></div>
              </div></div>
            </article>
            <article class="hero" id="collageHero" style="width:1180px;height:400px">
              <div class="hero-stage"><div class="hero-scene collage active">
                <div class="hero-artbg"><img alt=""></div>
                <div class="hero-content"><h3>Collage</h3></div>
                <div class="hero-visual"><img alt=""><img alt=""><img alt=""><img alt=""></div>
              </div></div>
            </article>
            """);
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = File.ReadAllText(Path.Join(TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "wwwroot", "css", "discovery-spotlight.css"))
        });

        var geometry = await page.EvaluateAsync<double[]>("""
            () => {
                const rect = element => element.getBoundingClientRect();
                const hero = rect(document.getElementById('standardHero'));
                const art = rect(document.querySelector('#standardHero .hero-artbg'));
                const collageHero = rect(document.getElementById('collageHero'));
                const collage = rect(document.querySelector('#collageHero .hero-visual'));
                return [hero.left, hero.right, hero.top, hero.bottom, art.left, art.right, art.top, art.bottom, art.width,
                    collageHero.left, collageHero.right, collageHero.top, collageHero.bottom, collage.right, collage.top, collage.bottom];
            }
            """);
        var styles = await page.EvaluateAsync<string[]>("""
            () => {
                const standardVisual = document.querySelector('#standardHero .hero-visual');
                const standardImg = document.querySelector('#standardHero .hero-artbg img');
                const collageVisual = document.querySelector('#collageHero .hero-visual');
                const collageImg = document.querySelector('#collageHero .hero-visual img');
                const art = document.querySelector('#standardHero .hero-artbg');
                const mobileArt = getComputedStyle(art);
                return [
                    getComputedStyle(standardVisual).display,
                    getComputedStyle(standardImg).filter,
                    getComputedStyle(standardImg).objectPosition,
                    getComputedStyle(collageVisual).display,
                    getComputedStyle(collageVisual).transform,
                    getComputedStyle(collageImg).borderRadius,
                    getComputedStyle(collageImg).boxShadow,
                    mobileArt.maskComposite,
                    mobileArt.maskImage,
                    getComputedStyle(document.querySelector('#standardHero .hero-content')).backgroundImage
                ];
            }
            """);
        Assert.InRange(Math.Abs(geometry[5] - geometry[1]), 0, 2);
        Assert.InRange(Math.Abs(geometry[6] - geometry[2]), 0, 2);
        Assert.InRange(geometry[7] - geometry[3], 70, 74);
        Assert.True(geometry[8] >= (geometry[1] - geometry[0]) * .5, "standard artwork must bleed across at least half the hero");
        Assert.Equal("none", styles[0]);
        Assert.Equal("none", styles[1]);
        Assert.Contains("72%", styles[2], StringComparison.Ordinal);
        Assert.InRange(Math.Abs(geometry[13] - geometry[10]), 0, 2);
        // Collage now shares the standard artwork's top boundary (the hero
        // top, just below the search card) instead of starting 80px above
        // it; it still bleeds 72px below the hero.
        Assert.InRange(Math.Abs(geometry[11] - geometry[14]), 0, 2);
        Assert.InRange(geometry[15] - geometry[12], 70, 74);
        Assert.Equal("grid", styles[3]);
        Assert.Equal("none", styles[4]);
        Assert.Equal("0px", styles[5]);
        Assert.Equal("none", styles[6]);
        Assert.Equal("add", styles[7]);
        Assert.StartsWith("linear-gradient(", styles[8], StringComparison.Ordinal);
        Assert.DoesNotContain("radial-gradient", styles[8], StringComparison.Ordinal);
        Assert.Equal(2, styles[8].Split("linear-gradient(", StringSplitOptions.None).Length);
        Assert.Equal("none", styles[9]);

        await page.SetViewportSizeAsync(390, 844);
        var mobile = await page.EvaluateAsync<double[]>("""
            () => {
                const rect = element => element.getBoundingClientRect();
                const hero = rect(document.getElementById('standardHero'));
                const art = rect(document.querySelector('#standardHero .hero-artbg'));
                const collage = rect(document.querySelector('#collageHero .hero-visual'));
                const img = document.querySelector('#standardHero .hero-artbg img');
                return [hero.top, art.top, art.height, art.bottom, collage.height, collage.bottom,
                    hero.width, art.width, collage.width, art.left, hero.left,
                    getComputedStyle(img).objectPosition.startsWith('50%') ? 1 : 0];
            }
            """);
        Assert.InRange(Math.Abs(mobile[0] - mobile[1]), 0, 2);
        Assert.InRange(mobile[2], 335, 345);
        Assert.InRange(mobile[4], 335, 345);
        Assert.InRange(Math.Abs(mobile[7] - mobile[6]), 0, 2);
        Assert.InRange(Math.Abs(mobile[8] - mobile[6]), 0, 2);
        Assert.InRange(Math.Abs(mobile[9] - mobile[10]), 0, 2);
        Assert.Equal(1, mobile[11]);
        var mobileMask = await page.EvaluateAsync<string>(
            "() => getComputedStyle(document.querySelector('#standardHero .hero-artbg')).maskImage");
        Assert.StartsWith("linear-gradient(", mobileMask, StringComparison.Ordinal);
        Assert.DoesNotContain("linear-gradient(90deg", mobileMask, StringComparison.Ordinal);
        Assert.DoesNotContain("radial-gradient", mobileMask, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RotationContinuesAfterPointerClickAndTimedOutArtwork()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync();
        await page.SetContentAsync("""
            <section id="discoverySpotlight" data-discovery-rotation-seconds="5">
              <div id="discoveryAmbient"></div>
              <article id="discoveryHero" style="width:900px;height:350px">
                <div id="discoveryStage"></div>
                <div id="discoveryControls"></div>
              </article>
            </section>
            """);
        await page.EvaluateAsync("""
            () => {
                Math.random = () => .999;
                window.Image = class {
                    naturalWidth = 640;
                    naturalHeight = 640;
                    set src(value) { this.url = value; }
                    decode() { return this.url.includes('slow.png') ? new Promise(() => {}) : Promise.resolve(); }
                };
                window.FaceDetector = class {
                    async detect() { return [{ boundingBox: { x: 240, y: 80, width: 100, height: 100 } }]; }
                };
                window.fetch = async url => ({
                    ok: true,
                    json: async () => String(url).includes('/api/discovery-spotlight')
                        ? { stale: false, candidates: [
                            { id: 'fast', canonicalKey: 'fast', title: 'Fast', category: 'trending', sourceSection: 'fast', score: 10, artworkUrl: '/fast.png' },
                            { id: 'slow', canonicalKey: 'slow', title: 'Slow', category: 'trending', sourceSection: 'slow', score: 9, artworkUrl: '/slow.png' }
                          ] }
                        : { sections: [] }
                });
            }
            """);
        await page.AddScriptTagAsync(new PageAddScriptTagOptions
        {
            Content = Read("DeezSpoTag.Web", "wwwroot", "js", "discovery-spotlight.js")
        });
        await page.WaitForSelectorAsync(".hero-scene.active[data-feature='fast']");
        await page.Locator(".hero-controls [data-action='next']").ClickAsync();
        await page.WaitForSelectorAsync(".hero-scene.active[data-feature='slow']",
            new PageWaitForSelectorOptions { Timeout = 9000 });
        // The clicked control retains pointer focus and the cursor remains
        // over the hero. Neither may indefinitely suspend the next rotation.
        await page.WaitForSelectorAsync(".hero-scene.active[data-feature='fast']",
            new PageWaitForSelectorOptions { Timeout = 9000 });
    }

    [Fact]
    public void SeenItemsRotateOutWhileSectionAlternativesRemain()
    {
        // Server-side history-aware ordering: unseen alternatives come
        // first, already-seen items only fill in afterwards.
        var candidates = new List<DiscoveryCandidate>();
        for (var section = 1; section <= 4; section++)
            for (var rank = 1; rank <= 5; rank++)
                candidates.Add(new DiscoveryCandidate
                {
                    Id = $"s{section}-{rank}",
                    CanonicalKey = $"s{section}-{rank}",
                    Category = "trending",
                    SourceSection = $"s{section}",
                    Score = 100 - rank,
                    Title = $"s{section} {rank}"
                });

        var seen = new HashSet<string> { "s1-1", "s2-1", "s3-1", "s4-1", "s1-2" };
        var ordered = DiscoverySpotlightService.OrderByUnseen(candidates, seen);
        foreach (var seenKey in seen)
            Assert.True(ordered.FindIndex(c => c.CanonicalKey == seenKey) >= 15,
                $"{seenKey} must rotate out while unseen alternatives remain");
        Assert.Contains("s2-3", ordered.Take(15).Select(c => c.CanonicalKey));

        // Scarce fresh pool: the only unseen items lead, seen items fill.
        var scarceSeen = new HashSet<string>(candidates.Select(c => c.CanonicalKey)
            .Where(key => key != "s2-3" && key != "s3-4" && key != "s4-5"));
        var scarce = DiscoverySpotlightService.OrderByUnseen(candidates, scarceSeen);
        Assert.Equal(new[] { "s2-3", "s3-4", "s4-5" },
            scarce.Take(3).Select(c => c.CanonicalKey).OrderBy(key => key, StringComparer.Ordinal).ToArray());

        // A new generation has its own (empty) server history scope, so
        // ordering resets to the generation order.
        var freshGeneration = DiscoverySpotlightService.OrderByUnseen(
            candidates, new HashSet<string>());
        Assert.Equal(candidates.Select(c => c.CanonicalKey).ToArray(),
            freshGeneration.Select(c => c.CanonicalKey).ToArray());
    }

    [Fact]
    public async Task GenerationRolloverAdoptsNewServerSetWithoutLocalHistory()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync();
        await page.SetContentAsync("""
            <section id="discoverySpotlight" data-discovery-generation="gen-1">
              <div id="discoveryAmbient"></div>
              <article id="discoveryHero"><div id="discoveryStage">
                <div class="hero-scene active" data-feature="old" data-canonical-key="old">
                  <div class="hero-content"><h3>Old generation</h3></div>
                </div>
              </div><div id="discoveryControls"></div></article>
            </section>
            """);
        await page.EvaluateAsync("""
            () => {
                const store = {};
                Object.defineProperty(window, 'localStorage', {
                    configurable: true,
                    value: {
                        getItem: key => store[key] ?? null,
                        setItem: (key, value) => { store[key] = String(value); },
                        removeItem: key => { delete store[key]; }
                    }
                });
                window.__posts = [];
                window.fetch = async (url, options) => {
                    if (String(url).includes('/impressions')) {
                        window.__posts.push(JSON.parse(options.body));
                        return { ok: true, json: async () => ({ recorded: true }) };
                    }
                    return { ok: true, json: async () => ({
                        stale: false, generationId: 'gen-2', expiresAtUtc: '2026-12-13T16:00:00Z',
                        candidates: [
                            { id: 'new-first', canonicalKey: 'new-first', title: 'New generation first', category: 'trending', sourceSection: 'n1', score: 10 },
                            { id: 'new-second', canonicalKey: 'new-second', title: 'New generation second', category: 'trending', sourceSection: 'n2', score: 9 }
                        ]
                    }) };
                };
            }
            """);
        await page.AddScriptTagAsync(new PageAddScriptTagOptions
        {
            Content = Read("DeezSpoTag.Web", "wwwroot", "js", "discovery-spotlight.js")
        });
        await page.WaitForSelectorAsync(".hero-scene.active[data-feature='new-first']",
            new PageWaitForSelectorOptions { Timeout = 5000 });
        Assert.Equal("New generation first", await page.Locator(".hero-scene.active h3").TextContentAsync());
        var posts = await page.EvaluateAsync<string>("() => JSON.stringify(window.__posts)");
        Assert.Contains("\"generationId\":\"gen-2\"", posts, StringComparison.Ordinal);
        Assert.Contains("\"canonicalKey\":\"new-first\"", posts, StringComparison.Ordinal);
        var legacy = await page.EvaluateAsync<string>(
            "() => localStorage.getItem('discovery-spotlight-history-v1') || ''");
        Assert.Equal("", legacy);
    }

    [Fact]
    public async Task LegacyDeviceHistoryMigratesToServerOnce()
    {
        var layout = Read("DeezSpoTag.Web", "Views", "Shared", "_Layout.cshtml");
        Assert.DoesNotContain("'discovery-spotlight-history-v1': true", layout, StringComparison.Ordinal);
        Assert.DoesNotContain("'discovery-spotlight-generation-v1': true", layout, StringComparison.Ordinal);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync();
        await page.SetContentAsync("""
            <section id="discoverySpotlight" data-discovery-generation="gen-9">
              <div id="discoveryAmbient"></div>
              <article id="discoveryHero"><div id="discoveryStage"></div><div id="discoveryControls"></div></article>
            </section>
            """);
        await page.EvaluateAsync("""
            () => {
                const store = {
                    'discovery-spotlight-history-v1': JSON.stringify(['seen-a', 'seen-b']),
                    'discovery-spotlight-generation-v1': 'gen-9'
                };
                Object.defineProperty(window, 'localStorage', {
                    configurable: true,
                    value: {
                        getItem: key => store[key] ?? null,
                        setItem: (key, value) => { store[key] = String(value); },
                        removeItem: key => { delete store[key]; }
                    }
                });
                window.__calls = [];
                window.fetch = async (url, options) => {
                    window.__calls.push({ url: String(url), body: options?.body || '' });
                    if (String(url).includes('/import-legacy')) return { ok: true, json: async () => ({ imported: 2 }) };
                    if (String(url).includes('/impressions')) return { ok: true, json: async () => ({ recorded: true }) };
                    return { ok: true, json: async () => ({
                        stale: false, generationId: 'gen-9', expiresAtUtc: '2026-12-13T16:00:00Z',
                        candidates: [
                            { id: 'seen-a', canonicalKey: 'seen-a', title: 'Seen A', category: 'trending', sourceSection: 'a', score: 10 },
                            { id: 'fresh', canonicalKey: 'fresh', title: 'Fresh', category: 'trending', sourceSection: 'b', score: 9 }
                        ]
                    }) };
                };
            }
            """);
        await page.AddScriptTagAsync(new PageAddScriptTagOptions
        {
            Content = Read("DeezSpoTag.Web", "wwwroot", "js", "discovery-spotlight.js")
        });
        await page.WaitForSelectorAsync(".hero-scene.active[data-feature='seen-a']",
            new PageWaitForSelectorOptions { Timeout = 5000 });
        var calls = await page.EvaluateAsync<string>("() => JSON.stringify(window.__calls)");
        Assert.Contains("/import-legacy", calls, StringComparison.Ordinal);
        Assert.Contains("seen-a", calls, StringComparison.Ordinal);
        Assert.Contains("seen-b", calls, StringComparison.Ordinal);
        // Import happens before the queue fetch, so server ordering can
        // use the migrated history on this very load (mock returns the
        // server-ordered queue; the script must not re-order locally).
        var legacyAfter = await page.EvaluateAsync<string>(
            "() => [localStorage.getItem('discovery-spotlight-history-v1') || '', localStorage.getItem('discovery-spotlight-generation-v1') || ''].join('|')");
        Assert.Equal("|", legacyAfter);
    }

    [Fact]
    public void RecentReleaseHeroCopyOmitsLibraryMonitoringText()
    {
        var service = Read("DeezSpoTag.Web", "Services", "DiscoverySpotlight", "DiscoverySpotlightService.cs");
        Assert.DoesNotContain("already represented in your library", service, StringComparison.Ordinal);
        Assert.DoesNotContain("no monitoring required", service, StringComparison.Ordinal);
        Assert.Contains("Description = $\"New {(album.Group ?? \"release\").Trim()} from {artist.Name}.\"", service, StringComparison.Ordinal);
    }

    [Fact]
    public void ClientUsesRealWorkflowsAndProxySamplingOnly()
    {
        var js = Read("DeezSpoTag.Web", "wwwroot", "js", "discovery-spotlight.js");
        var service = Read("DeezSpoTag.Web", "Services", "DiscoverySpotlight", "DiscoverySpotlightService.cs");
        Assert.DoesNotContain("data:image", js, StringComparison.Ordinal);
        Assert.Contains("/api/discovery-spotlight", js, StringComparison.Ordinal);
        Assert.Contains("/api/discovery-spotlight/impressions", js, StringComparison.Ordinal);
        Assert.Contains("/api/discovery-spotlight/import-legacy", js, StringComparison.Ordinal);
        Assert.Contains("/api/externalimages?url=", js, StringComparison.Ordinal);
        Assert.Contains("analyzeArtwork", js, StringComparison.Ordinal);
        Assert.Contains("prefers-reduced-motion", js, StringComparison.Ordinal);
        Assert.Contains("/api/settings", js, StringComparison.Ordinal);
        Assert.Contains("OrderByUnseen", service, StringComparison.Ordinal);
        Assert.Contains("REFRESH_INTERVAL_MS", js, StringComparison.Ordinal);
        Assert.Contains("scheduleNextLoad", js, StringComparison.Ordinal);
        Assert.Contains("delayUntilNextCheck", js, StringComparison.Ordinal);
        Assert.DoesNotContain("function buildQueue", js, StringComparison.Ordinal);
        Assert.DoesNotContain("async function clientCandidates", js, StringComparison.Ordinal);
        Assert.DoesNotContain("forceClientRefresh", js, StringComparison.Ordinal);
        Assert.DoesNotContain("isQuietHoursNow", js, StringComparison.Ordinal);
        Assert.DoesNotContain("msUntilQuietEnds", js, StringComparison.Ordinal);
        Assert.DoesNotContain("music.youtube.com/watch", js, StringComparison.Ordinal);
        Assert.Contains("playYouTubeBrowse", js, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MobileControlsKeepTheirFixedSizeDespiteGlobalButtonMinHeight()
    {
        // Dots are gone; the remaining round icon buttons (and the
        // slide-count span) keep their fixed size on mobile.
        Assert.DoesNotContain("hero-dot", Read("DeezSpoTag.Web", "wwwroot", "js", "discovery-spotlight.js"), StringComparison.Ordinal);
        Assert.DoesNotContain(".hero-dot", Read("DeezSpoTag.Web", "wwwroot", "css", "discovery-spotlight.css"), StringComparison.Ordinal);
        var iconRule = RuleFor(Read("DeezSpoTag.Web", "wwwroot", "css", "discovery-spotlight.css"), ".discovery-iconbutton {");
        Assert.Contains("min-height: 0;", iconRule, StringComparison.Ordinal);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 390, Height = 844 }
        });
        await page.SetContentAsync("""
            <span class="hero-slidecount">01 / 24</span>
            <button type="button" class="discovery-iconbutton" aria-label="Next">›</button>
            """);
        var root = TestSourcePaths.RepositoryRoot;
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = File.ReadAllText(Path.Join(root, "DeezSpoTag.Web", "wwwroot", "css", "site.css"))
        });
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = File.ReadAllText(Path.Join(root, "DeezSpoTag.Web", "wwwroot", "css", "discovery-spotlight.css"))
        });

        var iconHeight = await page.Locator(".discovery-iconbutton").EvaluateAsync<double>("element => element.getBoundingClientRect().height");
        Assert.True(iconHeight <= 34, $"hero icon button stretched to {iconHeight}px on mobile");
    }

    [Fact]
    public async Task ArtworkStartsJustBelowSearchWhilePreferencesKeepsItsSpot()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 1280, Height = 900 }
        });
        await page.SetContentAsync("""
            <style>:root { --primary-color:#00a8ff; --secondary-color:#ff8a3d; --bg-primary:#050914; --bg-secondary:#0a1222; --bg-tertiary:#101a2e; --border-secondary:#26334d; --text-primary:#fff; --text-secondary:#c7d2e4; --text-muted:#8fa0b8; }</style>
            <section class="search-section">
              <div class="search-card">
                <div class="unified-search-container">
                  <div class="search-input-wrapper"><input class="unified-search-input" placeholder="Search"></div>
                  <button class="unified-search-btn" type="button">Search</button>
                </div>
              </div>
            </section>
            <section class="discovery-spotlight" id="discoverySpotlight">
              <div class="home-section-title discovery-section-head"><button type="button" class="discovery-prefs-link" id="discoveryPrefsBtn">Preferences</button></div>
              <div class="hero-shell"><article class="hero" id="discoveryHero">
                <div class="hero-stage"><div class="hero-scene active">
                  <div class="hero-artbg"><img alt=""></div>
                  <div class="hero-content"><p class="hero-eyebrow">Made for you</p><h3>Geometry</h3><p class="hero-sub">Artist</p></div>
                </div></div>
                <div class="hero-footer"></div>
              </article></div>
            </section>
            """);
        var root = TestSourcePaths.RepositoryRoot;
        foreach (var stylesheet in new[] { "home-index.css", "discovery-spotlight.css" })
            await page.AddStyleTagAsync(new PageAddStyleTagOptions
            {
                Content = File.ReadAllText(Path.Join(root, "DeezSpoTag.Web", "wwwroot", "css", stylesheet))
            });

        foreach (var width in new[] { 1280, 390 })
        {
            await page.SetViewportSizeAsync(width, 900);
            var geometry = await page.EvaluateAsync<double[]>("""
                () => {
                    const rect = selector => document.querySelector(selector).getBoundingClientRect();
                    const search = rect('.search-card');
                    const art = rect('.hero-artbg');
                    const prefs = rect('#discoveryPrefsBtn');
                    const hero = rect('#discoveryHero');
                    const content = rect('.hero-content');
                    const img = rect('.hero-artbg img');
                    const overlapsPrefs = prefs.left < content.right && prefs.right > content.left
                        && prefs.top < content.bottom && prefs.bottom > content.top;
                    return [search.bottom, art.top, prefs.top, prefs.right, hero.right, overlapsPrefs ? 1 : 0, img.top, rect('.hero-eyebrow').top];
                }
                """);
            var artGap = geometry[1] - geometry[0];
            Assert.True(Math.Abs(artGap) <= 2,
                $"artwork upper boundary must be flush with the search card lower boundary at {width}px, gap was {artGap}px");
            var prefsGap = geometry[2] - geometry[0];
            Assert.InRange(prefsGap, 20, 24);
            if (width == 1280)
                Assert.True(Math.Abs(geometry[2] - geometry[7]) <= 2,
                    $"Preferences must sit level with the hero eyebrow from the top, prefs top {geometry[2]}px vs eyebrow top {geometry[7]}px");
            Assert.InRange(Math.Abs(geometry[3] - geometry[4]), 0, 2);
            Assert.Equal(0, geometry[5]);
            Assert.True(Math.Abs(geometry[6] - geometry[0]) <= 2,
                $"visible artwork image must start flush at the search card lower boundary at {width}px, gap was {geometry[6] - geometry[0]}px");
        }
    }

    [Fact]
    public async Task HeroTextStaysOnSameLevelAcrossSlideLengths()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 1280, Height = 900 }
        });
        await page.SetContentAsync("""
            <section class="discovery-spotlight" id="shortHero">
              <div class="hero-shell"><article class="hero">
                <div class="hero-stage"><div class="hero-scene active"><div class="hero-content">
                  <p class="hero-eyebrow">Trending now</p><h3>Short</h3><p class="hero-sub">Artist</p>
                </div></div></div>
                <div class="hero-footer"></div>
              </article></div>
            </section>
            <section class="discovery-spotlight" id="longHero">
              <div class="hero-shell"><article class="hero">
                <div class="hero-stage"><div class="hero-scene active"><div class="hero-content">
                  <p class="hero-eyebrow">Trending now</p>
                  <h3>Get Rich Or Die Tryin'- The Original Motion Picture Soundtrack Deluxe Edition</h3>
                  <p class="hero-sub">50 Cent</p>
                  <p class="hero-desc">Rediscover a very long description that wraps across several lines of the hero text column so this slide's content block is much taller than the short slide above.</p>
                  <div class="hero-actions"><a class="primary">Open in library</a><a class="secondary">View artist</a></div>
                  <div class="hero-meta">Your music library</div>
                </div></div></div>
                <div class="hero-footer"></div>
              </article></div>
            </section>
            """);
        var root = TestSourcePaths.RepositoryRoot;
        foreach (var stylesheet in new[] { "home-index.css", "discovery-spotlight.css" })
            await page.AddStyleTagAsync(new PageAddStyleTagOptions
            {
                Content = File.ReadAllText(Path.Join(root, "DeezSpoTag.Web", "wwwroot", "css", stylesheet))
            });

        foreach (var width in new[] { 1280, 900, 390 })
        {
            await page.SetViewportSizeAsync(width, 900);
            var offsets = await page.EvaluateAsync<double[]>("""
                () => {
                    const offset = id => {
                        const hero = document.querySelector(`#${id} .hero`).getBoundingClientRect();
                        const eyebrow = document.querySelector(`#${id} .hero-eyebrow`).getBoundingClientRect();
                        return eyebrow.top - hero.top;
                    };
                    return [offset('shortHero'), offset('longHero')];
                }
                """);
            Assert.True(Math.Abs(offsets[0] - offsets[1]) <= 2,
                $"eyebrow must sit on the same level for short and long slides at {width}px, got {offsets[0]}px vs {offsets[1]}px");
        }
    }

    [Fact]
    public async Task LongMobileDiscoveryTitleDoesNotOverlapHeadingOrControls()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 320, Height = 700 }
        });
        await page.SetContentAsync("""
            <section class="discovery-spotlight">
              <div class="home-section-title discovery-section-head"><button class="discovery-prefs-link">Preferences</button></div>
              <div class="hero-shell"><article class="hero">
                <div class="hero-stage"><div class="hero-scene active"><div class="hero-content">
                  <p class="hero-eyebrow">From your collection</p>
                  <h3>Get Rich Or Die Tryin'- The Original Motion Picture Soundtrack</h3>
                  <p class="hero-sub">50 Cent</p>
                  <p class="hero-desc">Rediscover Get Rich Or Die Tryin'- The Original Motion Picture Soundtrack by 50 Cent from your music library.</p>
                  <div class="hero-actions"><a class="primary">Open in library</a><a class="secondary">View artist</a></div>
                  <div class="hero-meta">Your music library</div>
                </div></div></div>
                <div class="hero-footer"><div class="hero-controls"><button class="discovery-iconbutton">Next</button></div></div>
              </article></div>
            </section>
            """);
        foreach (var stylesheet in new[] { "site.css", "home-index.css", "discovery-spotlight.css" })
            await page.AddStyleTagAsync(new PageAddStyleTagOptions
            {
                Content = Read("DeezSpoTag.Web", "wwwroot", "css", stylesheet)
            });
        var edges = await page.EvaluateAsync<double[]>("""
            () => {
                const box = selector => document.querySelector(selector).getBoundingClientRect();
                return [box('.discovery-section-head').bottom, box('.hero-eyebrow').top,
                    box('.hero-meta').bottom, box('.hero-footer').top,
                    box('.hero h3').right, document.documentElement.clientWidth];
            }
            """);
        Assert.True(edges[1] >= edges[0], "the long title area must not cover the Preferences row");
        Assert.True(edges[3] >= edges[2], "the carousel controls must follow the last metadata row");
        Assert.True(edges[4] <= edges[5], "the title must not overflow the viewport");

        await page.SetViewportSizeAsync(960, 700);
        // The hero height is fixed in CSS now; JS only flags overflowing
        // slides compact. Simulate that flag for this monster slide.
        var client = Read("DeezSpoTag.Web", "wwwroot", "js", "discovery-spotlight.js");
        Assert.DoesNotContain("syncHeroHeight", client, StringComparison.Ordinal);
        Assert.Contains("fitHeroContent", client, StringComparison.Ordinal);
        Assert.Contains("hero-compact", Read("DeezSpoTag.Web", "wwwroot", "css", "discovery-spotlight.css"), StringComparison.Ordinal);
        var desktopBefore = await page.EvaluateAsync<double[]>("""
            () => {
                const content = document.querySelector('.hero-content');
                return [document.querySelector('.hero').getBoundingClientRect().height,
                    content.scrollHeight, content.clientHeight];
            }
            """);
        await page.EvaluateAsync("() => document.querySelector('.hero').classList.add('hero-compact')");
        var desktopEdges = await page.EvaluateAsync<double[]>("""
            () => {
                const box = selector => document.querySelector(selector).getBoundingClientRect();
                const prefs = box('.discovery-prefs-link');
                const content = box('.hero-content');
                const overlapsPrefs = prefs.left < content.right && prefs.right > content.left
                    && prefs.top < content.bottom && prefs.bottom > content.top;
                const meta = document.querySelector('.hero-meta');
                return [overlapsPrefs ? 1 : 0, box('.hero-eyebrow').top,
                    getComputedStyle(meta).display === 'none' ? 0 : box('.hero-meta').bottom,
                    box('.hero-footer').top,
                    box('.discovery-section-head').right, box('.discovery-prefs-link').right,
                    box('.hero-actions').bottom, box('.hero').height,
                    box('.hero-footer').bottom,
                    getComputedStyle(meta).display === 'none' ? 0 : box('.hero-meta').right,
                    box('.hero-controls').left];
            }
            """);
        Assert.Equal(0, desktopEdges[0]);
        // Either the short-height container rules already fit this slide,
        // or it overflows and the compact flag (hide meta) is what keeps
        // the actions/metadata clear of the fixed footer.
        Assert.True(desktopBefore[1] <= desktopBefore[2] + 4 || desktopEdges[2] == 0,
            "an overflowing long slide must be flagged compact (meta hidden)");
        // Actions/meta and the controls share one pinned baseline just
        // above Trending; the meta stays in the left column, clear of
        // the controls on the right.
        if (desktopEdges[2] != 0)
        {
            Assert.InRange(Math.Abs(desktopEdges[2] - desktopEdges[8]), 0, 2);
            Assert.True(desktopEdges[9] <= desktopEdges[10] + 2, "long desktop meta must not paint over the controls");
        }
        Assert.True(desktopEdges[6] <= desktopEdges[8], "hero actions must stay above the pinned baseline");
        Assert.InRange(Math.Abs(desktopEdges[7] - desktopBefore[0]), 0, 2);
        Assert.InRange(Math.Abs(desktopEdges[4] - desktopEdges[5]), 0, 2);
    }

    [Fact]
    public async Task SpaceAwareFocalPlacementKeepsDetectedFaceInFrameForAnyAspectRatio()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 1280, Height = 900 }
        });
        // Bleed box is 640x404 (57% capped, hero 332 + 72 bleed).
        await page.SetContentAsync("""
            <style>:root { --primary-color:#00a8ff; --secondary-color:#ff8a3d; --bg-primary:#050914; --bg-secondary:#0a1222; --border-secondary:#26334d; --text-primary:#fff; --text-secondary:#c7d2e4; --text-muted:#8fa0b8; }</style>
            <section id="discoverySpotlight" data-discovery-generation="gen-1" data-discovery-autorotate="false">
              <div id="discoveryAmbient"></div>
              <article class="hero" id="discoveryHero" style="width:1180px;height:332px">
                <div class="hero-stage" id="discoveryStage">
                  <div class="hero-scene active" data-feature="portrait" data-canonical-key="portrait">
                    <div class="hero-artbg"><img src="data:image/svg+xml;utf8,%3Csvg%20xmlns%3D%22http%3A%2F%2Fwww.w3.org%2F2000%2Fsvg%22%20width%3D%222%22%20height%3D%222%22%3E%3Ctitle%3Eportrait%3C%2Ftitle%3E%3C%2Fsvg%3E" alt=""></div>
                    <div class="hero-content"><h3>Portrait</h3></div>
                  </div>
                </div>
                <div class="hero-footer" id="discoveryControls"></div>
              </article>
            </section>
            """);
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = File.ReadAllText(Path.Join(TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "wwwroot", "css", "discovery-spotlight.css"))
        });
        await page.EvaluateAsync("""
            () => {
                window.Image = class {
                    naturalWidth = 0;
                    naturalHeight = 0;
                    set src(value) {
                        this.url = value;
                        const portrait = String(value).includes('portrait');
                        this.naturalWidth = portrait ? 500 : 1000;
                        this.naturalHeight = portrait ? 750 : 1000;
                    }
                    decode() { return Promise.resolve(); }
                };
                window.FaceDetector = class {
                    async detect(img) {
                        const portrait = String(img.url).includes('portrait');
                        return [{ boundingBox: portrait
                            ? { x: 150, y: 60, width: 180, height: 180 }
                            : { x: 400, y: 440, width: 120, height: 120 } }];
                    }
                };
                const uri = name => 'data:image/svg+xml;utf8,' + encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" width="2" height="2"><title>' + name + '</title></svg>');
                window.fetch = async url => ({
                    ok: true,
                    json: async () => String(url).includes('/impressions')
                        ? {}
                        : { stale: false, generationId: 'gen-1', candidates: [
                            { id: 'portrait', canonicalKey: 'portrait', title: 'Portrait', artworkUrl: uri('portrait'), actions: [] },
                            { id: 'square', canonicalKey: 'square', title: 'Square', artworkUrl: uri('square'), actions: [] }
                        ] }
                });
            }
            """);
        await page.AddScriptTagAsync(new PageAddScriptTagOptions
        {
            Content = Read("DeezSpoTag.Web", "wwwroot", "js", "discovery-spotlight.js")
        });
        await page.WaitForSelectorAsync(".hero-slidecount",
            new PageWaitForSelectorOptions { Timeout = 15000 });
        await page.WaitForFunctionAsync(
            "() => !!document.querySelector('.hero-scene.active')?.style.getPropertyValue('--art-focus-y')",
            null, new PageWaitForFunctionOptions { Timeout = 15000 });

        static async Task<double[]> FocalPercents(IPage page) => await page.EvaluateAsync<double[]>("""
            () => {
                const scene = document.querySelector('.hero-scene.active');
                return [parseFloat(scene.style.getPropertyValue('--art-focus-x')),
                    parseFloat(scene.style.getPropertyValue('--art-focus-y'))];
            }
            """);

        // Portrait 500x750, face centre fy=0.20: cover scale 1.28,
        // scaled 640x960 into 640x404. Placing the face at 30% of the
        // box height needs y=12.7% (the old fixed mapping gave ~2%,
        // landing the face at 45% of the box; the 30% CSS default
        // cropped a high face out entirely).
        var portrait = await FocalPercents(page);
        Assert.InRange(portrait[1], 11, 15);
        Assert.InRange(portrait[0], 48, 52);

        // From here, an active scene without focal variables is a
        // visible crop jump waiting to happen (arrows must land on an
        // already-placed slide).
        await page.EvaluateAsync("""
            () => {
                window.__focalViolations = [];
                const record = () => {
                    const scene = document.querySelector('.hero-scene.active');
                    if (scene && !scene.style.getPropertyValue('--art-focus-y'))
                        window.__focalViolations.push(scene.dataset.feature);
                };
                new MutationObserver(record).observe(document.getElementById('discoveryStage'), { subtree: true, attributes: true, childList: true });
            }
            """);

        // Square 1000x1000, face centre fy=0.50: scaled 640x640 into
        // 640x404 needs y=84.2% to land the face at 30% of the box
        // (the old mapping capped at 48% and left it near the bottom).
        await page.Locator(".hero-controls [data-action='next']").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('.hero-scene.active')?.dataset.feature === 'square' && parseFloat(document.querySelector('.hero-scene.active').style.getPropertyValue('--art-focus-y') || 0) > 50",
            null, new PageWaitForFunctionOptions { Timeout = 15000 });
        var square = await FocalPercents(page);
        Assert.InRange(square[1], 82, 87);

        // Shrinking the hero (box 640x336) must recompute placement
        // for the new space: y=(320-0.3*336)/(640-336)=72.1%.
        await page.EvaluateAsync("""
            () => {
                document.getElementById('discoveryHero').style.height = '264px';
                window.dispatchEvent(new Event('resize'));
            }
            """);
        await page.WaitForFunctionAsync(
            "() => parseFloat(document.querySelector('.hero-scene.active').style.getPropertyValue('--art-focus-y') || 100) < 80",
            null, new PageWaitForFunctionOptions { Timeout = 15000 });
        var resized = await FocalPercents(page);
        Assert.InRange(resized[1], 70, 75);

        // Back with the previous arrow: portrait must also arrive
        // already placed, with no active-but-unpositioned moment.
        await page.Locator(".hero-controls [data-action='prev']").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('.hero-scene.active')?.dataset.feature === 'portrait' && parseFloat(document.querySelector('.hero-scene.active').style.getPropertyValue('--art-focus-y') || 0) > 5",
            null, new PageWaitForFunctionOptions { Timeout = 15000 });
        var violations = await page.EvaluateAsync<string[]>("() => window.__focalViolations");
        Assert.Empty(violations);
        var backToPortrait = await FocalPercents(page);
        Assert.InRange(backToPortrait[1], 11, 15);
    }

    [Fact]
    public async Task FixedHeroHeightKeepsControlsAndAllTrendingRowsInViewAcrossSlides()
    {
        var css = Read("DeezSpoTag.Web", "wwwroot", "css", "discovery-spotlight.css");
        Assert.Contains("height: clamp(264px, calc(100dvh - 686px), 332px);", RuleFor(css, ".hero {"), StringComparison.Ordinal);
        Assert.DoesNotContain(".hero-dot", css, StringComparison.Ordinal);
        Assert.Contains("container-type: size;", RuleFor(css, ".hero {"), StringComparison.Ordinal);
        var client = Read("DeezSpoTag.Web", "wwwroot", "js", "discovery-spotlight.js");
        Assert.DoesNotContain("syncHeroHeight", client, StringComparison.Ordinal);
        Assert.DoesNotContain("hero.style.minHeight", client, StringComparison.Ordinal);
        Assert.Contains("fitHeroContent", client, StringComparison.Ordinal);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 1440, Height = 1000 }
        });
        await page.SetContentAsync("""
            <style>:root { --primary-color:#00a8ff; --secondary-color:#ff8a3d; --bg-primary:#050914; --bg-secondary:#0a1222; --bg-tertiary:#101a2e; --bg-quaternary:#16263f; --border-primary:#1c2a44; --border-secondary:#26334d; --text-primary:#fff; --text-secondary:#c7d2e4; --text-muted:#8fa0b8; }</style>
            <main class="main-content" id="mainContent">
              <div class="layout-actions"><div class="profile-menu"><button type="button" class="profile-trigger"><span>DeezSpoTag</span><span class="profile-avatar">DS</span></button></div></div>
              <div class="discovery-ambient" id="discoveryAmbient" aria-hidden="true"></div>
              <header class="header"><div class="spotify-home-greeting">Good afternoon</div><h1 class="welcome-title">Welcome to DeezSpoTag</h1></header>
              <section class="search-section"><div class="search-card"><div class="unified-search-container"><div class="search-input-wrapper"><input class="unified-search-input" placeholder="Search"></div><button type="button" class="unified-search-btn">Search</button></div></div></section>
              <section class="discovery-spotlight" id="discoverySpotlight" data-discovery-generation="gen-1" data-discovery-autorotate="false">
                <div class="home-section-title discovery-section-head"><button type="button" class="discovery-prefs-link" id="discoveryPrefsBtn">Preferences</button></div>
                <div class="hero-shell"><article class="hero" id="discoveryHero" tabindex="0">
                  <div class="hero-stage" id="discoveryStage">
                    <div class="hero-scene active" data-feature="short" data-canonical-key="short">
                      <div class="hero-artbg"><img alt=""></div>
                      <div class="hero-content"><p class="hero-eyebrow">Deezer Discover</p><h3>T-Pain</h3><p class="hero-sub">1 940 637 fans</p><div class="hero-actions"><a class="primary">Explore</a></div><div class="hero-meta">Deezer - Discover</div></div>
                    </div>
                  </div>
                  <div class="hero-footer" id="discoveryControls"></div>
                </article></div>
              </section>
              <section class="home-sections"><div id="home-sections">
                <div class="home-section" id="home-trending">
                  <div class="home-trending-heading"><div class="home-section-title">Trending songs</div><div class="home-trending-providers"><button type="button" class="home-filter-btn">Spotify</button></div></div>
                  <div class="home-trending-grid" id="trendGrid"></div>
                </div>
              </div></section>
            </main>
            """);
        var root = TestSourcePaths.RepositoryRoot;
        foreach (var stylesheet in new[] { "site.css", "home-index.css", "discovery-spotlight.css" })
            await page.AddStyleTagAsync(new PageAddStyleTagOptions
            {
                Content = File.ReadAllText(Path.Join(root, "DeezSpoTag.Web", "wwwroot", "css", stylesheet))
            });
        await page.EvaluateAsync("""
            () => {
                const grid = document.getElementById('trendGrid');
                for (let i = 0; i < 20; i++) {
                    const item = document.createElement('div');
                    item.className = 'home-top-song-item';
                    item.innerHTML = '<div class="home-top-song-item__thumb"><div class="home-top-song-item__placeholder"></div></div><div class="home-top-song-item__info"><div class="home-top-song-item__title">Song Title Example</div><div class="home-top-song-item__album">Artist - Album</div></div>';
                    grid.appendChild(item);
                }
                window.Image = class {
                    naturalWidth = 640;
                    naturalHeight = 640;
                    set src(value) { this.url = value; }
                    decode() { return Promise.resolve(); }
                };
                window.FaceDetector = class { async detect() { return []; } };
                window.fetch = async url => ({
                    ok: true,
                    json: async () => String(url).includes('/impressions')
                        ? {}
                        : { stale: false, generationId: 'gen-1', candidates: [
                            { id: 'short', canonicalKey: 'short', title: 'T-Pain', subtitle: '1 940 637 fans', eyebrow: 'Deezer Discover', sourceLabel: 'Deezer - Discover', artworkUrl: '/a.png', actions: [{ label: 'Explore', href: '#' }] },
                            { id: 'monster', canonicalKey: 'monster', title: "Get Rich Or Die Tryin'- The Original Motion Picture Soundtrack Deluxe Edition", subtitle: '50 Cent', description: 'Rediscover a very long description that wraps across several lines of the hero text column so this slide content block is much taller than the short slide.', eyebrow: 'From your collection', sourceLabel: 'Your music library', artworkUrl: '/b.png', actions: [{ label: 'Open in library', href: '#' }, { label: 'View artist', href: '#' }] }
                        ] }
                });
            }
            """);
        await page.AddScriptTagAsync(new PageAddScriptTagOptions
        {
            Content = Read("DeezSpoTag.Web", "wwwroot", "js", "discovery-spotlight.js")
        });
        await page.WaitForSelectorAsync(".hero-slidecount",
            new PageWaitForSelectorOptions { Timeout = 5000 });
        Assert.Equal("01 / 02", (await page.Locator(".hero-slidecount").TextContentAsync())?.Trim());
        Assert.Equal(0, await page.Locator(".hero-dot").CountAsync());

        static async Task<double[]> Measure(IPage page) => await page.EvaluateAsync<double[]>("""
            () => {
                const rect = selector => document.querySelector(selector).getBoundingClientRect();
                const hero = rect('#discoveryHero');
                const footer = rect('.hero-footer');
                const next = rect('.hero-controls [data-action="next"]');
                const items = document.querySelectorAll('.home-top-song-item');
                const row4Bottom = items[15].getBoundingClientRect().bottom;
                const meta = document.querySelector('.hero-scene.active .hero-meta');
                const metaBottom = !meta || getComputedStyle(meta).display === 'none'
                    ? 0 : meta.getBoundingClientRect().bottom;
                const eyebrow = rect('.hero-scene.active .hero-eyebrow');
                return [innerHeight, hero.height, footer.top, next.top, next.right,
                    row4Bottom, metaBottom, rect('.hero-scene.active .hero-actions').bottom,
                    rect('.home-trending-heading').top, next.bottom, eyebrow.top - hero.top];
            }
            """);

        var shortSlide = await Measure(page);
        await page.Locator(".hero-controls [data-action='next']").ClickAsync();
        await page.WaitForSelectorAsync(".hero-scene.active[data-feature='monster']",
            new PageWaitForSelectorOptions { Timeout = 5000 });
        var longSlide = await Measure(page);

        // Same viewport: hero, footer controls (the fixed strip in the
        // second screenshot) and all four trending rows stay put when
        // the slide changes from short to the longest possible copy.
        Assert.InRange(Math.Abs(shortSlide[1] - longSlide[1]), 0, 1);
        Assert.InRange(Math.Abs(shortSlide[2] - longSlide[2]), 0, 1);
        Assert.InRange(Math.Abs(shortSlide[3] - longSlide[3]), 0, 1);
        Assert.InRange(Math.Abs(shortSlide[4] - longSlide[4]), 0, 1);
        Assert.InRange(Math.Abs(shortSlide[5] - longSlide[5]), 0, 1);
        Assert.True(longSlide[5] <= longSlide[0],
            $"fourth trending row must fit the viewport (bottom {longSlide[5]}px, viewport {longSlide[0]}px)");
        Assert.True(longSlide[7] <= longSlide[9], "long-slide actions must stay above the pinned baseline");
        // Title block (eyebrow offset) is untouched by the slide change,
        // while actions/meta and the controls stay pinned just above
        // the Trending heading/provider-pills row on both slides.
        Assert.InRange(Math.Abs(shortSlide[10] - longSlide[10]), 0, 1);
        foreach (var slide in new[] { shortSlide, longSlide })
        {
            Assert.InRange(slide[8] - slide[6], 8, 20);
            Assert.InRange(slide[8] - slide[9], 8, 20);
            Assert.InRange(Math.Abs(slide[6] - slide[9]), 0, 2);
        }

        await page.SetViewportSizeAsync(1920, 1080);
        var tallViewport = await Measure(page);
        Assert.True(tallViewport[5] <= tallViewport[0],
            $"fourth trending row must fit a taller viewport (bottom {tallViewport[5]}px, viewport {tallViewport[0]}px)");
        Assert.InRange(tallViewport[8] - tallViewport[6], 8, 20);
        Assert.InRange(tallViewport[8] - tallViewport[9], 8, 20);
    }

    [Fact]
    public async Task PreferencesUseWatchlistModalAndAppCheckboxesOnMobile()
    {
        var view = Read("DeezSpoTag.Web", "Views", "Home", "Index.cshtml");
        var client = Read("DeezSpoTag.Web", "wwwroot", "js", "discovery-spotlight.js");
        Assert.Contains("id=\"discoveryPrefsTemplate\"", view, StringComparison.Ordinal);
        Assert.Contains("/MediaManagement?tab=soundtracks-content", view, StringComparison.Ordinal);
        Assert.Contains("DeezSpoTag.ui.showModal", client, StringComparison.Ordinal);
        Assert.Contains("playlist-settings-modal discovery-settings-modal", client, StringComparison.Ordinal);
        Assert.Contains("onClick: () => savePrefs(panel)", client, StringComparison.Ordinal);
        Assert.Contains("return false;", client[client.IndexOf("async function savePrefs", StringComparison.Ordinal)..], StringComparison.Ordinal);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 390, Height = 844 }
        });
        var template = view.Split("<template id=\"discoveryPrefsTemplate\">", 2)[1]
            .Split("</template>", 2)[0];
        var loopStart = template.IndexOf("                @foreach", StringComparison.Ordinal);
        var loopEnd = template.IndexOf("                }\n", loopStart, StringComparison.Ordinal);
        Assert.True(loopStart >= 0 && loopEnd > loopStart);
        template = template.Remove(loopStart, loopEnd + "                }\n".Length - loopStart)
            .Insert(loopStart, "<label class=\"discovery-option\"><input type=\"checkbox\" class=\"discovery-category\" data-category=\"release\"><span>New music by library artists</span></label>");
        await page.SetContentAsync($$"""
            <style>:root { --primary-color: #768de8; --bg-secondary: #222; --bg-tertiary: #333; --text-primary: #fff; --text-muted: #aaa; --border-secondary: #555; }</style>
            <div class="app-modal">
              <div class="app-modal-backdrop"></div>
              <div class="app-modal-dialog playlist-settings-modal discovery-settings-modal">
                <div class="app-modal-header"><h3 class="app-modal-title">Discovery Spotlight preferences</h3><button class="app-modal-close">×</button></div>
                <div class="app-modal-body"><div class="app-modal-content">{{template}}</div></div>
                <div class="app-modal-footer"><button class="app-modal-action">Cancel</button><button class="app-modal-action primary">Save</button></div>
              </div>
            </div>
            """);
        var root = TestSourcePaths.RepositoryRoot;
        foreach (var stylesheet in new[] { "site.css", "discovery-spotlight.css" })
        {
            await page.AddStyleTagAsync(new PageAddStyleTagOptions
            {
                Content = File.ReadAllText(Path.Join(root, "DeezSpoTag.Web", "wwwroot", "css", stylesheet))
            });
        }
        var checkbox = page.Locator("#discoveryPrefEnabled");
        await page.GetByText("Enable Discovery Spotlight").ClickAsync();
        Assert.True(await checkbox.IsCheckedAsync());
        var checkboxSize = await checkbox.EvaluateAsync<double>("element => element.getBoundingClientRect().width");
        Assert.InRange(checkboxSize, 16, 22);
        var accent = await checkbox.EvaluateAsync<string>("element => getComputedStyle(element).accentColor");
        Assert.NotEqual("auto", accent);
        var width = await page.Locator(".discovery-settings-modal").EvaluateAsync<double>("element => element.getBoundingClientRect().width");
        Assert.True(width <= 390, $"preferences modal overflowed the mobile viewport: {width}px");
        Assert.Equal("1fr", await page.Locator(".discovery-categories").EvaluateAsync<string>("element => getComputedStyle(element).gridTemplateColumns.split(' ').length === 1 ? '1fr' : 'multiple'"));
    }

    [Fact]
    public void PreferencesPersistInAppSettingsAndProxyHostsAreAllowListed()
    {
        var settings = Read("DeezSpoTag.Core", "Models", "Settings", "DeezSpoTagSettings.cs");
        Assert.Contains("DiscoverySpotlightEnabled", settings, StringComparison.Ordinal);
        Assert.Contains("DiscoverySpotlightRotationSeconds", settings, StringComparison.Ordinal);
        Assert.Contains("DiscoverySpotlightCategories", settings, StringComparison.Ordinal);

        var service = Read("DeezSpoTag.Web", "Services", "DiscoverySpotlight", "DiscoverySpotlightService.cs");
        Assert.Contains("LibraryRecommendationService", service, StringComparison.Ordinal);
        Assert.Contains("MelodayService", service, StringComparison.Ordinal);
        Assert.Contains("SourceSection", service, StringComparison.Ordinal);
        Assert.Contains("SelectDailyPlaylistStation", service, StringComparison.Ordinal);
        Assert.Contains("today's complete playlist", service, StringComparison.Ordinal);
        Assert.Contains("Open today's playlist", service, StringComparison.Ordinal);
        Assert.Contains("TimeSpan.FromHours(4)", service, StringComparison.Ordinal);
        Assert.Contains("IsQuietHours", service, StringComparison.Ordinal);
        Assert.Contains("Random.Shared.Next()", service, StringComparison.Ordinal);
        Assert.Contains("rotationSeed", service, StringComparison.Ordinal);

        var proxy = Read("DeezSpoTag.Web", "Controllers", "Api", "ExternalImagesApiController.cs");
        Assert.Contains("e-cdns-images.dzcdn.net", proxy, StringComparison.Ordinal);
        Assert.Contains("pickasso.spotifycdn.com", proxy, StringComparison.Ordinal);
        Assert.Contains(".mzstatic.com", proxy, StringComparison.Ordinal);
        Assert.Contains("i.ytimg.com", proxy, StringComparison.Ordinal);
    }
}
