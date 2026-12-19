using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The Daily/Weekly Recommendations group titles are h3 elements, and the
/// browser default (Bootstrap's 1.75rem) made them the biggest text on the
/// Settings page. They must use the compact settings typography instead.
/// </summary>
public sealed class RecommendationHeadingScaleBrowserTest
{
    private static string View => File.ReadAllText(Path.Join(
        TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "Views", "Settings", "Index.cshtml"));

    [Fact]
    public async Task RecommendationGroupTitlesUseCompactSettingsTypography()
    {
        var view = View;
        var headings = Regex.Matches(view, @"<h3[^>]*>(?:Daily|Weekly) Recommendations</h3>");
        Assert.Equal(2, headings.Count);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync();
        await page.SetContentAsync(
            "<div class=\"settings-page\"><div class=\"settings-content\">"
            + headings[0].Value + headings[1].Value
            + "</div></div>");
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = File.ReadAllText(Path.Join(
                TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "wwwroot", "css", "settings.css"))
        });

        var styles = await page.EvaluateAsync<string[]>("""
            () => [...document.querySelectorAll('h3')].map(h => {
                const s = getComputedStyle(h);
                return `${s.fontSize}|${s.textTransform}|${s.fontWeight}`;
            })
            """);

        Assert.Equal(new[] { "12px|uppercase|700", "12px|uppercase|700" }, styles);
    }
}
