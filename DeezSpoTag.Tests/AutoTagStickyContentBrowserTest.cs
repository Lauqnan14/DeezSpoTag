using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Browser regression for the AutoTag scroll boundary using the actual
/// AutoTag CSS and page-top measurement against a small fixture. The tab
/// content is its own scroll region directly below the transparent sticky
/// header, so overflow clipping enforces the divider on every frame.
/// </summary>
public sealed class AutoTagStickyContentBrowserTest
{
    [Theory]
    [InlineData(1440, 900)]
    [InlineData(390, 844)]
    public async Task TabContentScrollsInsideRegionBelowTransparentHeader(int width, int height)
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
            ViewportSize = new ViewportSize { Width = width, Height = height }
        });
        await page.SetContentAsync("""
            <div style="height:180px">Shared layout above the page</div>
            <div class="autotag-page">
                <div class="autotag-sticky-shell" id="autotagStickyShell">
                    <div class="autotag-hero">
                        <div class="autotag-hero-copy"><h1>AutoTag</h1><p>Configure tagging</p></div>
                        <div class="autotag-hero-actions"><button>Save Preferences</button></div>
                    </div>
                    <ul id="autotagTabs"><li>Profiles</li><li>Folders</li></ul>
                </div>
                <div id="autotagTabsContent">
                    <div style="height:2400px">Panel content</div>
                </div>
            </div>
            """);
        var root = TestSourcePaths.RepositoryRoot;
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = File.ReadAllText(Path.Join(root, "DeezSpoTag.Web", "wwwroot", "css", "autotag.css"))
        });
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = File.ReadAllText(Path.Join(root, "DeezSpoTag.Web", "wwwroot", "css", "futuristic-glass.css"))
        });
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = "body { margin: 0; } #autotagTabs { height: 45px; } .autotag-hero { height: 110px; }"
        });
        var source = File.ReadAllText(Path.Join(root, "DeezSpoTag.Web", "wwwroot", "js", "autotag.js"));
        var start = source.IndexOf("    function setupAutoTagScrollRegion() {", StringComparison.Ordinal);
        var end = source.IndexOf("    setupAutoTagScrollRegion();", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "AutoTag scroll-region setup is missing");
        await page.EvaluateAsync("(() => {" + source.Substring(start, end - start) + "setupAutoTagScrollRegion(); })()");
        await page.WaitForFunctionAsync(
            "() => document.documentElement.style.getPropertyValue('--autotag-page-top') !== ''");

        foreach (var glass in new[] { true, false })
        {
            await page.EvaluateAsync("(glass) => document.documentElement.classList.toggle('glass-futuristic', glass)", glass);
            var initial = await ReadState(page);
            Assert.Equal(0, initial.ScrollY);
            Assert.Equal("auto", initial.OverflowY);
            Assert.Equal("none", initial.ClipPath);
            Assert.Equal("rgba(0, 0, 0, 0)", initial.ShellBackground);
            Assert.Equal("rgba(0, 0, 0, 0)", initial.TabsBackground);
            // The region's top edge sits at the shell margin below the
            // divider, and the page column fills the viewport.
            Assert.InRange(initial.RegionTop - initial.ShellBottom, 15, 17);
            Assert.InRange(height - initial.PageBottom, -24, 24);

            // Scrolling the region moves only the panel content: the window
            // stays put, the header never moves, and the scrolled-past part
            // of the panel is above the region's top edge (overflow-clipped).
            await page.EvaluateAsync("document.getElementById('autotagTabsContent').scrollTop = 500");
            await page.WaitForFunctionAsync(
                "() => document.getElementById('autotagTabsContent').scrollTop === 500");
            var scrolled = await ReadState(page);
            Assert.Equal(0, scrolled.ScrollY);
            Assert.Equal(500, scrolled.RegionScrollTop);
            Assert.InRange(Math.Abs(scrolled.ShellTop - initial.ShellTop), 0, 1);
            Assert.InRange(Math.Abs(scrolled.RegionTop - initial.RegionTop), 0, 1);
            Assert.True(scrolled.FirstChildTop < scrolled.RegionTop - 400,
                $"panel should be scrolled under the region top, childTop={scrolled.FirstChildTop}, regionTop={scrolled.RegionTop}");
            Assert.Equal("rgba(0, 0, 0, 0)", scrolled.ShellBackground);

            await page.EvaluateAsync("document.getElementById('autotagTabsContent').scrollTop = 0");
            await page.WaitForFunctionAsync(
                "() => document.getElementById('autotagTabsContent').scrollTop === 0");
            Assert.Equal(0, (await ReadState(page)).RegionScrollTop);
        }
    }

    private static async Task<RegionState> ReadState(IPage page) =>
        await page.EvaluateAsync<RegionState>("""
        () => {
            const shell = document.getElementById('autotagStickyShell');
            const content = document.getElementById('autotagTabsContent');
            const tabs = document.getElementById('autotagTabs');
            const pageEl = document.querySelector('.autotag-page');
            const shellRect = shell.getBoundingClientRect();
            const contentRect = content.getBoundingClientRect();
            return {
                scrollY: window.scrollY,
                shellTop: shellRect.top,
                shellBottom: shellRect.bottom,
                regionTop: contentRect.top,
                regionBottom: contentRect.bottom,
                pageBottom: pageEl.getBoundingClientRect().bottom,
                regionScrollTop: content.scrollTop,
                overflowY: getComputedStyle(content).overflowY,
                clipPath: getComputedStyle(content).clipPath,
                firstChildTop: content.firstElementChild.getBoundingClientRect().top,
                shellBackground: getComputedStyle(shell).backgroundColor,
                tabsBackground: getComputedStyle(tabs).backgroundColor
            };
        }
        """);

    private sealed class RegionState
    {
        public double ScrollY { get; set; }
        public double ShellTop { get; set; }
        public double ShellBottom { get; set; }
        public double RegionTop { get; set; }
        public double RegionBottom { get; set; }
        public double PageBottom { get; set; }
        public double RegionScrollTop { get; set; }
        public string OverflowY { get; set; } = "";
        public string ClipPath { get; set; } = "";
        public double FirstChildTop { get; set; }
        public string ShellBackground { get; set; } = "";
        public string TabsBackground { get; set; } = "";
    }
}
