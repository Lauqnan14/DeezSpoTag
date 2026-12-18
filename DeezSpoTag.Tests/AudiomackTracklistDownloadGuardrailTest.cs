using System;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Audiomack has no download engine of its own. Its tracklist rows are already
/// resolved to Deezer matches for playback, so queueing must reuse that match
/// instead of falling through to "Download engine removed for this source."
/// String-level guardrails over the shipped Razor view, matching the existing
/// Tracklist wiring tests.
/// </summary>
public sealed class AudiomackTracklistDownloadGuardrailTest
{
    private static string View() =>
        File.ReadAllText(Path.Join(
            TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "Views", "Tracklist", "Index.cshtml"));

    [Fact]
    public void AudiomackRows_QueueTheirMatchedDeezerTrack()
    {
        var view = View();
        var start = view.IndexOf("if (downloader?.addToQueue) {", StringComparison.Ordinal);
        var end = view.IndexOf("if (requests.length === 0) {", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "Could not isolate the per-track queueing block.");

        var block = view[start..end];
        Assert.Contains(
            "if (source === 'boomplay' || source === 'audiomack')",
            block,
            StringComparison.Ordinal);
        Assert.Contains(
            "const sourceLabel = source === 'boomplay' ? 'Boomplay' : 'Audiomack';",
            block,
            StringComparison.Ordinal);
        Assert.Contains(
            "const deezerTrackUrl = `https://www.deezer.com/track/${deezerId}`;",
            block,
            StringComparison.Ordinal);
        Assert.Contains("sourceService: 'deezer'", block, StringComparison.Ordinal);
        Assert.Contains("deezerId: deezerId", block, StringComparison.Ordinal);
        Assert.Contains(
            "Some ${sourceLabel} tracks were skipped because they are not matched to Deezer yet.",
            block,
            StringComparison.Ordinal);
    }

    [Fact]
    public void AudiomackBulkDownload_MapsMatchedRowsToDeezerIntents()
    {
        var view = View();
        var start = view.IndexOf(
            "const downloadSource = normalizeDownloadSource(tracklistSource);",
            StringComparison.Ordinal);
        var end = view.IndexOf("if (filtered.length === 0) {", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "Could not isolate the external-intent block.");

        var block = view[start..end];
        Assert.Contains("} else if (downloadSource === 'audiomack') {", block, StringComparison.Ordinal);
        // The Deezer fallback branch also refuses the placeholder id "0".
        Assert.Contains("(/^[1-9]\\d*$/.test(deezerId)", block, StringComparison.Ordinal);
        // A positive id only: "0" is a placeholder, never a Deezer track.
        Assert.Contains(
            "filter(t => /^[1-9]\\d*$/.test(String(t.deezerId || '').trim()))",
            block,
            StringComparison.Ordinal);
        Assert.Contains(
            "`https://www.deezer.com/track/${deezerId}`",
            block,
            StringComparison.Ordinal);
        Assert.Contains("{ deezerId: deezerId }", block, StringComparison.Ordinal);
    }
}
