using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The Search results and Categories platform tabs name their platform in text and must also
/// carry that platform's icon, sized and aligned by the shared tab-label styles.
/// </summary>
public sealed class PlatformTabIconsGuardrailTest
{
    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { AppContext.BaseDirectory, "..", "..", "..", ".." }
            .Concat(parts)
            .ToArray()));

    [Theory]
    // Search results source tabs
    [InlineData("Search/Index.cshtml", "tab-deezer", "/images/icons/deezer.png")]
    [InlineData("Search/Index.cshtml", "tab-spotify", "/images/icons/spotify.png")]
    [InlineData("Search/Index.cshtml", "tab-apple", "/images/icons/applemusic-dark.png")]
    [InlineData("Search/Index.cshtml", "tab-amazon", "/images/icons/amazon-music.png")]
    [InlineData("Search/Index.cshtml", "tab-tidal", "/images/icons/tidal.png")]
    [InlineData("Search/Index.cshtml", "tab-soulseek", "/images/icons/soulseek.png")]
    [InlineData("Search/Index.cshtml", "tab-manual", "fa-link")]
    // Categories platform tabs
    [InlineData("Categories/Index.cshtml", "categories-deezer-tab", "/images/icons/deezer.png")]
    [InlineData("Categories/Index.cshtml", "categories-spotify-tab", "/images/icons/spotify.png")]
    [InlineData("Categories/Index.cshtml", "categories-apple-tab", "/images/icons/applemusic-dark.png")]
    [InlineData("Categories/Index.cshtml", "categories-youtube-tab", "/images/icons/youtube-music.png")]
    [InlineData("Categories/Index.cshtml", "categories-audiomack-tab", "/images/icons/audiomack.png")]
    public void PlatformTabCarriesItsIconAlongsideTheTitle(string view, string id, string icon)
    {
        var html = Read("DeezSpoTag.Web", "Views", view);
        var match = Regex.Match(
            html,
            $"<button[^>]*id=\"{Regex.Escape(id)}\"[^>]*>(.*?)</button>",
            RegexOptions.Singleline);
        Assert.True(match.Success, $"Tab {id} must stay a button in {view}.");
        var inner = match.Groups[1].Value;
        Assert.Contains("platform-tab-label", inner, StringComparison.Ordinal);
        Assert.Contains("platform-tab-icon", inner, StringComparison.Ordinal);
        Assert.Contains(icon, inner, StringComparison.Ordinal);
    }

    [Fact]
    public void PlatformTabIconStylesAlignTheIconWithTheLabel()
    {
        var css = Read("DeezSpoTag.Web", "wwwroot", "css", "site.css");
        var label = Regex.Match(css, @"\.platform-tab-label\s*\{[^}]*\}");
        Assert.True(label.Success, "The shared tab label wrapper must exist.");
        Assert.Contains("display: inline-flex", label.Value, StringComparison.Ordinal);
        Assert.Contains("align-items: center", label.Value, StringComparison.Ordinal);

        var icon = Regex.Match(css, @"\.platform-tab-icon\s*\{[^}]*\}");
        Assert.True(icon.Success, "The shared platform tab icon rule must exist.");
        Assert.Contains("width: 16px", icon.Value, StringComparison.Ordinal);
        Assert.Contains("height: 16px", icon.Value, StringComparison.Ordinal);
        Assert.Contains("object-fit: contain", icon.Value, StringComparison.Ordinal);
    }
}
