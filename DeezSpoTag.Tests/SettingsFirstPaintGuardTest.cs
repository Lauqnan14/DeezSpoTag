using System;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The Settings page is a long accordion whose first section used to be
/// opened by script after load. Until the script ran, the page painted as a
/// bare stack of identical boxes - a visible flash on every reload. The first
/// section must be open in the server-rendered markup, and the icon font is
/// preloaded so the icon ligatures resolve as early as possible.
/// </summary>
public sealed class SettingsFirstPaintGuardTest
{
    private static string View => File.ReadAllText(Path.Join(
        TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "Views", "Settings", "Index.cshtml"));

    private static string HeadAssets => File.ReadAllText(Path.Join(
        TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "Views", "Shared", "_CommonHeadAssets.cshtml"));

    [Fact]
    public void FirstSectionIsOpenInTheServerRenderedMarkup()
    {
        var view = View;
        var downloadStart = view.IndexOf("<div class=\"settings-section\" id=\"download-settings\">", StringComparison.Ordinal);
        Assert.True(downloadStart >= 0, "Download Settings section is missing.");

        var header = view.IndexOf("settings-header-button", downloadStart, StringComparison.Ordinal);
        var content = view.IndexOf("settings-content", downloadStart, StringComparison.Ordinal);
        Assert.True(header >= 0 && content > header, "Download Settings header/content are missing.");

        var headerTagEnd = view.IndexOf('>', header);
        Assert.Contains("aria-expanded=\"true\"", view[header..headerTagEnd], StringComparison.Ordinal);

        var contentTagEnd = view.IndexOf('>', content);
        Assert.Contains("active", view[content..contentTagEnd], StringComparison.Ordinal);
    }

    [Fact]
    public void MaterialIconsFontIsPreloadedBeforeItsStylesheet()
    {
        var preload = HeadAssets.IndexOf("rel=\"preload\"", StringComparison.Ordinal);
        Assert.True(preload >= 0, "The Material Icons font must be preloaded.");
        var preloadTagEnd = HeadAssets.IndexOf('>', preload);
        Assert.Contains("MaterialIcons-Regular.woff2", HeadAssets[preload..preloadTagEnd], StringComparison.Ordinal);
        Assert.Contains("as=\"font\"", HeadAssets[preload..preloadTagEnd], StringComparison.Ordinal);

        var stylesheet = HeadAssets.IndexOf("material-icons-local.css", StringComparison.Ordinal);
        Assert.True(stylesheet > preload, "The preload must come before the stylesheet that uses it.");
    }
}
