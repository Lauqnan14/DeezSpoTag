using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The Home Trending songs provider pills must stay on one row through the mobile/tablet
/// range, and selecting a platform must not change any pill's width (the active pill used
/// to turn bold, which shifted the whole row).
/// </summary>
public sealed class HomeTrendingProviderLayoutTest
{
    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { AppContext.BaseDirectory, "..", "..", "..", ".." }
            .Concat(parts)
            .ToArray()));

    [Fact]
    public async Task TrendingProviderPillsStayOnOneRowAndDoNotShiftWhenSwitchingPlatforms()
    {
        var css = Read("DeezSpoTag.Web", "wwwroot", "css", "home-index.css")
            + "\n" + Read("DeezSpoTag.Web", "wwwroot", "css", "site.css");
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync();
        // Spotify renders the section title as a button; the other providers render an
        // anchor. Both shapes must occupy the same height or the pill row jumps.
        static string Heading(string id, string titleTag) => $"""
            <div class="home-trending-heading" id="{id}">
              <{titleTag} class="home-section-title home-section-title--action">Trending songs</{titleTag}>
              <div class="home-trending-providers" role="group" aria-label="Trending Songs provider">
                <button type="button" class="home-filter-btn" aria-pressed="true"><img alt=""> <span>Spotify</span></button>
                <button type="button" class="home-filter-btn" aria-pressed="false"><img alt=""> <span>Apple Music</span></button>
                <button type="button" class="home-filter-btn" aria-pressed="false"><img alt=""> <span>YouTube Music</span></button>
                <button type="button" class="home-filter-btn" aria-pressed="false"><img alt=""> <span>Audiomack</span></button>
              </div>
            </div>
            """;
        await page.SetContentAsync(Heading("heading-button", "button") + Heading("heading-anchor", "a"));
        // Bootstrap underlines anchors; the app stylesheets load after it and must win.
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = "a { text-decoration: underline; }" });
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = css });

        foreach (var width in new[] { 390, 610, 650, 768 })
        {
            await page.SetViewportSizeAsync(width, 800);
            var tops = await page.EvaluateAsync<int[]>("""
                () => [...document.querySelectorAll('#heading-button .home-filter-btn')]
                    .map(button => Math.round(button.getBoundingClientRect().top))
                """);
            Assert.True(
                tops.Distinct().Count() == 1,
                $"At {width}px every provider pill must share one row, got tops [{string.Join(", ", tops)}].");
        }

        await page.SetViewportSizeAsync(650, 800);
        var distinctLayouts = await page.EvaluateAsync<int>("""
            () => {
                const buttons = [...document.querySelectorAll('#heading-button .home-filter-btn')];
                const signatures = new Set();
                for (const active of buttons) {
                    buttons.forEach(button => button.setAttribute('aria-pressed', String(button === active)));
                    signatures.add(buttons.map(button => Math.round(button.getBoundingClientRect().left)).join(','));
                }
                return signatures.size;
            }
            """);
        Assert.Equal(1, distinctLayouts);

        // The provider row offset inside the heading must not depend on whether the title
        // is the Spotify button or another provider's anchor.
        var rowOffsets = await page.EvaluateAsync<int[]>("""
            () => ['#heading-button', '#heading-anchor'].map(selector => {
                const heading = document.querySelector(selector);
                return Math.round(
                    heading.querySelector('.home-trending-providers').getBoundingClientRect().top
                    - heading.getBoundingClientRect().top);
            })
            """);
        Assert.Equal(rowOffsets[0], rowOffsets[1]);

        // The title must look the same whichever platform is selected: the anchor variant
        // must not keep the browser's default underline while Spotify's button has none.
        var titleDecorations = await page.EvaluateAsync<string[]>("""
            () => ['#heading-button', '#heading-anchor'].map(selector =>
                getComputedStyle(document.querySelector(selector + ' .home-section-title')).textDecorationLine)
            """);
        Assert.Equal(titleDecorations[0], titleDecorations[1]);
        Assert.Equal("none", titleDecorations[0]);
    }
}
