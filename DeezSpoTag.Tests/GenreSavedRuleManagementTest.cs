using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Normalized Tags entries are visible but were text-only. These tests run
/// the real page functions in Node against a stub DOM to prove the rows now expose
/// management actions and that those actions write the existing settings collections.
/// </summary>
public sealed class GenreSavedRuleManagementTest
{
    private static string RepoFile(params string[] parts) => Path.Combine(
        new[] { AppContext.BaseDirectory, "..", "..", "..", ".." }.Concat(parts).ToArray());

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

    private static string Harness(string assertions)
    {
        var script = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));
        var start = script.IndexOf("    function originalNameForValue(", StringComparison.Ordinal);
        var end = script.IndexOf("    function readRegionDirectory(", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "The saved-rule surface must stay findable.");
        var review = script[start..end];
        var escapeStart = script.IndexOf("    function escapeHtml(", StringComparison.Ordinal);
        var escapeEnd = script.IndexOf("    function escapeAttribute(", escapeStart, StringComparison.Ordinal);
        Assert.True(escapeStart >= 0 && escapeEnd > escapeStart);
        var escaping = script[escapeStart..escapeEnd];

        return $$"""
            const assert = require('node:assert/strict');

            const elements = new Map();
            const element = (id, value) => {
                const node = { id, value: value ?? '', innerHTML: '', dataset: {}, listeners: {},
                    addEventListener(event, handler) { this.listeners[event] = handler; },
                    closest() { return null; } };
                elements.set(id, node);
                return node;
            };
            element('pgTaxonomySearch', '');
            element('pgTaxonomyKindFilter', '');
            element('pgTaxonomyOriginFilter', '');
            element('pgCompositeReviewBody', '');
            const pageMode = { editing: true };
            elements.set('personalGenrePage', { classList: { contains: name => name === 'pg-editing' && pageMode.editing } });
            const table = element('pgTaxonomyTable', '');
            const byId = id => elements.get(id) || null;
            const document = { getElementById: byId };

            const state = {
                taxonomy: [], region: 'global', country: '',
                settings: {
                    revision: 'rev-1',
                    normalizeGenreTags: true,
                    splitRules: [{ sourceValue: 'Rap/Hip-Hop', parts: ['Rap', 'Hip-Hop'], enabled: true }],
                    consolidations: [{ sourceValue: 'R&B', targetTaxonId: 'rnb', writtenSpelling: 'R&B', enabled: true }],
                    // Writable collection and the read-only projection both come
                    // from the real settings GET shape.
                    genreTagAliasRules: [{ alias: 'HipHop', canonical: 'Hip-Hop', enabled: true }],
                    customGenreTagAliasRules: [{ alias: 'HipHop', canonical: 'Hip-Hop', enabled: true }]
                },
                compositeProposals: [], savedRuleEdit: null
            };
            const calls = [];
            async function saveSettings(payload) {
                calls.push(payload);
                for (const key of Object.keys(payload)) state.settings[key] = payload[key];
                state.settings.revision = 'rev-2';
                return state.settings;
            }
            async function reloadTaxonomy() {}
            async function loadCompositeProposals() {}
            const setStatus = () => {};
            const spellingKey = value => String(value || '').toLowerCase().replace(/[^0-9a-z]/g, '');
            const matchesRegion = () => true;

            {{escaping}}
            const escapeAttribute = escapeHtml;

            {{review}}

            (async () => {
            {{assertions}}
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """;
    }

    private static void Run(string assertions)
    {
        if (!NodeIsAvailable()) return;
        using var process = Process.Start(new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        })!;
        process.StandardInput.Write(Harness(assertions));
        process.StandardInput.Close();
        Assert.True(process.WaitForExit(30000));
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void SavedRowsExposeManagementActionsOnlyInEditMode()
    {
        Run("""
            renderCompositeReview();
            let html = byId('pgCompositeReviewBody').innerHTML;
            assert.match(html, /data-pg-saved-edit="split:0"/);
            assert.match(html, /data-pg-saved-toggle="consolidation:0"/);
            assert.match(html, /data-pg-saved-delete="alias:0"/);
            assert.match(html, /Disable/);
            pageMode.editing = false;
            renderCompositeReview();
            html = byId('pgCompositeReviewBody').innerHTML;
            assert.doesNotMatch(html, /data-pg-saved-edit/);
            assert.match(html, /Rap\/Hip-Hop/);
            """);
    }

    [Fact]
    public void SavedRuleTargetsOccupyOriginalNameAndSourceOccupiesAliases()
    {
        Run("""
            state.taxonomy = [
                { id: 'rap', name: 'Rap', kind: 'Genre', aliases: [] },
                { id: 'hip-hop', name: 'Hip-Hop', kind: 'Genre', aliases: [] }
            ];
            for (const editing of [false, true]) {
                pageMode.editing = editing;
                renderCompositeReview();
                const row = byId('pgCompositeReviewBody').innerHTML.match(/<tr[^>]*data-pg-saved-row="split:0"[^>]*>(.*?)<\/tr>/s)[1];
                const cells = [...row.matchAll(/<td([^>]*)>(.*?)<\/td>/gs)];
                assert.equal(cells.length, 9);
                assert.match(cells[0][1], /genre-intelligence-edit-only/);
                // Original name: only the written targets, never the source.
                assert.match(cells[1][2], />Rap<\/span>/);
                assert.match(cells[1][2], />Hip-Hop<\/span>/);
                assert.doesNotMatch(cells[1][2], /Rap\/Hip-Hop/);
                assert.doesNotMatch(cells[1][2], />Custom<|data-pg-saved-edit/);
                // Kind: the targets' kinds. Aliases: only the found source.
                assert.match(cells[2][2], />Genre<\/span>/);
                assert.match(cells[4][2], /Rap\/Hip-Hop/);
                assert.match(cells[6][2], />Custom<\/span>/);
                assert.match(cells[7][1], /genre-intelligence-edit-only/);
                assert.match(cells[8][1], /genre-intelligence-edit-only/);
                assert.equal(cells[8][2].includes('data-pg-saved-edit'), editing);
            }
            """);
    }

    [Fact]
    public void NormalizedTagsCollapsedByDefault_SearchAndEditExpandIt()
    {
        Run("""
            globalThis.displaySpelling = value => String(value);
            globalThis.renderPicker = () => '';
            state.taxonomy = [
                { id: 'rap', name: 'Rap', kind: 'Genre', aliases: [] },
                { id: 'hip-hop', name: 'Hip-Hop', kind: 'Genre', aliases: [] }
            ];
            state.compositeProposals = [{ signature: 'unknown:heartbreak', rawValue: 'Heartbreak',
                kind: 'unknown', occurrences: 1, fields: ['Style'], parts: [] }];
            const savedRow = () => byId('pgCompositeReviewBody').innerHTML
                .match(/<tr[^>]*data-pg-saved-row="split:0"[^>]*>/)?.[0] || '';
            pageMode.editing = false;
            state.normalizedTagsExpanded = false;
            byId('pgTaxonomySearch').value = '';
            renderCompositeReview();
            assert.ok(savedRow().includes('gi-normalized-collapsed'), 'collapsed by default in browse');
            assert.ok(byId('pgCompositeReviewBody').innerHTML.includes('<details class="download-section gi-normalized-tags-details">'),
                'collapsed as a details section bar');
            state.normalizedTagsExpanded = true;
            renderCompositeReview();
            assert.ok(!savedRow().includes('gi-normalized-collapsed'), 'manual toggle expands');
            state.normalizedTagsExpanded = false;
            byId('pgTaxonomySearch').value = 'Rap';
            renderCompositeReview();
            assert.ok(!savedRow().includes('gi-normalized-collapsed'), 'matching search expands');
            assert.ok(byId('pgCompositeReviewBody').innerHTML.includes('gi-normalized-tags-details" open>'),
                'search expansion opens the details bar');
            byId('pgTaxonomySearch').value = '';
            pageMode.editing = true;
            renderCompositeReview();
            assert.ok(!savedRow().includes('gi-normalized-collapsed'), 'edit mode always expands');
            """);
    }

    [Fact]
    public void FlaggedTagsRenderAboveNormalizedTags()
    {
        Run("""
            globalThis.displaySpelling = value => String(value);
            globalThis.renderPicker = () => '';
            state.compositeProposals = [{ signature: 'unknown:heartbreak', rawValue: 'Heartbreak',
                kind: 'unknown', occurrences: 1, fields: ['Style'], parts: [] }];
            pageMode.editing = false;
            renderCompositeReview();
            const html = byId('pgCompositeReviewBody').innerHTML;
            assert.ok(html.includes('Flagged Tags'));
            assert.ok(html.includes('Normalized Tags'));
            assert.ok(html.indexOf('Flagged Tags') < html.indexOf('Normalized Tags'),
                'Flagged Tags section renders above Normalized Tags');
            """);
    }

    [Fact]
    public void DeletingASavedRulePostsTheReplacementCollection()
    {
        Run("""
            await manageSavedRule('delete', 'split:0');
            assert.equal(calls.length, 1);
            assert.deepEqual(Object.keys(calls[0]), ['splitRules']);
            assert.equal(calls[0].splitRules.length, 0);
            assert.equal(state.settings.splitRules.length, 0);
            assert.equal(state.settings.consolidations.length, 1);
            """);
    }

    [Fact]
    public void TogglingAndEditingSavedRulesUseTheSameEndpoint()
    {
        Run("""
            await manageSavedRule('toggle', 'consolidation:0');
            assert.equal(calls[0].consolidations[0].enabled, false);
            await manageSavedRule('edit', 'alias:0');
            assert.deepEqual(state.savedRuleEdit, { kind: 'alias', index: 0 });
            const row = { querySelector: selector => {
                const field = selector.match(/data-pg-saved-field="([^"]+)"/)[1];
                return { value: field === 'alias' ? 'HipHop' : 'Hip Hop', checked: false };
            }};
            await manageSavedRule('save', 'alias:0', row);
            assert.equal(calls[1].genreTagAliasRules[0].canonical, 'Hip Hop');
            assert.equal(calls[1].genreTagAliasRules[0].enabled, false);
            assert.equal(state.savedRuleEdit, null);
            """);
    }
}
