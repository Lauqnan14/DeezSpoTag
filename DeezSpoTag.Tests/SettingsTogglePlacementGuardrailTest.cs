using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Guards the Settings toggles layout: the Strict Spotify->Deezer switch is hidden
/// from the UI (its backend setting is untouched and preserved on save), and the
/// automatic Plex library scan switch sits with the download toggles instead of
/// the Watchlist section, because destination scans serve every download.
/// </summary>
public sealed class SettingsTogglePlacementGuardrailTest
{
    private static string ReadSettingsView()
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Views/Settings/Index.cshtml"));

    private static string ReadSettingsModel()
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Core/Models/Settings/DeezSpoTagSettings.cs"));

    [Fact]
    public void SettingsToggles_StrictHiddenAndPlexInDownloadTrio()
    {
        var html = ReadSettingsView();

        // The Strict Spotify->Deezer control is gone from the screen...
        Assert.DoesNotContain("id=\"strictSpotifyDeezerMode\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Strict Spotify->Deezer Mode", html, StringComparison.Ordinal);
        Assert.DoesNotContain("setCheckboxValue('strictSpotifyDeezerMode'", html, StringComparison.Ordinal);

        // ...but its value is still preserved on save (missing element falls back
        // to the loaded setting), and the backend setting itself is untouched.
        Assert.Contains(
            "strictSpotifyDeezerMode: getChecked('strictSpotifyDeezerMode', baseSettings.strictSpotifyDeezerMode ?? true)",
            html, StringComparison.Ordinal);
        Assert.Contains("public bool StrictSpotifyDeezerMode", ReadSettingsModel(), StringComparison.Ordinal);

        // The Plex scan switch exists exactly once, in the download toggles row
        // (after Fallback Search, before Prefer album layout), not in Watchlist.
        Assert.Equal(1, Regex.Matches(html, "id=\"plexAutomaticLibraryScanEnabled\"").Count);
        var fallbackSearchIndex = html.IndexOf("id=\"fallbackSearch\"", StringComparison.Ordinal);
        var plexIndex = html.IndexOf("id=\"plexAutomaticLibraryScanEnabled\"", StringComparison.Ordinal);
        var preferAlbumIndex = html.IndexOf("id=\"preferAlbumLayoutForPlaylists\"", StringComparison.Ordinal);
        Assert.True(fallbackSearchIndex >= 0 && plexIndex > fallbackSearchIndex && preferAlbumIndex > plexIndex,
            "Plex scan toggle should sit in the download toggles row where Strict Spotify->Deezer was.");
    }
}
