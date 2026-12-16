using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class RecommendationRejectUiTest
{
    [Fact]
    public void RejectKeepsOtherRowsVisibleDuringSlowRefillAndRestoresRowOnFailure()
    {
        var view = File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "DeezSpoTag.Web", "Views", "Tracklist", "Index.cshtml")));
        var start = view.IndexOf("function bindRecommendationRejectButtons() {", StringComparison.Ordinal);
        var end = view.IndexOf("function escapeHtml(", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var script = """
            const assert = require('node:assert/strict');
            let listener;
            let pending;
            let rendered = 0;
            let kept = ['rejected', 'survivor'];
            const parent = {
                insertBefore(row) { kept.unshift(row.id); row.isConnected = true; }
            };
            const row = {
                id: 'rejected', parentNode: parent, nextSibling: null, isConnected: true,
                remove() { kept = kept.filter(id => id !== this.id); this.isConnected = false; }
            };
            const button = {
                dataset: {}, disabled: false,
                getAttribute(key) { return key === 'data-recommendation-track-id' ? '123' : null; },
                closest() { return row; },
                addEventListener(_, callback) { listener = callback; }
            };
            const document = { querySelectorAll() { return [button]; } };
            const isRecommendationTracklistContext = () => true;
            const tracklistLibraryId = '1';
            const tracklistId = 'daily-rotation:l1:f2';
            const currentTracklistMeta = null;
            const fetchJson = (_, options) => {
                assert.equal(Object.hasOwn(JSON.parse(options.body), 'limit'), false,
                    'A replacement must return the configured playlist length, not a hard-coded 50');
                return new Promise((resolve, reject) => { pending = { resolve, reject }; });
            };
            const renderTracklist = () => { rendered++; };
            const mapRecommendationsTracklist = payload => payload;
            const DeezSpoTag = { ui: { alert() {} } };
            """ + view[start..end] + """
            (async () => {
                bindRecommendationRejectButtons();
                const success = listener();
                assert.deepEqual(kept, ['survivor'], 'Only the unwanted row disappears before the API responds');
                assert.equal(rendered, 0);
                pending.resolve({ station: {}, tracks: [{ id: 'replacement' }] });
                await success;
                assert.equal(rendered, 1);

                kept = ['rejected', 'survivor']; row.isConnected = true; button.disabled = false;
                const failure = listener();
                assert.deepEqual(kept, ['survivor']);
                pending.reject(new Error('provider unavailable'));
                await failure;
                assert.deepEqual(kept, ['rejected', 'survivor']);
                assert.equal(button.disabled, false);
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """;
        using var process = Process.Start(new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        })!;
        process.StandardInput.Write(script);
        process.StandardInput.Close();
        Assert.True(process.WaitForExit(30000));
        Assert.Equal(0, process.ExitCode);
    }
}
