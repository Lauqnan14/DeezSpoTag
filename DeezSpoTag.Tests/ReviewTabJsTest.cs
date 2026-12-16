using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Wiring guard for the Activities Review tab: the pane, lazy script registration and
/// tab-switch refresh must line up, and the client must use the id-based review API
/// with the approved block layout (no client-supplied file paths).
/// </summary>
public sealed class ReviewTabJsTest
{
    private static string RepoFile(params string[] parts) => Path.Combine(
        new[] { AppContext.BaseDirectory, "..", "..", "..", ".." }.Concat(parts).ToArray());

    private static string ReadScript() => File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "review.js"));

    private static string ReadReviewController() => File.ReadAllText(RepoFile("DeezSpoTag.Web", "Controllers", "Api", "ReviewApiController.cs"));

    private static string ReadActivitiesView() => File.ReadAllText(RepoFile("DeezSpoTag.Web", "Views", "Activities", "Index.cshtml"));

    [Fact]
    public void CandidateDropdownAndFingerprintWarningReflectActualEvidence()
    {
        var script = ReadScript();
        string Slice(string start, string end)
        {
            var from = script.IndexOf(start, StringComparison.Ordinal);
            var to = script.IndexOf(end, from, StringComparison.Ordinal);
            Assert.True(from >= 0 && to > from);
            return script[from..to];
        }

        var harness = """
            const assert = require('node:assert/strict');
            const ORDER = [];
            const CLOCK = '';
            const esc = x => String(x == null ? '' : x);
            const fieldValue = (value, key) => value && value[key] || '';
            const queuedRow = () => '';
            const numberCellHtml = () => '';
            const artCellHtml = () => '';
            const destinationPickerHtml = () => '';
            """ +
            Slice("    function candidateLabel(", "    function editorCell(") +
            Slice("    function blockHtml(", "    function closeMenus(") +
            """
            const old = { id: 'old', candidateSource: 'finalized_file',
                candidate: { title: 'MBEGU MBILI' }, current: { title: 'MBEGU MBILI' },
                flaggedFields: ['title'], reason: 'Finalized identity mismatch' };
            const retry = { id: 'retry', candidateSource: 'shazam',
                candidate: { title: 'Coke Riddim Instrumental' }, current: { title: 'MBEGU MBILI' },
                flaggedFields: ['title'], reason: "Audio fingerprint conflicts with the file's existing identity." };
            assert.match(ddMenuHtml(old, 'title', 'MBEGU MBILI'), /Flagged file<\/span>/);
            assert.doesNotMatch(ddMenuHtml(old, 'title', 'MBEGU MBILI'), /Shazam/);
            assert.match(ddMenuHtml(retry, 'title', 'MBEGU MBILI'), /Shazam<\/span>/);
            assert.match(blockHtml(retry), /may be a false match/);
            assert.match(blockHtml(retry), /does not verify whether vocals are present/);
            assert.doesNotMatch(blockHtml(old), /Fingerprint disagreement/);
            """;
        using var process = Process.Start(new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        })!;
        process.StandardInput.Write(harness);
        process.StandardInput.Close();
        Assert.True(process.WaitForExit(30000));
        Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
    }

    [Fact]
    public void ReviewTabSitsBetweenMediaOperationsAndLogs()
    {
        var view = ReadActivitiesView();

        var mediaOps = view.IndexOf("activities-media-operations-tab", StringComparison.Ordinal);
        var review = view.IndexOf("activities-review-tab", StringComparison.Ordinal);
        var logs = view.IndexOf("activities-logs-tab", StringComparison.Ordinal);

        Assert.True(mediaOps >= 0 && review > mediaOps && logs > review,
            "The Review tab button must sit between Media Operations and Logs.");
        Assert.Contains("data-bs-target=\"#review-content\"", view);
        Assert.Contains("<div class=\"tab-pane fade\" id=\"review-content\"", view);
        Assert.Contains("review: '@AssetUrl.Versioned(ViewContext, Url, \"~/js/review.js\")'", view);
        Assert.Contains("loadReviewScript()", view);
        Assert.Contains("case '#review-content':", view);
    }

    [Fact]
    public void ReviewScriptUsesIdBasedEndpointsAndApprovedActions()
    {
        var script = ReadScript();

        Assert.Contains("/api/review/items", script);
        Assert.Contains("/return", script);
        Assert.Contains("/disregard", script);
        Assert.Contains("/audio", script);
        Assert.Contains("/thumb", script);
        Assert.Contains("Return to queue for enrichment", script);
        Assert.Contains("Disregard file", script);
        Assert.Contains("queuedRow", script);
        Assert.Contains("dd-menu", script);
        Assert.Contains("window.DeezSpoTagReview", script);

        // Tracklist playback anatomy: both rows carry the track-number cell's
        // Material preview icon, driven through the app-wide unified player —
        // the queued row previews the requested track, the editor row plays the
        // downloaded file. No invented glyph buttons or bespoke transport.
        Assert.Contains("preview-controls", script);
        Assert.Contains("play_arrow", script);
        Assert.Contains("DeezerUnifiedPlayback", script);
        Assert.Contains("queuedPreview", script);
        Assert.DoesNotContain("data-play-row", script);
        Assert.DoesNotContain("qt-player", script);

        // The dropdown must never be clipped by a scroll box: the approved mockup
        // keeps .track-scroll at overflow:visible.
        var view = ReadActivitiesView();
        Assert.Contains(".review-pane .track-scroll { overflow: visible; }", view);
        Assert.Contains(".review-pane .preview-controls", view);

        // Artwork is its own field/cell (not merged into the title cell), and the
        // playing row's artwork spins like the tracklist's track-art-spin.
        Assert.Contains("artCellHtml", script);
        Assert.Contains("cell-art", script);

        // The desktop grid cannot force the card wider than its container.
        Assert.Contains("min-width: 0;\n    grid-template-columns: 36px 44px minmax(0, 2fr)", view);
        Assert.Contains("column-gap: 28px", view);

        // Narrow cards (not just narrow viewports) stack fields. In particular,
        // duration cannot consume the mobile title column's remaining width.
        Assert.Contains("cell-field", script);
        Assert.Contains("data-label", script);
        Assert.Contains("@container (max-width: 800px)", view);
        Assert.Contains("grid-template-columns: 30px 44px minmax(0, 1fr)", view);
        Assert.Contains("row-gap: 18px", view);
        Assert.Contains(".cell-title .dd-menu { left: auto; right: 0; }", view);
        Assert.Contains("grid-row: 2;\n        justify-self: start", view);

        // Mid-width cards (e.g. a 1024px desktop window) use two rows per track
        // instead of the tall full-width stack.
        Assert.Contains("@container (min-width: 561px) and (max-width: 800px)", view);
        Assert.Contains("grid-template-columns: 30px 44px minmax(0, 1.5fr) minmax(0, 1.1fr) minmax(0, 1.3fr) 60px", view);
        Assert.Contains(".cell-field:nth-child(6)", view);

        // Flagged highlight boxes share one uniform width (even when narrower
        // than their column), and the dropdown menu is exactly as wide as its box.
        Assert.Contains("justify-self: start;\n    width: 220px;\n    max-width: 100%;", view);
        Assert.Contains("/* Same width as the flagged field box the menu belongs to. */\n    width: 100%;", view);
        Assert.DoesNotContain("width: 260px", view);
        Assert.DoesNotContain("max-width: 260px", view);

        // The dropdown menu follows the global theme tokens (themes.css
        // .dropdown-menu/.dropdown-item) instead of hardcoded colours.
        Assert.Contains("background: var(--bg-tertiary);\n    color: var(--text-primary);", view);
        Assert.Contains(".dd-item:hover { background: var(--bg-quaternary); color: var(--text-primary); }", view);
        Assert.DoesNotContain("#152138", view);
        Assert.DoesNotContain("#c9a94e", view);
        Assert.DoesNotContain("#7d9bb3", view);
        Assert.DoesNotContain("#eaf4ff", view);

        // Menu rows use the app's separator lines and a label/value flex layout
        // so long values wrap inside their own column, not under the label.
        Assert.Contains(".dd-menu > :not(:last-child) { border-bottom: 1px solid var(--border-primary); }", view);
        Assert.Contains("align-items: baseline;\n    gap: 10px;", view);
        Assert.Contains("flex: 0 0 52px;", view);
        Assert.Contains("function candidateLabel(item)", script);

        // Deep link from a monitored playlist's Review pill: match by queued
        // Deezer id, then ISRC, then source title+artist; scroll and flash.
        Assert.Contains("focusReviewTarget(items)", script);
        Assert.Contains("reviewDeezer", script);
        Assert.Contains("reviewIsrc", script);
        Assert.Contains("is-review-target", script);
        Assert.Contains("is-review-target", view);

        // Highlighted fields carry the conflict automatically; the reason line
        // is only the fallback for blocks with no flagged fields at all.
        Assert.Contains("review-reason", script);
        Assert.Contains("String(item.reason || \"\").trim() || \"Flagged for review.\"", script);
        Assert.Contains("var reasonHtml = hasFlagged ? \"\" : ", script);
        Assert.Contains(".review-reason-label", view);

        // A derived highlight without a candidate value gets no empty dropdown.
        Assert.Contains("var hasCandidate = flagged &&", script);

        // Deep-link activation must not depend solely on Bootstrap's
        // transition-gated shown.bs.tab event firing.
        Assert.Contains("if (!shownHandled) {\n                    refreshByTarget(targetSelector);", view);

        // Return staging is all-or-nothing for the claimed group (a subset is
        // never admitted under the full group's job id), records the staging
        // plan before moving files, and recovers an already-admitted job only
        // when its stored targets verifiably cover the staged files.
        var controller = ReadReviewController();
        Assert.Contains("itemErrors.Add((item.Id, ex.Message))", controller);
        Assert.Contains("ReviewRouting.BuildTrackRelocationPlan(item.ReviewPath, stagingDirectory", controller);
        Assert.Contains("_store.SetReturnPlan(item.Id, ReviewRouting.SerializeMovePlan(stagingPlan), stagingPath)", controller);
        Assert.Contains("JobOwnsTargets(admittedExistingJob", controller);
        Assert.Contains("_store.TrySetDisregardPlan(item.Id", controller);
        Assert.Contains("IsFileSharingViolation(ex)", controller);
        Assert.Contains("GetCachedPlaylistTrackCandidatesAsync(row.Source, row.SourceId", controller);
        Assert.Contains("GetPlaylistTrackCandidatesAsync(row.Source, row.SourceId", controller);
        Assert.Contains("ReadPayloadAlbumTitle(queueItem.PayloadJson)", controller);
        Assert.Contains("_store.UpdateSourceSnapshot(", controller);
        Assert.Contains("stopUnifiedPlayback();\n        doFetch(\"/api/review/return-batch\"", script);
        Assert.Contains("track-art-spin", view);
        Assert.Contains(".qt-track.is-playing .qt-track-art", view);

        // Unknown destinations offer a content-aware folder picker instead of the
        // dead-end "destination unknown" error; the choice rides the return request.
        // The picker stays hidden until the user requests a return for that file.
        Assert.Contains("destinationOptions", script);
        Assert.Contains("data-destination", script);
        Assert.Contains("data-destination-picker", script);
        Assert.Contains("Destination folder", script);
        Assert.Contains("destinationFolderId", script);

        // Returns go through the queue: files are queued in the tab, then one
        // batch request runs a single enrichment per destination/profile group.
        Assert.Contains("returnQueue", script);
        Assert.Contains("Queued for return", script);
        Assert.Contains("/api/review/return-batch", script);
        Assert.Contains("review-return-bar", ReadActivitiesView());

        // Disregard confirmation goes through the app's global themed dialog
        // (DeezSpoTag.ui.confirm), never the browser's native confirm().
        Assert.Contains("ui.confirm(", script);
        Assert.DoesNotContain("window.confirm(\"Move this file", script);

        // The client addresses files by review id only: it never sends a path for the
        // server to open, and never renders the legacy report filename or row labels.
        Assert.DoesNotContain(".review.txt", script);
        Assert.DoesNotContain("Row 1", script);
        Assert.DoesNotContain("Row 2", script);
    }
}
