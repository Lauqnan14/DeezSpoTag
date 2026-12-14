using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Runs the real page functions in Node against a stub DOM. Rendering a plausible
/// string is not enough: the decisions, the approve gate, the editor round-trip
/// and the exact API body are what a user actually touches.
/// </summary>
public sealed class GenreSplitReviewJsTest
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

        string Slice(string start, string end)
        {
            var from = script.IndexOf(start, StringComparison.Ordinal);
            var to = script.IndexOf(end, from, StringComparison.Ordinal);
            Assert.True(from >= 0 && to > from, "The split review surface must stay findable: " + start);
            return script[from..to];
        }

        var escaping = Slice("    function escapeHtml(", "    function escapeAttribute(");
        var review = Slice("    function renderCompositeReview()", "    function readRegionDirectory(");
        var formStart = script.IndexOf("        byId('pgTaxonForm')?.addEventListener('submit'", StringComparison.Ordinal);
        var formEnd = script.IndexOf("        byId('pgTaxonomyTable')?.addEventListener('click'", formStart, StringComparison.Ordinal);
        Assert.True(formStart >= 0 && formEnd > formStart, "The taxonomy form submit must stay findable.");
        var formSubmit = script[formStart..formEnd];

        return """
            const assert = require('node:assert/strict');
            const apiBase = '/api/personal-genre';

            const elements = new Map();
            const element = (id, value) => {
                const node = {
                    id, value: value ?? '', innerHTML: '', textContent: '', hidden: false,
                    disabled: false, checked: false, open: false, dataset: {}, listeners: {},
                    addEventListener(event, handler) {
                        (this.listeners[event] ||= []).push(handler);
                    },
                    closest() { return null; },
                    querySelector() { return null; },
                    querySelectorAll() { return []; },
                    focus() {}, scrollIntoView() {}, reset() {}, matches() { return false; }
                };
                elements.set(id, node);
                return node;
            };
            const byId = id => elements.get(id) || null;
            let editing = true;
            element('personalGenrePage').classList = { contains: name => name === 'pg-editing' && editing };
            const reviewHost = element('pgCompositeReviewBody', '');
            const separatorHost = element('pgSplitSeparators');
            element('pgTaxonomyBody', '');
            element('pgTaxonDetails');
            element('pgAutoSplitKnownTags');
            element('autotag-save');
            element('pgReviewEditorCancel');
            element('pgTaxonForm');
            element('pgTaxonId'); element('pgTaxonName'); element('pgTaxonKind');
            element('pgTaxonParents'); element('pgTaxonAliases'); element('pgTaxonParentsSuggestions');
            element('pgTaxonAliasesSuggestions');

            let fakeMapPanels = [];
            let fakeSeparatorInputs = [];
            reviewHost.querySelectorAll = selector => selector.includes('.pg-split-map')
                ? fakeMapPanels : [];
            separatorHost.querySelectorAll = selector => selector.includes('data-pg-split-sep')
                ? fakeSeparatorInputs : [];
            const document = { getElementById: byId };

            const state = {
                taxonomy: [
                    { id: 'soul', name: 'Soul', kind: 'genre' },
                    { id: 'afro-fusion', name: 'Afro-Fusion', kind: 'style' }
                ],
                settings: { revision: 'rev-1', compositeSeparators: ['/', '\\', '&'] },
                compositeProposals: [],
                splitDecisions: {}, splitMapQueries: {}, splitMapOpen: {}, reviewEditor: null,
                options: {}, pickerOptionHtml: {}, savedRuleEdit: null
            };
            const calls = [];
            async function requestJson(url, options) {
                calls.push({ url, options, body: options?.body ? JSON.parse(options.body) : null });
                if (url.endsWith('/settings')) return { revision: 'rev-2' };
                return {};
            }
            async function reloadTaxonomy() {}
            async function loadCompositeProposals() {}
            function collectSettings() { return {}; }
            async function saveSettings(payload) {
                calls.push({ url: '/settings', body: payload });
                state.settings = { ...state.settings, revision: 'rev-2', ...payload };
                return state.settings;
            }
            const messages = [];
            function setStatus(message, kind) { messages.push({ message, kind }); }
            function renderSettings() {}

            function escapeAttribute(value) { return escapeHtml(value); }
            function spellingKey(value) {
                return String(value || '').toLowerCase().replace(/[^0-9a-z]/g, '');
            }
            function displaySpelling(value) { return String(value || ''); }
            function originalNameForValue(value) { return value; }
            function renderSavedNormalizationPreferences() { return ''; }
            function isVocabularyEditing() { return false; }
            function renderPicker() { return ''; }
            function pickerOptions(key) {
                return key === 'proposal-target'
                    ? [
                        { value: 'soul', label: 'Soul', kind: 'Genre' },
                        { value: 'afro-fusion', label: 'Afro-Fusion', kind: 'Style' }
                      ]
                    : [];
            }
            function pickerOptionHtml(key) {
                return '<button type="button" class="pg-picker-option" data-pg-picker-option="' + key +
                    '" data-pg-option-value="soul">Soul<small>Genre</small></button>' +
                    '<button type="button" class="pg-picker-option" data-pg-picker-option="' + key +
                    '" data-pg-option-value="afro-fusion">Afro-Fusion<small>Style</small></button>';
            }
            function splitCsv(value) {
                return String(value || '').split(',').map(part => part.trim()).filter(Boolean);
            }
            function collectTaxonRegions() { return ['africa']; }
            function kindToNumber(kind) { return kind === 'genre' ? 1 : 2; }
            function draftFor() { return {}; }
            async function saveVocabularyEdits() {}
            function resetTaxonForm() {
                byId('pgTaxonForm').reset();
                state.reviewEditor = null;
                byId('pgReviewEditorCancel').hidden = true;
                delete byId('pgTaxonForm').dataset.pgExistingTaxon;
                for (const id of ['pgTaxonId', 'pgTaxonName', 'pgTaxonKind', 'pgTaxonParents', 'pgTaxonAliases']) {
                    byId(id).value = '';
                }
            }
            function syncParentFieldVisibility() {}
            function fillTaxonRegions(regions) {}

            function component(raw, taxonId, name, kind, atomic) {
                return {
                    raw, taxonId: taxonId || null, name: name || null, kind: kind || null,
                    matchedBy: taxonId ? 'canonical name' : '', atomic: atomic === true,
                    resolved: Boolean(taxonId)
                };
            }
            function proposal() {
                return {
                    signature: 'unknown:world-african-bongo-flava',
                    rawValue: 'World/African/Bongo-Flava',
                    splitSuggested: true,
                    components: [
                        component('World'),
                        component('African', 'african', 'African', 'Genre'),
                        component('Bongo-Flava', 'bongo-flava', 'Bongo Flava', 'Genre')
                    ]
                };
            }
            state.compositeProposals = [proposal()];

            """ + escaping + """

            """ + review + """

            function bindTaxonFormSubmit() {
            """ + formSubmit + """
            }

            bindSplitReview();
            bindTaxonFormSubmit();

            """ + assertions + string.Empty;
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
    public void ReviewShowsEveryComponentWithItsIdentityOrUnresolvedStatus()
    {
        Run("""
            renderCompositeReview();
            const html = byId('pgCompositeReviewBody').innerHTML;
            assert.match(html, /data-pg-split-signature="unknown:world-african-bongo-flava"/);
            assert.match(html, /Unresolved/);
            assert.match(html, /African/);
            assert.match(html, /Matched by canonical name/);
            assert.match(html, /Bongo Flava/);
            assert.match(html, /Original value/);
            assert.match(html, /Resulting Genre values/);
            assert.match(html, /Resulting Style values/);
            assert.match(html, /Blocked components/);
            """);
    }

    [Fact]
    public void SplitControlsAreExclusiveToEditModeAndIgnoreClicksInViewMode()
    {
        Run("""
            editing = false;
            renderCompositeReview();
            let html = byId('pgCompositeReviewBody').innerHTML;
            assert.match(html, /World\/African\/Bongo-Flava/);
            assert.doesNotMatch(html, /data-pg-split-action|data-pg-split-approve|data-pg-split-signature/);
            const button = {
                dataset: { pgSplitAction: 'block', pgSplitKey: 'unknown:world-african-bongo-flava|0|world' },
                closest(selector) { return selector.includes('data-pg-split-action') ? this : null; }
            };
            byId('pgCompositeReviewBody').listeners.click[0]({
                target: { closest: selector => button.closest(selector) },
                preventDefault() {}, stopPropagation() {}
            });
            assert.deepEqual(Object.keys(state.splitDecisions), []);
            assert.equal(calls.length, 0);
            editing = true;
            renderCompositeReview();
            html = byId('pgCompositeReviewBody').innerHTML;
            assert.match(html, /data-pg-split-action/);
            assert.match(html, /data-pg-split-approve/);
            editing = false;
            renderCompositeReview();
            assert.doesNotMatch(byId('pgCompositeReviewBody').innerHTML, /data-pg-split-action|data-pg-split-approve/);
            """);
    }

    [Fact]
    public void SplitSuggestionsUseOneEditorWhilePlainUnknownsKeepTheirActions()
    {
        Run("""
            state.compositeProposals.push({signature:'unknown:plain', rawValue:'Plain Unknown',
                kind:'unknown', occurrences:1, fields:['Genre'], parts:[]});
            renderCompositeReview();
            let html = byId('pgCompositeReviewBody').innerHTML;
            assert.equal((html.match(/data-pg-split-signature="unknown:world-african-bongo-flava"/g) || []).length, 1);
            assert.doesNotMatch(html, /data-pg-proposal-signature="unknown:world-african-bongo-flava"/);
            assert.match(html, /data-pg-proposal-signature="unknown:plain"/);
            assert.ok(html.indexOf('data-pg-split-signature') < html.indexOf('Plain Unknown'));
            editing = false;
            renderCompositeReview();
            html = byId('pgCompositeReviewBody').innerHTML;
            assert.match(html, /World\/African\/Bongo-Flava/);
            assert.doesNotMatch(html, /data-pg-split-signature/);
            """);
    }

    [Fact]
    public void BlockingOneComponentLeavesTheOthersAndGatesApproval()
    {
        Run("""
            renderCompositeReview();
            let html = byId('pgCompositeReviewBody').innerHTML;
            assert.match(html, /disabled="disabled"/);

            const key = 'unknown:world-african-bongo-flava|0|world';
            const button = {
                dataset: { pgSplitAction: 'block', pgSplitKey: key },
                closest(selector) { return selector.includes('data-pg-split-action') ? this : null; }
            };
            byId('pgCompositeReviewBody').listeners.click[0]({
                target: { closest: selector => button.closest(selector) },
                preventDefault() {}, stopPropagation() {}
            });

            assert.deepEqual(Object.keys(state.splitDecisions), [key]);
            assert.equal(state.splitDecisions[key].action, 'block');
            html = byId('pgCompositeReviewBody').innerHTML;
            assert.doesNotMatch(html, /disabled="disabled"/);
            assert.match(html, /Blocked/);
            """);
    }

    [Fact]
    public void MapPanelIsSearchableAndScrollable()
    {
        Run("""
            const key = 'unknown:world-african-bongo-flava|0|world';
            const mapButton = {
                dataset: { pgSplitAction: 'map', pgSplitKey: key },
                closest(selector) { return selector.includes('data-pg-split-action') ? this : null; }
            };
            byId('pgCompositeReviewBody').listeners.click[0]({
                target: { closest: selector => mapButton.closest(selector) },
                preventDefault() {}, stopPropagation() {}
            });
            let html = byId('pgCompositeReviewBody').innerHTML;
            assert.match(html, /pg-split-map-search/);
            assert.match(html, /pg-split-map-options/);
            assert.match(html, /pg-picker-option/);

            const count = { textContent: '' };
            const soul = { textContent: 'Soul', hidden: false };
            const fusion = { textContent: 'Afro-Fusion', hidden: false };
            const panel = {
                dataset: { pgSplitMap: key },
                querySelector: () => count,
                querySelectorAll: () => [soul, fusion]
            };
            fakeMapPanels = [panel];
            const search = { matches: selector => selector === '.pg-split-map-search', closest: () => panel, value: 'soul' };
            byId('pgCompositeReviewBody').listeners.input[0]({ target: search });
            assert.equal(soul.hidden, false);
            assert.equal(fusion.hidden, true);
            assert.match(count.textContent, /Showing 1 of 2/);
            """);
    }

    [Fact]
    public void BrowseNeedsRowShowsFieldKindWithoutUnknownBadge_AndEditRowIsUnchanged()
    {
        Run("""
            state.compositeProposals = [{ signature: 'unknown:heartbreak', rawValue: 'Heartbreak',
                kind: 'unknown', occurrences: 1, fields: ['Style'], parts: [], sourceValues: ['Heartbreak'] }];
            editing = false;
            renderCompositeReview();
            let html = byId('pgCompositeReviewBody').innerHTML;
            assert.match(html, /genre-intelligence-badge-kind">Style<\/span>/);
            assert.doesNotMatch(html, />Unknown<\/span>/);
            assert.doesNotMatch(html, /seen 1 time · Style/);
            assert.match(html, /seen 1 time<\/span>/);
            editing = true;
            renderCompositeReview();
            html = byId('pgCompositeReviewBody').innerHTML;
            assert.match(html, />Unknown<\/span>/);
            assert.match(html, /seen 1 time · Style/);
            """);
    }

    [Fact]
    public void AutoSplitRemainderRowHasNoIgnoreButOrdinaryUnknownDoes()
    {
        Run("""
            state.compositeProposals = [
                { signature: 'unknown:african-dancehall', rawValue: 'African Dancehall', kind: 'unknown',
                    occurrences: 1, fields: ['Genre'], parts: [], sourceValues: ['African Dancehall'],
                    componentDecisions: [{ raw: 'African Dancehall', action: 'preserve' }] },
                { signature: 'unknown:heartbreak', rawValue: 'Heartbreak', kind: 'unknown',
                    occurrences: 1, fields: ['Style'], parts: [] }
            ];
            editing = true;
            renderCompositeReview();
            const html = byId('pgCompositeReviewBody').innerHTML;
            assert.match(html, /Add as Genre/);
            assert.match(html, /Map to existing/);
            assert.equal((html.match(/data-pg-proposal-action="ignore"/g) || []).length, 1,
                'only the ordinary unknown keeps Ignore');
            """);
    }

    [Fact]
    public void TopSavePersistsStagedAutoSplitThenAnalyzesEachFlaggedTagInOrder()
    {
        Run("""
            (async () => {
            state.compositeProposals = [{ signature: 'unknown:heartbreak', rawValue: 'Heartbreak',
                kind: 'unknown', occurrences: 1, fields: ['Style'], parts: [] }];
            renderCompositeReview();
            const makeRow = (signature, label) => ({
                classList: { add() {}, remove() {} },
                scrollIntoView() {},
                querySelector: selector => selector === '.gi-term-name'
                    ? { textContent: label }
                    : selector === '[data-pg-split-signature]' ? null
                    : { dataset: { pgProposalSignature: signature } }
            });
            document.querySelectorAll = () => [makeRow('unknown:heartbreak', 'Heartbreak')];
            globalThis.saveSettings = async payload => { calls.push({ url: '/settings', body: payload }); return { revision: 'r2', autoSplitKnownTags: true }; };
            globalThis.renderSettings = () => {};
            const box = byId('pgAutoSplitKnownTags');
            box.checked = true;
            await byId('autotag-save').listeners.click[0]();
            assert.ok(calls.some(call => call.url === '/settings' && call.body.autoSplitKnownTags === true),
                'top Save Preferences persists the staged checkbox');
            assert.ok(calls.some(call => call.url.includes('/composite-proposals/auto-split')
                && call.body.signature === 'unknown:heartbreak'), 'each flagged tag is analyzed');
            assert.ok(calls.filter(call => call.url.endsWith('/settings')).length >= 2,
                'settings are re-read after each tag so Genre Normalization updates immediately');
            assert.equal(messages[messages.length - 1].message, 'Auto-Split analysis complete.');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """);
    }

    [Fact]
    public void BlockedComponentCountsAsDecidedBlockedOutcome()
    {
        Run("""
            state.compositeProposals = [{
                signature: 'unknown:blocked-mix', rawValue: 'World/Soul', kind: 'unknown',
                occurrences: 1, fields: ['Genre'], parts: [], splitSuggested: true,
                components: [
                    { raw: 'World', taxonId: null, name: null, kind: null, matchedBy: '', atomic: false, resolved: false, blocked: true },
                    component('Soul', 'soul', 'Soul', 'Genre')
                ]}];
            renderCompositeReview();
            const html = byId('pgCompositeReviewBody').innerHTML;
            assert.match(html, /2 of 2 components decided/);
            assert.match(html, /Blocked components/);
            assert.match(html, />World<\/span>/);
            assert.doesNotMatch(html, /disabled="disabled"/);
            """);
    }

    [Fact]
    public void ApprovePostsEveryDecisionWithTheObservedRevision()
    {
        Run("""
            const item = state.compositeProposals[0];
            state.splitDecisions['unknown:world-african-bongo-flava|0|world'] = {
                action: 'map', targetTaxonId: 'soul', targetName: 'Soul', targetKind: 'Genre'
            };
            const approve = {
                dataset: { pgSplitApprove: item.signature },
                closest(selector) { return selector.includes('data-pg-split-approve') ? this : null; }
            };
            (async () => {
                byId('pgCompositeReviewBody').listeners.click[0]({
                    target: { closest: selector => approve.closest(selector) },
                    preventDefault() {}, stopPropagation() {}
                });
                await new Promise(resolve => setImmediate(resolve));
                const post = calls.find(call => call.url.includes('/composite-proposals/apply-split'));
                assert.ok(post, 'Approve must post the split decision');
                assert.equal(post.body.signature, item.signature);
                assert.equal(post.body.expectedRevision, 'rev-1');
                assert.equal(post.body.components.length, 3);
                assert.deepEqual(post.body.components.map(part => part.action), ['map', 'identity', 'identity']);
                assert.equal(post.body.components[0].targetTaxonId, 'soul');
                assert.match(messages[messages.length - 1].message, /Split approved/);
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """);
    }

    [Fact]
    public void SeparatorToggle_SavesTheChoiceAndReloadsPendingReviews()
    {
        Run("""
            fakeSeparatorInputs = ['/', '\\', '&', ':'].map(value => ({
                dataset: { pgSplitSep: value }, checked: value !== ':', listeners: {},
                addEventListener(event, handler) { (this.listeners[event] ||= []).push(handler); }
            }));
            bindSplitReview();
            fakeSeparatorInputs[3].checked = true;
            let reloaded = false;
            loadCompositeProposals = async () => { reloaded = true; };
            (async () => {
                fakeSeparatorInputs[3].listeners.change[0]();
                await new Promise(resolve => setImmediate(resolve));
                const saved = calls.find(call => call.url === '/settings'
                    && call.body.compositeSeparators);
                assert.ok(saved, 'Toggling a separator must save it');
                assert.ok(saved.body.compositeSeparators.includes(':'));
                assert.equal(reloaded, true, 'Pending reviews must be re-read after a separator change');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """);
    }

    [Fact]
    public void EditorPrefillCancelAndSaveResolveOnlyThatComponent()
    {
        Run("""
            const key = 'unknown:world-african-bongo-flava|0|world';
            openReviewEditor('unknown:world-african-bongo-flava', 0, 'World', 'genre');
            assert.equal(byId('pgTaxonId').value, 'custom-world');
            assert.equal(byId('pgTaxonName').value, 'World');
            assert.equal(byId('pgTaxonKind').value, 'genre');
            assert.equal(byId('pgTaxonDetails').open, true);
            assert.equal(byId('pgReviewEditorCancel').hidden, false);

            byId('pgReviewEditorCancel').listeners.click[0]();
            assert.equal(state.reviewEditor, null);
            assert.equal(state.splitDecisions[key], undefined);
            assert.equal(byId('pgTaxonDetails').open, false);

            openReviewEditor('unknown:world-african-bongo-flava', 0, 'World', 'style');
            byId('pgTaxonName').value = 'World Music';
            byId('pgTaxonAliases').value = 'World Music';
            (async () => {
                const submit = byId('pgTaxonForm').listeners.submit[0];
                await submit({ preventDefault() {} });
                const add = calls.find(call => call.url.endsWith('/taxonomy/custom'));
                assert.ok(add, 'Save must use the existing taxonomy endpoint');
                assert.equal(add.body.name, 'World Music');
                assert.equal(add.body.kind, 2);
                assert.deepEqual(add.body.aliases, ['World Music']);
                assert.deepEqual(add.body.regions, ['africa']);
                assert.equal(state.splitDecisions[key].action, 'add');
                assert.equal(state.splitDecisions[key].kind, 'style');
                assert.equal(state.splitDecisions[key].name, 'World Music');
                assert.equal(state.reviewEditor, null);
                assert.equal(byId('pgTaxonDetails').open, false);
                assert.match(messages[messages.length - 1].message, /returned to the split review/);
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """);
    }
}
