using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Pins the order of the Settings page sections. The page is one long
/// accordion and the order is a product decision - the sections were
/// explicitly rearranged - so a move must be a conscious edit of this list
/// as well, not an accidental side effect of inserting markup somewhere.
/// </summary>
public sealed class SettingsSectionOrderGuardrailTest
{
    private static string View => File.ReadAllText(Path.Join(
        TestSourcePaths.RepositoryRoot,
        "DeezSpoTag.Web",
        "Views",
        "Settings",
        "Index.cshtml"));

    [Fact]
    public void SettingsSectionsAppearInTheRequestedOrder()
    {
        var expected = new[]
        {
            "Download Settings",
            "Watchlist Settings",
            "Notifications",
            "Public API Updates",
            "Spotify",
            "Apple Music",
            "Soulseek",
            "Shazam",
            "Artist's Aliases",
            "Videos",
            "Recommendations",
            "Login Tabs",
            "Server Libraries",
            "API Access",
            "Conversion",
            "Other",
            "Download Path"
        };

        Assert.Equal(expected, ExtractSectionTitles(View));
    }

    [Fact]
    public void DownloadSettingsStaysFirstAndDownloadPathStaysLast()
    {
        var titles = ExtractSectionTitles(View);
        Assert.Equal("Download Settings", titles.First());
        Assert.Equal("Download Path", titles.Last());
    }

    private static List<string> ExtractSectionTitles(string view)
    {
        var titles = new List<string>();
        foreach (Match match in Regex.Matches(
            view,
            "<h2 class=\"settings-header\">(.*?)</h2>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant))
        {
            var header = Regex.Replace(
                match.Groups[1].Value,
                "<span class=\"material-icons\"[^>]*>.*?</span>",
                string.Empty,
                RegexOptions.Singleline | RegexOptions.CultureInvariant);
            header = Regex.Replace(header, "<[^>]+>", string.Empty, RegexOptions.CultureInvariant);
            titles.Add(string.Join(' ', header.Split(
                (char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        }

        Assert.Equal(17, titles.Count);
        return titles;
    }
}
