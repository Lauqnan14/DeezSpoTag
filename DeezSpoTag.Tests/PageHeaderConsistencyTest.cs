using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Guards the shared workspace page-header contract introduced for the
/// Futuristic Dark Glassmorphism redesign:
///
/// - Other top-level pages opt in via .page-header / .page-header__title /
///   .page-header__subtitle in site.css (one title scale, subtitle gap and
///   outer spacing), or align their existing hero title to the same scale
///   (Library index, Statistics, About, Shazam results, Search). Headers
///   remain plain rather than receiving a decorative background panel.
/// - Home is deliberately NOT part of the contract: it keeps .header /
///   .welcome-title and home-index.css untouched.
/// - Sticky/scroll behaviour is preserved: AutoTag and Search keep their
///   window-scrolling sticky shells (.main-content.*-sticky-enabled), the
///   runtime-measured offsets, and Activities keeps its sticky Downloads
///   panel. Header sizing must never be "fixed" by changing scroll owners.
/// </summary>
public sealed class PageHeaderConsistencyTest
{
    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Join(TestSourcePaths.RepositoryRoot, Path.Join(parts)));

    private static string SiteCss => Read("DeezSpoTag.Web", "wwwroot", "css", "site.css");

    private static string RuleFor(string css, string selector)
    {
        var ruleAt = css.IndexOf(selector, StringComparison.Ordinal);
        Assert.True(ruleAt >= 0, $"CSS selector is missing: {selector}");

        var ruleEnd = css.IndexOf('}', ruleAt);
        Assert.True(ruleEnd > ruleAt, $"CSS rule is not closed: {selector}");
        return css.Substring(ruleAt, ruleEnd - ruleAt + 1);
    }

    [Fact]
    public void SharedPageHeaderContractDefinesOneTitleScaleAndSpacing()
    {
        var header = RuleFor(SiteCss, ".page-header {");
        Assert.Contains("margin-bottom: 24px;", header, StringComparison.Ordinal);

        var title = RuleFor(SiteCss, ".page-header__title {");
        Assert.Contains("font-family: -apple-system, BlinkMacSystemFont, \"Segoe UI\", Roboto, Oxygen, Ubuntu, Cantarell, sans-serif;", title, StringComparison.Ordinal);
        Assert.Contains("font-size: clamp(28px, 4vw, 36px);", title, StringComparison.Ordinal);
        Assert.Contains("font-weight: 700;", title, StringComparison.Ordinal);
        Assert.Contains("line-height: 1.15;", title, StringComparison.Ordinal);
        Assert.Contains("margin: 0 0 8px;", title, StringComparison.Ordinal);
        Assert.Contains("color: var(--text-primary);", title, StringComparison.Ordinal);

        var subtitle = RuleFor(SiteCss, ".page-header__subtitle {");
        Assert.Contains("margin: 0;", subtitle, StringComparison.Ordinal);
        Assert.Contains("font-size: 14px;", subtitle, StringComparison.Ordinal);
        Assert.Contains("line-height: 1.5;", subtitle, StringComparison.Ordinal);
    }

    [Fact]
    public void HomeKeepsItsOwnHeaderAndDoesNotOptIntoTheSharedContract()
    {
        var home = Read("DeezSpoTag.Web", "Views", "Home", "Index.cshtml");
        Assert.Contains("<h1 class=\"welcome-title\">Welcome to DeezSpoTag</h1>", home, StringComparison.Ordinal);
        Assert.DoesNotContain("page-header__title", home, StringComparison.Ordinal);

        // The legacy globals Home depends on stay byte-equivalent in meaning:
        // the shared contract was added alongside them, not by editing them.
        var welcomeTitle = RuleFor(SiteCss, ".welcome-title {");
        Assert.Contains("font-size: clamp(24px, 6vw, 36px);", welcomeTitle, StringComparison.Ordinal);
        Assert.Contains("margin-bottom: 20px;", welcomeTitle, StringComparison.Ordinal);
        Assert.Contains("color: var(--primary-color);", welcomeTitle, StringComparison.Ordinal);

        var homeCss = Read("DeezSpoTag.Web", "wwwroot", "css", "home-index.css");
        var homeTitle = RuleFor(homeCss, ".welcome-title {");
        Assert.Contains("font-size: 36px;", homeTitle, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Settings", "Index.cshtml")]
    [InlineData("Activities", "Index.cshtml")]
    [InlineData("MediaManagement", "Index.cshtml")]
    [InlineData("SpotifyBrowse", "Index.cshtml")]
    [InlineData("SpotifyBrowse", "PopularRadio.cshtml")]
    [InlineData("Categories", "Index.cshtml")]
    [InlineData("AutoTag", "Index.cshtml")]
    [InlineData("Search", "Index.cshtml")]
    [InlineData("Statistics", "Index.cshtml")]
    [InlineData("About", "Index.cshtml")]
    [InlineData("Shazam", "Results.cshtml")]
    [InlineData("Library", "Index.cshtml")]
    [InlineData("Library", "Artist.cshtml")]
    [InlineData("Library", "Album.cshtml")]
    [InlineData("Library", "TrackAnalysis.cshtml")]
    [InlineData("Artist", "Index.cshtml")]
    [InlineData("Tracklist", "Index.cshtml")]
    [InlineData("Login", "Index.cshtml")]
    [InlineData("Login", "InfoArl.cshtml")]
    [InlineData("Home", "Connect.cshtml")]
    public void WorkspacePagesOptInToTheSharedPageHeader(string folder, string file)
    {
        var view = Read("DeezSpoTag.Web", "Views", folder, file);
        Assert.Contains("page-header__title", view, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsHeaderUsesTheContractInsteadOfInlineAndNegativeMargins()
    {
        var settings = Read("DeezSpoTag.Web", "Views", "Settings", "Index.cshtml");
        Assert.Contains("<h1 class=\"page-header__title\">Settings</h1>", settings, StringComparison.Ordinal);
        Assert.DoesNotContain("margin-top: -16px", settings, StringComparison.Ordinal);
        Assert.DoesNotContain("<h1 style=", settings, StringComparison.Ordinal);
    }

    [Fact]
    public void PagesNoLongerDuplicateTheirOwnWelcomeTitleRules()
    {
        var mediaManagement = Read("DeezSpoTag.Web", "Views", "MediaManagement", "Index.cshtml");
        Assert.DoesNotContain(".welcome-title {", mediaManagement, StringComparison.Ordinal);

        var spotifyBrowse = Read("DeezSpoTag.Web", "Views", "SpotifyBrowse", "Index.cshtml");
        Assert.DoesNotContain(".welcome-title {", spotifyBrowse, StringComparison.Ordinal);

        var categories = Read("DeezSpoTag.Web", "Views", "Categories", "Index.cshtml");
        Assert.DoesNotContain(".categories-title", categories, StringComparison.Ordinal);

        var popularRadio = Read("DeezSpoTag.Web", "Views", "SpotifyBrowse", "PopularRadio.cshtml");
        Assert.DoesNotContain(".popular-radio-title", popularRadio, StringComparison.Ordinal);
    }

    [Fact]
    public void PageHeadersShareTheTitleHierarchyWithoutChangingLibraryAndShazamContent()
    {
        // Typography lives only in the central contract (site.css); these
        // pages opt in via markup and keep no local title rules.
        var libraryCss = Read("DeezSpoTag.Web", "wwwroot", "css", "library.css");
        Assert.DoesNotContain(".index-hero__title {", libraryCss, StringComparison.Ordinal);
        var indexHero = RuleFor(libraryCss, ".index-hero {");
        Assert.Contains("margin-bottom: 24px;", indexHero, StringComparison.Ordinal);

        var statistics = Read("DeezSpoTag.Web", "Views", "Statistics", "Index.cshtml");
        Assert.Contains("page-header__title", statistics, StringComparison.Ordinal);
        Assert.DoesNotContain(".statistics-hero-title {", statistics, StringComparison.Ordinal);

        var about = Read("DeezSpoTag.Web", "Views", "About", "Index.cshtml");
        Assert.Contains("page-header__title", about, StringComparison.Ordinal);
        Assert.DoesNotContain(".about-title {", about, StringComparison.Ordinal);

        var shazamCss = Read("DeezSpoTag.Web", "wwwroot", "css", "shazam.css");
        Assert.DoesNotContain(".shz-title {", shazamCss, StringComparison.Ordinal);
        Assert.DoesNotContain("font-size: 24px", shazamCss, StringComparison.Ordinal);
    }

    [Fact]
    public void AboutSubtitleNamesTheProjectInspirations()
    {
        var about = Read("DeezSpoTag.Web", "Views", "About", "Index.cshtml");
        Assert.Contains("Inspirations for the DeezSpoTag project", about, StringComparison.Ordinal);
        Assert.DoesNotContain("DeezSpoTag exists because of open-source maintainers", about, StringComparison.Ordinal);
        Assert.DoesNotContain("This page credits the projects and creators referenced", about, StringComparison.Ordinal);
    }

    [Fact]
    public void AboutReferencesTrackRemovedAndRenamedProjects()
    {
        var about = Read("DeezSpoTag.Web", "Views", "About", "Index.cshtml");

        // SpotiFLAC was removed from GitHub; its mobile successor is Mornye.
        Assert.DoesNotContain("SpotiFLAC Desktop", about, StringComparison.Ordinal);
        Assert.DoesNotContain("afkarxyz/SpotiFLAC", about, StringComparison.Ordinal);
        Assert.DoesNotContain("SPotiFLAC Mobile", about, StringComparison.Ordinal);
        Assert.DoesNotContain("zarzet/SpotiFLAC-Mobile", about, StringComparison.Ordinal);
        Assert.Contains("Project = \"Mornye\"", about, StringComparison.Ordinal);
        Assert.Contains("https://github.com/mornyeapp/Mornye", about, StringComparison.Ordinal);

        // Renamed projects and canonical locations verified by following redirects.
        Assert.Contains("Project = \"Kima Hub\"", about, StringComparison.Ordinal);
        Assert.Contains("https://github.com/Chevron7Locked/kima-hub", about, StringComparison.Ordinal);
        Assert.DoesNotContain("Chevron7Locked/lidify", about, StringComparison.Ordinal);
        Assert.Contains("https://github.com/akashrchandran/syrics-web\"", about, StringComparison.Ordinal);
        Assert.DoesNotContain("syrics-web-react", about, StringComparison.Ordinal);
        Assert.Contains("https://github.com/shazamio/ShazamIO", about, StringComparison.Ordinal);
        Assert.Contains("https://github.com/SyngUp/wrapper", about, StringComparison.Ordinal);
    }

    [Fact]
    public void AboutAndReadmeCreditTheSameCurrentSources()
    {
        var about = Read("DeezSpoTag.Web", "Views", "About", "Index.cshtml");
        var readme = Read("README.md");

        foreach (var (project, url) in new[]
        {
            ("Amazon Music API", "https://github.com/notdeltaxd/Amazon-Music-API"),
            ("Crate", "https://github.com/TheOutdoorProgrammer/crate"),
            ("scdl", "https://github.com/imthaghost/scdl"),
            ("SongMirror", "https://github.com/ahnafnafee/songmirror"),
            ("soundcli", "https://github.com/baairon/soundcli")
        })
        {
            Assert.Contains($"Project = \"{project}\"", about, StringComparison.Ordinal);
            Assert.Contains(url, about, StringComparison.Ordinal);
            Assert.Contains($"**{project}**", readme, StringComparison.Ordinal);
        }

        Assert.Contains("**Mornye**", readme, StringComparison.Ordinal);
        Assert.Contains("**Kima Hub**", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("**lidify**", readme, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CollapsedSettingsSectionsHaveUniformHeight()
    {
        var settingsCss = Read("DeezSpoTag.Web", "wwwroot", "css", "settings.css");
        Assert.DoesNotContain("#download-settings", settingsCss, StringComparison.Ordinal);

        var view = Read("DeezSpoTag.Web", "Views", "Settings", "Index.cshtml");
        var styleStart = view.IndexOf("<style>", StringComparison.Ordinal);
        var styleEnd = view.IndexOf("</style>", styleStart, StringComparison.Ordinal);
        Assert.True(styleStart >= 0 && styleEnd > styleStart, "Settings inline style block is missing.");
        var inlineCss = view.Substring(styleStart + "<style>".Length, styleEnd - styleStart - "<style>".Length);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = 1200, Height = 800 }
        });
        await page.SetContentAsync("""
            <div class="settings-page"><div class="settings-width">
              <div class="settings-section" id="download-settings">
                <div class="settings-header">Download Settings</div>
                <div class="settings-content"><p>Source</p></div>
              </div>
              <div class="settings-section" id="soulseek-settings">
                <div class="settings-header">Soulseek</div>
                <div class="settings-content"><p>Search timeout</p></div>
              </div>
            </div></div>
            """);
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = settingsCss });
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = inlineCss });
        var heights = await page.EvaluateAsync<double[]>("""
            () => [...document.querySelectorAll('.settings-section')].map(section => section.getBoundingClientRect().height)
            """);
        Assert.Equal(2, heights.Length);
        Assert.True(Math.Abs(heights[0] - heights[1]) <= 2,
            $"Collapsed Download Settings ({heights[0]}px) must match other sections ({heights[1]}px).");
    }

    [Fact]
    public void NonStickyWorkspaceHeadersHaveNoBackingInEitherMode()
    {
        // The agreed treatment is plain headers everywhere: no fill, border,
        // radius or padding on the header box itself, glass on or off.
        // Library counts and the Statistics badge remain content inside
        // their headers; they do not bring a surface with them.
        void AssertPlain(string rule)
        {
            Assert.DoesNotContain("background:", rule, StringComparison.Ordinal);
            Assert.DoesNotContain("border:", rule, StringComparison.Ordinal);
            Assert.DoesNotContain("border-radius:", rule, StringComparison.Ordinal);
            Assert.DoesNotContain("box-shadow:", rule, StringComparison.Ordinal);
        }

        AssertPlain(RuleFor(SiteCss, ".page-header {"));
        Assert.DoesNotContain("padding: 18px", RuleFor(SiteCss, ".page-header {"), StringComparison.Ordinal);

        var statistics = Read("DeezSpoTag.Web", "Views", "Statistics", "Index.cshtml");
        AssertPlain(RuleFor(statistics, ".statistics-hero {"));

        var about = Read("DeezSpoTag.Web", "Views", "About", "Index.cshtml");
        AssertPlain(RuleFor(about, ".about-hero {"));

        var shazamCss = Read("DeezSpoTag.Web", "wwwroot", "css", "shazam.css");
        AssertPlain(RuleFor(shazamCss, ".shz-header {"));

        var libraryCss = Read("DeezSpoTag.Web", "wwwroot", "css", "library.css");
        AssertPlain(RuleFor(libraryCss, ".index-hero {"));

        // Glass must not reintroduce a panel behind plain headers or
        // AutoTag. Search alone retains its scroll-masking backing.
        var glass = Read("DeezSpoTag.Web", "wwwroot", "css", "futuristic-glass.css");
        foreach (var selector in new[]
        {
            "html.glass-futuristic .page-header",
            "html.glass-futuristic .index-hero",
            "html.glass-futuristic .statistics-hero",
            "html.glass-futuristic .about-hero",
            "html.glass-futuristic .shz-header",
            "html.glass-futuristic .autotag-sticky-shell"
        })
        {
            Assert.DoesNotContain(selector, glass, StringComparison.Ordinal);
        }
        Assert.Contains("html.glass-futuristic .search-sticky-shell {", glass, StringComparison.Ordinal);
    }

    [Fact]
    public void AutoTagStickyHeaderAndTabsStayUnpaintedInBothModes()
    {
        var css = Read("DeezSpoTag.Web", "wwwroot", "css", "autotag.css");
        var shell = RuleFor(css, ".autotag-sticky-shell {");
        Assert.Contains("position: sticky;", shell, StringComparison.Ordinal);
        Assert.Contains("top: 0;", shell, StringComparison.Ordinal);
        Assert.DoesNotContain("background:", shell, StringComparison.Ordinal);
        Assert.DoesNotContain("backdrop-filter:", shell, StringComparison.Ordinal);
        var tabs = RuleFor(css, ".autotag-sticky-shell #autotagTabs {");
        Assert.Contains("background: transparent;", tabs, StringComparison.Ordinal);

        var glass = Read("DeezSpoTag.Web", "wwwroot", "css", "futuristic-glass.css");
        Assert.DoesNotContain("html.glass-futuristic .autotag-sticky-shell", glass, StringComparison.Ordinal);
        Assert.Contains("html.glass-futuristic .search-sticky-shell {", glass, StringComparison.Ordinal);
    }

    [Fact]
    public void WorkspaceShellsShareTheSameHeaderOriginWithoutChangingHomeOrDetailLayouts()
    {
        var origin = RuleFor(SiteCss, "#mainContent > :is(");
        foreach (var shell in new[]
        {
            ".settings-page", ".about-page", ".library-index", ".autotag-page",
            ".statistics-container", ".activities-container", ".shz-shell",
            ".platform-login-shell"
        })
        {
            Assert.Contains(shell, origin, StringComparison.Ordinal);
        }
        Assert.Contains("padding-top: 0;", origin, StringComparison.Ordinal);
        Assert.Contains("padding-left: 0;", origin, StringComparison.Ordinal);
        Assert.DoesNotContain(".artist-page", origin, StringComparison.Ordinal);
        Assert.DoesNotContain(".auth-main-content", origin, StringComparison.Ordinal);
        Assert.DoesNotContain(".home-page", origin, StringComparison.Ordinal);
        Assert.Contains("#mainContent > .container-fluid:has(> .page-header) {", SiteCss, StringComparison.Ordinal);
        Assert.Contains("padding-top: 0;", RuleFor(SiteCss, "#mainContent > .search-sticky-shell {"), StringComparison.Ordinal);
    }

    [Fact]
    public void PlatformLoginDoesNotPaintOverTheAppThemeOrForceASecondScrollbar()
    {
        var login = Read("DeezSpoTag.Web", "Views", "Login", "Index.cshtml");
        var shell = RuleFor(login, ".platform-login-shell {");
        Assert.Contains("background: transparent;", shell, StringComparison.Ordinal);
        Assert.DoesNotContain("radial-gradient", shell, StringComparison.Ordinal);
        Assert.DoesNotContain("background: var(--bg-primary);", RuleFor(login, ".fixed-footer {"), StringComparison.Ordinal);
        Assert.DoesNotContain("scrollbar-gutter: stable;", login, StringComparison.Ordinal);
        Assert.DoesNotContain("overflow-y: scroll;", login, StringComparison.Ordinal);
    }

    [Fact]
    public void EditorAuthAndDetailHeadersFollowTheSharedTypeHierarchy()
    {
        var login = Read("DeezSpoTag.Web", "Views", "Login", "Index.cshtml");
        Assert.Contains("<h1 class=\"page-header__title\">Login</h1>", login, StringComparison.Ordinal);
        Assert.DoesNotContain("text-5xl", login.Split('\n')[123], StringComparison.Ordinal);

        var arl = Read("DeezSpoTag.Web", "Views", "Login", "InfoArl.cshtml");
        Assert.Contains("<h1 class=\"page-header__title\">How do I get my own ARL?</h1>", arl, StringComparison.Ordinal);

        var lrcCss = Read("DeezSpoTag.Web", "wwwroot", "css", "lrc-editor.css");
        var lrcTitle = RuleFor(lrcCss, ".lrc-title {");
        Assert.Contains("font-size: 28px;", lrcTitle, StringComparison.Ordinal);
        Assert.Contains("font-weight: 700;", lrcTitle, StringComparison.Ordinal);

        var quickTagView = Read("DeezSpoTag.Web", "Views", "AutoTag", "QuickTag.cshtml");
        Assert.Contains("<h1 class=\"qt-page-title\">Tag Editor</h1>", quickTagView, StringComparison.Ordinal);
        var quickTagCss = Read("DeezSpoTag.Web", "wwwroot", "css", "quicktag.css");
        Assert.Contains("font-weight: 700;", RuleFor(quickTagCss, ".qt-page-title {"), StringComparison.Ordinal);

        var connect = Read("DeezSpoTag.Web", "Views", "Home", "Connect.cshtml");
        Assert.Contains("<h1 class=\"page-header__title\">Connect Test</h1>", connect, StringComparison.Ordinal);

        var authLogin = Read("DeezSpoTag.Web", "Areas", "Identity", "Pages", "Account", "Login.cshtml");
        Assert.Contains("auth-title page-header__title", authLogin, StringComparison.Ordinal);
        var authLogout = Read("DeezSpoTag.Web", "Areas", "Identity", "Pages", "Account", "Logout.cshtml");
        Assert.Contains("auth-title page-header__title", authLogout, StringComparison.Ordinal);

        var artistHeroCss = Read("DeezSpoTag.Web", "wwwroot", "css", "library-artist-hero.css");
        Assert.Contains(
            "clamp(32px, 4vw, 48px)",
            RuleFor(artistHeroCss, ".artist-page .hero-modern__name {"),
            StringComparison.Ordinal);

        var libraryCss = Read("DeezSpoTag.Web", "wwwroot", "css", "library.css");
        Assert.Contains("clamp(28px, 4vw, 48px)", RuleFor(libraryCss, ".album-hero__title {"), StringComparison.Ordinal);
        // Only the <=768px size exception remains for this heading.
        var trackAnalysisMedia = RuleFor(libraryCss, ".track-analysis-header h1 {");
        Assert.Contains("font-size:", trackAnalysisMedia, StringComparison.Ordinal);
        Assert.DoesNotContain("font-weight:", trackAnalysisMedia, StringComparison.Ordinal);
        var trackAnalysis = Read("DeezSpoTag.Web", "Views", "Library", "TrackAnalysis.cshtml");
        Assert.Contains("class=\"page-header__title\"", trackAnalysis, StringComparison.Ordinal);

        var catalogueArtist = Read("DeezSpoTag.Web", "Views", "Artist", "Index.cshtml");
        Assert.Contains("clamp(32px, 4vw, 48px)", RuleFor(catalogueArtist, ".artist-hero__title {"), StringComparison.Ordinal);

        var tracklist = Read("DeezSpoTag.Web", "Views", "Tracklist", "Index.cshtml");
        Assert.Contains("clamp(32px, 4vw, 48px)", RuleFor(tracklist, ".tracklist-info h1 {"), StringComparison.Ordinal);
    }

    [Fact]
    public void GlassModeUnifiesHeaderSurfacesAndKeepsActionButtonsLegible()
    {
        var glass = Read("DeezSpoTag.Web", "wwwroot", "css", "futuristic-glass.css");

        // AutoTag joins the plain headers; Search still masks its scrolling
        // content under the pinned shell.
        Assert.DoesNotContain("html.glass-futuristic .page-header", glass, StringComparison.Ordinal);
        Assert.DoesNotContain("html.glass-futuristic .index-hero", glass, StringComparison.Ordinal);
        Assert.DoesNotContain("html.glass-futuristic .autotag-sticky-shell", glass, StringComparison.Ordinal);
        Assert.Contains("html.glass-futuristic .search-sticky-shell {", glass, StringComparison.Ordinal);
        Assert.Contains("background: var(--glass-card) !important;", glass, StringComparison.Ordinal);

        // Action chips are lightened toward white in glass mode (contrast
        // was as low as 2.0:1 in the indigo theme), with AMOLED Inverse
        // explicitly keeping its stark chip.
        var chip = RuleFor(glass, "html.glass-futuristic .action-btn {");
        Assert.Contains("color-mix(in srgb, var(--text-secondary) 72%, white 28%)", chip, StringComparison.Ordinal);
        Assert.Contains("font-weight: 600;", chip, StringComparison.Ordinal);
        Assert.Contains(
            "html.glass-futuristic[data-theme=\"amoled-inverse\"] .action-btn {",
            glass,
            StringComparison.Ordinal);

        // The 16% primary mix dragged .btn-primary into its own text colour.
        Assert.DoesNotContain("var(--primary-color) 16%", glass, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowIsTheOnlyPageScrollOwnerAndStickyShellsNeedNoTopbarHack()
    {
        // The shared layout must not trap sticky elements inside an
        // overflow:auto ancestor which grows with the entire page.
        var layout = Read("DeezSpoTag.Web", "Views", "Shared", "_Layout.cshtml");
        var main = RuleFor(layout, "        .main-content {\n            flex: 1;");
        Assert.Contains("overflow-y: visible;", main, StringComparison.Ordinal);
        var mainCss = RuleFor(SiteCss, ".main-content {");
        Assert.Contains("overflow-y: visible;", mainCss, StringComparison.Ordinal);
        Assert.Contains("overflow-x: clip;", SiteCss, StringComparison.Ordinal);
        Assert.DoesNotContain("overflow-x: hidden;", SiteCss, StringComparison.Ordinal);

        // Search: title/tabs pin at window top; shell height still drives
        // the Soulseek side panel and its bounded result columns.
        var search = Read("DeezSpoTag.Web", "Views", "Search", "Index.cshtml");
        Assert.Contains(".search-sticky-shell {\n    position: sticky;\n    top: 0;", search, StringComparison.Ordinal);
        Assert.Contains("initializeSearchStickyShell", search, StringComparison.Ordinal);
        Assert.Contains("--search-shell-height", search, StringComparison.Ordinal);
        Assert.Contains("mainContent.style.setProperty('--search-shell-height',", search, StringComparison.Ordinal);
        Assert.DoesNotContain("page.style.setProperty('--search-shell-height',", search, StringComparison.Ordinal);
        Assert.Contains("observer.observe(page);", search, StringComparison.Ordinal);
        Assert.Contains("overflow-y: auto;", search, StringComparison.Ordinal);
        Assert.Contains("window.addEventListener('scroll'", search, StringComparison.Ordinal);
        Assert.DoesNotContain("search-sticky-enabled", search, StringComparison.Ordinal);
        Assert.DoesNotContain("search-sticky-top", search, StringComparison.Ordinal);
        Assert.DoesNotContain(".main-content > .topbar", search, StringComparison.Ordinal);
        Assert.Contains("<h1 class=\"page-header__title\">@(soundtrackMode", search, StringComparison.Ordinal);

        // AutoTag is pure CSS sticky; no dead topbar measurement,
        // class mutation, or resize listeners needed.
        var autotagCss = Read("DeezSpoTag.Web", "wwwroot", "css", "autotag.css");
        Assert.Contains(".autotag-sticky-shell {\n    position: sticky;\n    top: 0;", autotagCss, StringComparison.Ordinal);
        Assert.DoesNotContain("autotag-sticky-enabled", autotagCss, StringComparison.Ordinal);
        Assert.DoesNotContain("--autotag-sticky-top", autotagCss, StringComparison.Ordinal);
        var autotagJs = Read("DeezSpoTag.Web", "wwwroot", "js", "autotag.js");
        Assert.DoesNotContain("initializeAutoTagStickyShell", autotagJs, StringComparison.Ordinal);
        Assert.DoesNotContain(".main-content > .topbar", autotagJs, StringComparison.Ordinal);

        // Activities: the Downloads panel keeps its own sticky positioning
        // within its existing tab; the header alignment does not opt it
        // into either of the old page-specific scroll handoffs.
        var activities = Read("DeezSpoTag.Web", "Views", "Activities", "Index.cshtml");
        Assert.Contains(".downloads-tab .downloads-sticky {\n    position: sticky;", activities, StringComparison.Ordinal);
        Assert.DoesNotContain("activities-sticky-enabled", activities, StringComparison.Ordinal);
    }
}
