using System;
using System.IO;
using Microsoft.Playwright;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class AppleMusicIconThemeTest
{
    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Join(TestSourcePaths.RepositoryRoot, Path.Join(parts)));

    [Fact]
    public async System.Threading.Tasks.Task AppleIconsFollowSurfaceAndLiveThemeChanges()
    {
        var site = Read("DeezSpoTag.Web", "wwwroot", "js", "site.js");
        var start = site.IndexOf("    resolvePlatformIcon(platformId, fallbackIcon = '') {", StringComparison.Ordinal);
        var end = site.IndexOf("\n    getPlatformDisplayOrder(", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = ["--no-sandbox", "--disable-dev-shm-usage"]
        });
        await using var page = await browser.NewPageAsync();
        await page.SetContentAsync("""
            <style>
              :root { --bg-quaternary: #152138; }
              :root[data-theme="amoled-inverse"] { --bg-quaternary: #dcdcdc; }
            </style>
            <img data-platform-icon="applemusic" src="/images/icons/applemusic-dark.png">
            <img data-platform-icon="tidal" src="/images/icons/tidal-light.png">
            """);
        var results = await page.EvaluateAsync<string[]>($$"""
            () => {
                const app = {
                    normalizePlatformId: id => String(id || '').trim().toLowerCase(),
                    platformIconMap: {},
            {{site[start..end]}}
                };
                const apple = document.querySelector('[data-platform-icon="applemusic"]');
                const tidal = document.querySelector('[data-platform-icon="tidal"]');
                app.updateThemedPlatformIcons();
                const dark = [apple.getAttribute('src'), tidal.getAttribute('src')];
                document.documentElement.dataset.theme = 'amoled-inverse';
                app.updateThemedPlatformIcons();
                const light = [apple.getAttribute('src'), tidal.getAttribute('src')];
                document.documentElement.dataset.theme = 'blue';
                app.updateThemedPlatformIcons();
                return [...dark, ...light, apple.getAttribute('src'),
                    app.resolvePlatformIcon('apple'), app.resolvePlatformIcon('apple-music')];
            }
            """);
        Assert.Equal([
            "/images/icons/applemusic-dark.png", "/images/icons/tidal-light.png",
            "/images/icons/applemusic-light.png", "/images/icons/tidal-dark.png",
            "/images/icons/applemusic-dark.png", "/images/icons/applemusic-dark.png",
            "/images/icons/applemusic-dark.png"
        ], results);
    }

    [Fact]
    public void AllAppleIconSourcesUseTheSharedThemeHook()
    {
        var root = Path.Join(TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web");
        foreach (var name in new[] { "applemusic-light.png", "applemusic-dark.png" })
            Assert.True(File.Exists(Path.Join(root, "wwwroot", "images", "icons", name)), name);

        var login = Read("DeezSpoTag.Web", "Views", "Login", "Index.cshtml");
        Assert.Contains("data-platform-icon=\"applemusic\"", login, StringComparison.Ordinal);
        Assert.Contains("picture.dataset.platformIcon = 'applemusic'", login, StringComparison.Ordinal);
        Assert.Contains("resolvePlatformIcon('applemusic')", login, StringComparison.Ordinal);

        var registry = Read("DeezSpoTag.Web", "Controllers", "Api", "PlatformRegistryApiController.cs");
        var favorites = Read("DeezSpoTag.Web", "Services", "Favorites", "AppleMusicFavoritesService.cs");
        Assert.Contains("/images/icons/applemusic-dark.png", registry, StringComparison.Ordinal);
        Assert.Contains("/images/icons/applemusic-dark.png", favorites, StringComparison.Ordinal);

        foreach (var script in new[] { "home-index.js", "auto-playlists.js", "library-watchlists.js", "autotag.js" })
        {
            var source = Read("DeezSpoTag.Web", "wwwroot", "js", script);
            Assert.Contains("applemusic-dark.png", source, StringComparison.Ordinal);
            Assert.True(source.Contains("data-platform-icon=\"applemusic\"", StringComparison.Ordinal)
                || source.Contains("dataset.platformIcon = \"applemusic\"", StringComparison.Ordinal),
                $"{script} must mark dynamically rendered Apple icons for theme changes.");
        }
        var library = Read("DeezSpoTag.Web", "wwwroot", "js", "library.js");
        Assert.Contains("resolvePlatformIcon?.('applemusic', provider.iconPath)", library, StringComparison.Ordinal);
        Assert.Contains("icon.dataset.platformIcon = 'applemusic'", library, StringComparison.Ordinal);

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (!file.EndsWith(".js", StringComparison.Ordinal) && !file.EndsWith(".cshtml", StringComparison.Ordinal)
                && !file.EndsWith(".cs", StringComparison.Ordinal)) continue;
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)) continue;
            Assert.DoesNotContain("apple-music.png", File.ReadAllText(file), StringComparison.Ordinal);
        }
    }
}
