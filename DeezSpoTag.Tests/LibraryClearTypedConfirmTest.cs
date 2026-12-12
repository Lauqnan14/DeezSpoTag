using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The Clear Library action is destructive and full-purge: it must require typing
/// the exact confirmation phrase in the modal (never a plain OK/Cancel fallback),
/// and clearing must also drop the browser-stored Spotify artist hints/caches.
/// </summary>
public sealed class LibraryClearTypedConfirmTest
{
    private static string RepoFile(params string[] parts) => Path.Combine(
        new[] { AppContext.BaseDirectory, "..", "..", "..", ".." }.Concat(parts).ToArray());

    private static string ReadScript(params string[] parts) => File.ReadAllText(RepoFile(parts));

    private static bool NodeIsAvailable()
    {
        try
        {
            using var probe = Process.Start(new ProcessStartInfo("node", "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            return probe is not null && probe.WaitForExit(10000) && probe.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [Fact]
    public void SiteModal_ConfirmTyped_DisablesPrimaryUntilTypedTextMatches()
    {
        var site = ReadScript("DeezSpoTag.Web", "wwwroot", "js", "site.js");

        Assert.Contains("confirmTyped(message, options = {})", site, StringComparison.Ordinal);
        Assert.Contains("requiredText", site, StringComparison.Ordinal);
        // Primary action starts disabled and only enables on an exact match.
        Assert.Contains("action.disabled = true;", site, StringComparison.Ordinal);
        Assert.Contains("primaryAction.disabled = inputEl.value !== requiredText;", site, StringComparison.Ordinal);
        // Enter must not submit while the primary action is disabled.
        Assert.Contains("if (primary && !primary.disabled)", site, StringComparison.Ordinal);
    }

    [Fact]
    public void SiteModal_BoldsOnlyTheRequiredPhraseWithoutRenderingMessageHtml()
    {
        var site = ReadScript("DeezSpoTag.Web", "wwwroot", "js", "site.js");
        var start = site.IndexOf("const requiredText = typeof input?.requiredText", StringComparison.Ordinal);
        var end = site.IndexOf("if (input) {", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "The typed confirmation renderer must stay findable.");
        if (!NodeIsAvailable()) return;

        var renderBlock = System.Text.Json.JsonSerializer.Serialize(site[start..end]);
        var script = $$"""
            const assert = require('node:assert/strict');
            const render = new Function('input', 'message', 'messageEl', 'document', {{renderBlock}});
            const document = {
                createElement: tagName => ({ tagName, textContent: '' }),
                createTextNode: textContent => ({ tagName: '#text', textContent })
            };
            const messageEl = { children: [], replaceChildren(...children) { this.children = children; } };
            const message = 'Type Clear Library to clear <img src=x onerror=alert(1)> safely.';
            render({ requiredText: 'Clear Library' }, message, messageEl, document);
            assert.deepEqual(messageEl.children.map(node => [node.tagName, node.textContent]), [
                ['#text', 'Type '],
                ['strong', 'Clear Library'],
                ['#text', ' to clear <img src=x onerror=alert(1)> safely.']
            ]);
            const unmatched = { children: [], replaceChildren(...children) { this.children = children; } };
            render({ requiredText: 'Other phrase' }, message, unmatched, document);
            assert.deepEqual(unmatched.children, []);
            """;
        var startInfo = new ProcessStartInfo("node")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add(script);
        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(30000), $"Typed modal rendering timed out: {stdout} {stderr}");
        Assert.True(process.ExitCode == 0, $"Typed modal rendering failed: {stdout} {stderr}");
    }

    [Fact]
    public void ClearLibraryPopup_RequiresExactTypedPhraseAndFailsClosed()
    {
        var extras = ReadScript("DeezSpoTag.Web", "wwwroot", "js", "library-apple-extras.js");
        var messageStart = extras.IndexOf("function getClearLibraryConfirmMessage()", StringComparison.Ordinal);
        var messageEnd = extras.IndexOf("async function confirmClearLibraryData()", messageStart, StringComparison.Ordinal);
        Assert.True(messageStart >= 0 && messageEnd > messageStart);
        var message = extras[messageStart..messageEnd];
        Assert.Contains("Type Clear Library to clear all library metadata.", message, StringComparison.Ordinal);
        Assert.Contains("Your music files will not be deleted.", message, StringComparison.Ordinal);
        Assert.DoesNotContain("queued artist work", message, StringComparison.Ordinal);

        Assert.Contains("const CLEAR_LIBRARY_CONFIRM_TEXT = 'Clear Library';", extras, StringComparison.Ordinal);
        Assert.Contains("DeezSpoTag.ui.confirmTyped(message", extras, StringComparison.Ordinal);
        Assert.Contains("requiredText: CLEAR_LIBRARY_CONFIRM_TEXT", extras, StringComparison.Ordinal);

        var start = extras.IndexOf("async function confirmClearLibraryData()", StringComparison.Ordinal);
        var end = extras.IndexOf("function clearStoredSpotifyArtistState()", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "The clear-library confirmation must stay findable.");
        var confirmSlice = extras[start..end];
        // No plain native-confirm fallback: without the typed dialog the clear aborts.
        Assert.DoesNotContain("globalThis.confirm(", confirmSlice, StringComparison.Ordinal);
        Assert.Contains("return false;", confirmSlice, StringComparison.Ordinal);
        var clearAction = extras.IndexOf("async function clearLibraryData()", StringComparison.Ordinal);
        var resetAction = extras.IndexOf("function resetLibraryLandingAfterClear()", clearAction, StringComparison.Ordinal);
        Assert.True(clearAction >= 0 && resetAction > clearAction);
        Assert.Contains("if (result?.ok !== true)", extras[clearAction..resetAction], StringComparison.Ordinal);
    }

    [Fact]
    public void ClearLibraryLanding_PurgesStoredSpotifyArtistState()
    {
        var extras = ReadScript("DeezSpoTag.Web", "wwwroot", "js", "library-apple-extras.js");

        Assert.Contains("function clearStoredSpotifyArtistState()", extras, StringComparison.Ordinal);
        Assert.Contains("'library-artist-spotify:'", extras, StringComparison.Ordinal);
        Assert.Contains("'library-artist-spotify-id:'", extras, StringComparison.Ordinal);
        Assert.Contains("'library-artist-media:'", extras, StringComparison.Ordinal);

        var start = extras.IndexOf("function resetLibraryLandingAfterClear()", StringComparison.Ordinal);
        Assert.True(start >= 0, "The post-clear landing reset must stay findable.");
        var slice = extras[start..(start + 400)];
        Assert.Contains("clearStoredSpotifyArtistState();", slice, StringComparison.Ordinal);
        Assert.Contains("bumpImageCacheKey();", slice, StringComparison.Ordinal);
    }

    [Fact]
    public void EditedScripts_AreSyntacticallyValid()
    {
        if (!NodeIsAvailable())
        {
            return;
        }

        foreach (var parts in new[]
        {
            new[] { "DeezSpoTag.Web", "wwwroot", "js", "site.js" },
            new[] { "DeezSpoTag.Web", "wwwroot", "js", "library-apple-extras.js" }
        })
        {
            var path = RepoFile(parts);
            using var probe = Process.Start(new ProcessStartInfo("node", $"--check \"{path}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            Assert.NotNull(probe);
            var stdout = probe.StandardOutput.ReadToEnd();
            var stderr = probe.StandardError.ReadToEnd();
            Assert.True(probe.WaitForExit(30000), $"node --check timed out for {path}: {stdout} {stderr}");
            Assert.Equal(0, probe.ExitCode);
        }
    }
}
