using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Helper texts are converted to tooltips after the page loads. Until that
/// runs they must not be visible as raw paragraphs - a reload used to flash
/// every converted helper text before the tooltip icons replaced them.
/// </summary>
public sealed class SettingsTooltipFlashGuardTest
{
    private static string RepoFile(params string[] parts) => File.ReadAllText(
        Path.Join(TestSourcePaths.RepositoryRoot, Path.Join(parts)));

    [Fact]
    public void TooltipInitializationRevealsHelperTextsWhenItFinishes()
    {
        var view = RepoFile("DeezSpoTag.Web", "Views", "Settings", "Index.cshtml");
        var css = RepoFile("DeezSpoTag.Web", "wwwroot", "css", "settings.css");

        Assert.Contains(
            ".settings-page:not(.settings-tooltips-ready) .settings-section .warning-text",
            css,
            StringComparison.Ordinal);

        var start = view.IndexOf("function initializeSettingsTooltips()", StringComparison.Ordinal);
        var end = view.IndexOf("\nfunction ", start + 1, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "initializeSettingsTooltips is missing.");
        Assert.Contains(
            "classList.add('settings-tooltips-ready')",
            view[start..end],
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task HelperTextIsInvisibleUntilTheReadyClassIsSet()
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
            <div class="settings-page">
              <div class="settings-section">
                <div class="settings-content">
                  <div class="warning-text" id="warn">Helper text</div>
                </div>
              </div>
            </div>
            """);
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = RepoFile("DeezSpoTag.Web", "wwwroot", "css", "settings.css")
        });

        var before = await page.EvaluateAsync<string>(
            "() => getComputedStyle(document.getElementById('warn')).visibility");
        Assert.Equal("hidden", before);

        await page.EvaluateAsync(
            "() => document.querySelector('.settings-page').classList.add('settings-tooltips-ready')");

        var after = await page.EvaluateAsync<string>(
            "() => getComputedStyle(document.getElementById('warn')).visibility");
        Assert.Equal("visible", after);
    }
}
