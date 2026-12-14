using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The vocabulary table is a reference surface over roughly 3,900 terms, so it is paged
/// rather than rendered whole.
/// </summary>
/// <remarks>
/// <para>
/// These run the script in Node against a stub DOM instead of asserting on its text.
/// The properties that matter here are behavioural: that the number of rows handed to
/// the DOM never exceeds the selected page size, and that a term which was originally on
/// a later page is still reachable. Both can be satisfied by code that looks correct and
/// behaves wrongly, which is exactly the gap that let the built-in flag defect through
/// with the rest of the suite green.
/// </para>
/// <para>
/// The vocabulary is filtered and sorted before it is paged, in that order. Paging first
/// would make a page hold a slice of a different ordering and would hide terms from
/// search entirely.
/// </para>
/// </remarks>
public sealed class GenreVocabularyPagingSurfaceTest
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
            if (probe is null)
            {
                return false;
            }

            return probe.WaitForExit(10000) && probe.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// The paging surface, lifted out of the page script with just enough scaffolding to
    /// run: the real filter, sort, slice, row renderer and pager.
    /// </summary>
    private static string Harness(string assertions)
    {
        var script = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));

        var regionStart = script.IndexOf("    function matchesRegion(", StringComparison.Ordinal);
        var regionEnd = script.IndexOf("    // The world map is a separate", StringComparison.Ordinal);
        var reviewStart = script.IndexOf("    function originalNameForValue(", StringComparison.Ordinal);
        var reviewEnd = script.IndexOf("    function readRegionDirectory(", StringComparison.Ordinal);
        var controlsStart = script.IndexOf("    /// Wires the vocabulary filters, sort and pager.", StringComparison.Ordinal);
        var controlsEnd = script.IndexOf("    function collectTaxonRegions(", StringComparison.Ordinal);
        var scopeStart = script.IndexOf("    function renderRegionScopeHint(", StringComparison.Ordinal);
        var scopeEnd = script.IndexOf("    function bindTaxonomy(", StringComparison.Ordinal);
        var pageStart = script.IndexOf("    const taxonomyPage =", StringComparison.Ordinal);
        var pageEnd = script.IndexOf("    function fillTaxonForm(", StringComparison.Ordinal);

        Assert.True(regionStart >= 0 && regionEnd > regionStart, "The region filter must stay findable.");
        Assert.True(reviewStart >= 0 && reviewEnd > reviewStart, "The shared review block must stay findable.");
        Assert.True(controlsStart >= 0 && controlsEnd > controlsStart, "The control bindings must stay findable.");
        Assert.True(scopeStart >= 0 && scopeEnd > scopeStart, "The region scope hint must stay findable.");
        Assert.True(pageStart >= 0 && pageEnd > pageStart, "The paging surface must stay findable.");

        var region = script[regionStart..regionEnd];
        var review = script[reviewStart..reviewEnd];
        // The bindings are included so the tests drive the controls the user actually
        // touches. Calling the handlers directly would let a pager pass while its
        // button was wired to nothing.
        var controls = script[controlsStart..controlsEnd];
        var scopeHint = script[scopeStart..scopeEnd];
        var paging = script[pageStart..pageEnd];
        var escapeStart = script.IndexOf("    function escapeHtml(", StringComparison.Ordinal);
        var escapeEnd = script.IndexOf("    function escapeAttribute(", escapeStart, StringComparison.Ordinal);
        Assert.True(escapeStart >= 0 && escapeEnd > escapeStart);
        var escaping = script[escapeStart..escapeEnd];

        return $$"""
            const assert = require('node:assert/strict');

            // --- stub DOM ---------------------------------------------------------
            const elements = new Map();
            const element = (id, value) => {
                const node = { id, value: value ?? '', textContent: '', disabled: false,
                    innerHTML: '', dataset: {}, handlers: {},
                    addEventListener(event, handler) { this.handlers[event] = handler; },
                    closest() { return null; } };
                elements.set(id, node);
                return node;
            };
            element('pgTaxonomyBody', '');
            element('pgCompositeReviewBody', '');
            const pageMode = { editing: false };
            const page = { classList: { contains: name => name === 'pg-editing' && pageMode.editing } };
            elements.set('personalGenrePage', page);
            element('pgTaxonomySearch', '');
            element('pgTaxonomyKindFilter', '');
            element('pgTaxonomyOriginFilter', '');
            element('pgTaxonomySort', 'name');
            element('pgTaxonomyPageSize', '100');
            element('pgTaxonomyPagerSummary', '');
            element('pgTaxonomyPagerPosition', '');
            element('pgRegionScopeHint', '');
            element('pgTaxonomyPrev', '');
            element('pgTaxonomyNext', '');

            const document = { getElementById: id => elements.get(id) || null };
            const byId = id => elements.get(id) || null;

            // --- stubs the paging surface legitimately depends on ------------------
            const state = { taxonomy: [], region: 'global', continent: 'global', country: '', countries: [],
                settings: {}, aliasRules: [], compositeProposals: [] };
            {{escaping}}
            const escapeAttribute = escapeHtml;
            const regionName = slug => slug;
            const fillTaxonForm = () => {};

            function rowCount() {
                return (byId('pgTaxonomyBody').innerHTML.match(/<tr/g) || []).length;
            }

            function makeTerm(index, overrides) {
                return Object.assign({
                    id: 'term-' + index,
                    name: 'Term ' + index,
                    kind: 'genre',
                    origin: 'researched',
                    editable: false,
                    regions: [],
                    parentIds: [],
                    aliases: []
                }, overrides || {});
            }

            {{review}}

            {{region}}

            {{scopeHint}}

            {{controls}}

            {{paging}}

            bindTaxonomyControls();

            {{assertions}}
            """;
    }

    /// <summary>
    /// The Style Construction surface, lifted out of the page script with a stub
    /// DOM and a recording API so a form can be submitted the way a user submits it.
    /// </summary>
    private static string DecisionHarness(string assertions)
    {
        var script = File.ReadAllText(RepoFile("DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));
        var start = script.IndexOf("    function bindDecisions()", StringComparison.Ordinal);
        var end = script.IndexOf("    /// The decision target picker holds the whole taxonomy.", StringComparison.Ordinal);
        var helpersStart = script.IndexOf("    /// Action is an int on the wire", StringComparison.Ordinal);
        var helpersEnd = script.IndexOf("    function formatTaxon(id)", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "The decision surface must stay findable.");
        Assert.True(helpersStart >= 0 && helpersEnd > helpersStart, "The decision formatters must stay findable.");
        var decisions = script[start..end];
        var helpers = script[helpersStart..helpersEnd];

        return $$"""
            const assert = require('node:assert/strict');
            const apiBase = '/api/personal-genre';

            const elements = new Map();
            const element = (id, value) => {
                const node = { id, value: value ?? '', checked: false, innerHTML: '', required: false,
                    handlers: {}, dataset: {}, listeners: {},
                    addEventListener(event, handler) { this.handlers[event] = handler; },
                    closest() { return { classList: { toggle() {} } }; },
                    reset() {}, focus() {},
                    classList: { toggle() {} } };
                elements.set(id, node);
                return node;
            };
            for (const id of ['pgDecisionForm', 'pgDecisionId', 'pgDecisionValue', 'pgDecisionInputField',
                              'pgDecisionAction', 'pgDecisionTarget', 'pgDecisionOrigin', 'pgDecisionPriority',
                              'pgDecisionEnabled', 'pgDecisionReset', 'pgDecisionsBody']) element(id);
            const byId = id => elements.get(id) || null;
            const document = { getElementById: byId, querySelectorAll: () => [] };

            const state = { taxonomy: [{id:'hip-hop', name:'Hip-Hop', kind:'genre'}], decisions: [] };
            const calls = [];
            let status = '';
            const setStatus = message => { status = message; };
            const confirmAction = async () => true;
            const escapeHtml = value => String(value ?? '').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;');
            const escapeAttribute = escapeHtml;
            const toInt = (value, fallback) => Number.isFinite(Number.parseInt(value,10)) ? Number.parseInt(value,10) : fallback;
            const nullableText = value => String(value || '').trim() || null;
            const formatInputField = value => value ? escapeHtml(String(value)) : '<span class="text-muted">Any field</span>';
            const formatTaxon = id => escapeHtml(state.taxonomy.find(t => t.id === id)?.name || id || 'Unknown');
            const populateTaxonSelects = () => {};
            async function requestJson(url, options = {}) {
                calls.push({url, options});
                if (options.method === 'POST') {
                    const body = JSON.parse(options.body);
                    state.decisions.push({...body, id: state.decisions.length + 1});
                    return state.decisions.at(-1);
                }
                if (options.method === 'DELETE') return null;
                return state.decisions;
            }

            {{helpers}}

            {{decisions}}

            bindDecisions();

            // Node treats a script with both require() and top-level await as
            // ambiguous, so the asynchronous assertions run in their own function.
            (async () => {
            {{assertions}}
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """;
    }

    private static void RunDecision(string assertions)
    {
        if (!NodeIsAvailable()) return;

        using var process = Process.Start(new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        })!;
        process.StandardInput.Write(DecisionHarness(assertions));
        process.StandardInput.Close();

        Assert.True(process.WaitForExit(30000));
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.ExitCode == 0, error);
    }

    private static void Run(string assertions)
    {
        if (!NodeIsAvailable())
        {
            // Node is used by other tests in this suite but is not a build dependency,
            // so its absence skips rather than fails.
            return;
        }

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
    public void TableUsesEscapedOriginalNameWithoutChangingIdentity()
    {
        Run("""
            state.taxonomy = [makeTerm(0, {name:'Alternative CCM <test>', editable:true, origin:'custom'})];
            renderTaxonomy();
            const html = byId('pgTaxonomyBody').innerHTML;
            // Original name is escaped in the UI while the stored identity stays raw.
            assert.ok(html.includes('Alternative CCM &lt;test&gt;</button>'));
            assert.ok(html.includes('value="Alternative CCM &lt;test&gt;"'));
            assert.ok(!html.includes('Alternative CCM <test>'));
            assert.ok(html.includes('data-pg-edit-taxon="term-0"'));
            assert.equal(state.taxonomy[0].name, 'Alternative CCM <test>');
            """);
    }

    [Fact]
    public void PendingCombinedValuesRenderAtTheTopOfTheSharedListInBothModes()
    {
        Run("""
            state.settings = { advancedCompositeNormalization: true };
            state.taxonomy = [makeTerm(0, {
                id: 'hip-hop', name: 'Hip-Hop', aliases: ['Hip Hop', 'HipHop', 'Rap/HipHop'], origin: 'custom'
            })];
            state.compositeProposals = [{
                signature: 'hip-hop|rap', rawValue: 'Hip-Hop/Rap', parts: ['Hip-Hop', 'Rap'],
                occurrences: 2, sourceValues: ['Hip-Hop/Rap', 'Rap/Hip-hop']
            }];
            renderCompositeReview();
            const view = byId('pgCompositeReviewBody').innerHTML;
            assert.ok(view.includes('Flagged Tags'));
            assert.ok(view.includes('colspan="6"'));
            assert.ok(view.includes('Hip-Hop'));
            assert.ok(view.includes('Rap/Hip-Hop'));
            assert.ok(view.includes('genre-intelligence-edit-only'));
            assert.ok(!byId('pgTaxonomyBody').innerHTML.includes('Hip-Hop/Rap'));

            pageMode.editing = true;
            renderCompositeReview();
            const edit = byId('pgCompositeReviewBody').innerHTML;
            assert.ok(edit.includes('colspan="9"'));
            assert.ok(edit.includes('data-pg-proposal-action="accept" data-pg-proposal-signature="hip-hop|rap"'));

            renderTaxonomy();
            const row = byId('pgTaxonomyBody').innerHTML;
            assert.ok(row.includes('data-pg-original-name'));
            assert.ok(row.includes('class="gi-original-name-input genre-intelligence-edit-only"'));
            assert.ok(row.includes('Make original'));
            assert.ok(row.includes('pg-chip-make-original'));
            assert.ok(row.includes('fa-star'));
            assert.ok(row.includes('Rap/HipHop'));
            assert.ok(row.includes('Custom'));
            assert.ok(row.includes('genre-intelligence-edit-only">')); // Actions stays edit-only.
            """);
    }

    [Fact]
    public void SavedNormalizationPreferencesAreSearchableCustomRowsWithoutEnablingCompositeDetection()
    {
        Run("""
            state.settings = {
                advancedCompositeNormalization: false,
                splitRules: [{sourceValue:'Legacy Rap Name', parts:['Rap','HipHop'], enabled:true}],
                consolidations: [{sourceValue:'Old Soul Name', targetTaxonId:'soul', writtenSpelling:'My Soul', preserveWrittenSpelling:true, enabled:true}]
            };
            state.taxonomy = [makeTerm(0, {id:'soul', name:'Soul'})];
            renderCompositeReview();
            let html = byId('pgCompositeReviewBody').innerHTML;
            assert.ok(html.includes('Legacy Rap Name'));
            assert.ok(html.includes('Old Soul Name'));
            assert.ok(html.includes('My Soul'));
            assert.ok(html.includes('Custom'));
            assert.ok(!html.includes('&rarr;'), 'saved rows render targets and source in their own columns, not one arrow cell');
            byId('pgTaxonomyKindFilter').value = 'genre';
            renderTaxonomy();
            assert.ok(byId('pgCompositeReviewBody').innerHTML.includes('Old Soul Name'));
            byId('pgTaxonomyKindFilter').value = '';
            byId('pgTaxonomySearch').value = 'old soul';
            renderTaxonomy();
            html = byId('pgCompositeReviewBody').innerHTML;
            assert.ok(html.includes('Old Soul Name'));
            assert.ok(!html.includes('Legacy Rap Name'));
            byId('pgTaxonomyOriginFilter').value = 'built-in';
            renderTaxonomy();
            assert.ok(!byId('pgCompositeReviewBody').innerHTML.includes('Old Soul Name'));
            """);
    }

    [Fact]
    public void StreamingAliasesSearchTheSameCustomPreferredNameAndDisabledPreferencesRemainVisible()
    {
        Run("""
            state.settings = {normalizeGenreTags:false,
                genreTagAliasRules:[{alias:'Old Personal Name',canonical:'HipHop',enabled:true}],
                customGenreTagAliasRules:[{alias:'Old Personal Name',canonical:'HipHop',enabled:true}]};
            state.taxonomy = [makeTerm(0, {id:'hip-hop', name:'HipHop', origin:'custom', aliases:['Hip-Hop','Hip Hop','Hip-Hop/Rap','Rap/Hip-Hop']})];
            for (const query of ['hip-hop/rap','rap/hip-hop','hiphop/rap','rap/hip hop']) {
                byId('pgTaxonomySearch').value = query;
                byId('pgTaxonomyOriginFilter').value = 'custom';
                renderTaxonomy();
                assert.ok(byId('pgTaxonomyBody').innerHTML.includes('value="HipHop"'));
                assert.ok(byId('pgTaxonomyBody').innerHTML.includes('Custom'));
            }
            byId('pgTaxonomySearch').value = 'old personal';
            renderTaxonomy();
            const html=byId('pgCompositeReviewBody').innerHTML;
            assert.ok(html.includes('Old Personal Name'));
            assert.ok(html.includes('Disabled'));
            assert.ok(html.includes('Custom'));
            // A preference already represented by the term's preferred name
            // and aliases belongs on that row, not in a duplicate rule row.
            state.settings = {normalizeGenreTags:true,
                genreTagAliasRules:[{alias:'Hip-Hop',canonical:'HipHop',enabled:true}],
                customGenreTagAliasRules:[{alias:'Hip-Hop',canonical:'HipHop',enabled:true}]};
            byId('pgTaxonomySearch').value = '';
            renderTaxonomy();
            assert.ok(!byId('pgCompositeReviewBody').innerHTML.includes('Normalized Tags'));
            assert.ok(byId('pgTaxonomyBody').innerHTML.includes('value="HipHop"'));
            """);
    }

    /// <summary>
    /// Vocabulary chips are capitalized with the user's preferred spelling;
    /// edit inputs and saved edits keep the raw stored values.
    /// </summary>
    [Fact]
    public void VocabularyChipsAreCapitalizedWhileEditsKeepRawValues()
    {
        Run("""
            state.taxonomy = [makeTerm(0, {
                name:'kenyan drill',
                aliases:['boomba','kapuka rap','afro hip hop','2-step'],
                parentIds:['hip-hop','r&b']
            })];
            renderTaxonomy();
            const html = byId('pgTaxonomyBody').innerHTML;
            assert.ok(html.includes('<span>Boomba</span>'));
            assert.ok(html.includes('<span>Kapuka Rap</span>'));
            assert.ok(html.includes('<span>Afro Hip Hop</span>'));
            assert.ok(html.includes('<span>Hip-Hop</span>'));
            assert.ok(html.includes('<span>R&amp;B</span>'));
            assert.ok(html.includes('<span>2-step</span>'));
            assert.ok(html.includes('data-pg-token="hip-hop"'));
            assert.ok(html.includes('data-pg-make-original="boomba"'));
            """);
    }

    [Fact]
    public void DisplayCapitalizesCapturedValuesWithRAndBDefault()
    {
        Run("""
            state.taxonomy = [makeTerm(0, {
                name:'adult contemporary R&B',
                aliases:['Rnb','alternative RnB','R And B','Rhythm And Blues','RnB/Swing'],
                parentIds:['rnb','bongo flava RnB']
            })];
            state.termEdits = [{ taxonId:'x', originalName:'RnB' }];
            renderTaxonomy();
            const html = byId('pgTaxonomyBody').innerHTML;
            assert.ok(html.includes('>Adult Contemporary R&amp;B</button>'));
            assert.ok(html.includes('<span>R&amp;B</span>'), 'Rnb defaults to R&B');
            assert.ok(html.includes('<span>Alternative R&amp;B</span>'));
            assert.ok(html.includes('<span>Bongo Flava R&amp;B</span>'));
            assert.ok(html.includes('<span>R&amp;B/Swing</span>'));
            assert.ok(html.includes('value="adult contemporary R&amp;B"'), 'the editor keeps the raw value');
            """);
    }

    [Fact]
    public void DisplayCapitalizesAliasesAndParentsWithoutThePreferredSpelling()
    {
        Run("""
            state.taxonomy = [makeTerm(0, {
                name:'Swedish HipHop',
                aliases:['Swedish hip-hop','Svensk hiphop'],
                parentIds:['hip-hop']
            })];
            state.termEdits = [{ taxonId:'hip-hop', originalName:'HipHop' }];
            renderTaxonomy();
            const html = byId('pgTaxonomyBody').innerHTML;
            assert.ok(html.includes('>Swedish HipHop</button>'), 'the final name keeps the preference');
            assert.ok(html.includes('<span>Swedish Hip-Hop</span>'), 'captured aliases are capitalized, not rewritten');
            assert.ok(html.includes('<span>Svensk Hiphop</span>'), 'a separator-free spelling stays separator-free when capitalized');
            assert.ok(html.includes('<span>Hip-Hop</span>'), 'parents are capitalized, not rewritten');
            assert.ok(html.includes('data-pg-token="Swedish hip-hop"'));
            """);
    }

    /// <summary>
    /// The edit-only Associations cell contains only the editable fields. Findings
    /// and stale source payloads must never render in the row.
    /// </summary>
    [Fact]
    public void AssociationsCellRendersOnlyEditableFields()
    {
        Run("""
            const cell = renderResearch({
                research: {
                    status: 'Verified',
                    finding: 'Kenyan hip-hop style whose studio sound separates it from Genge.',
                    sources: ['https://en.wikipedia.org/wiki/Genre'],
                    places: [{ slug: 'lagos', name: 'Lagos' }],
                    era: '1990s'
                }
            });
            assert.ok(cell.includes('pg-associations-editor-grid'));
            assert.ok(cell.includes('Verified'));
            assert.ok(cell.includes('Lagos'));
            assert.ok(!cell.includes('Kenyan hip-hop style'));
            assert.ok(!cell.toLowerCase().includes('wikipedia'));
            assert.ok(!cell.includes('https://'));
            assert.ok(!cell.includes('Edit associations'));
            assert.ok(!cell.includes('pg-associations-empty'));
            """);
    }

    // ------------------------------------------------------------------ row count

    /// <summary>
    /// The whole point of paging: a 3,900-term vocabulary must not become 3,900 rows in
    /// the document. The default page is 100.
    /// </summary>
    [Fact]
    public void TheRenderedRowCountNeverExceedsTheDefaultPageSize()
    {
        Run("""
            state.taxonomy = Array.from({ length: 3901 }, (_, index) => makeTerm(index));

            renderTaxonomy();
            assert.equal(rowCount(), 100, 'default page is 100 rows');
            assert.equal(byId('pgTaxonomyPagerSummary').textContent, '1–100 of 3901');

            // Every page holds the same bounded number of rows.
            byId('pgTaxonomyNext').handlers.click();
            assert.equal(rowCount(), 100);
            assert.equal(byId('pgTaxonomyPagerPosition').textContent, 'Page 2 of 40');

            byId('pgTaxonomyNext').handlers.click();
            assert.equal(byId('pgTaxonomyPagerSummary').textContent, '201–300 of 3901');
            """);
    }

    /// <summary>
    /// The last page is short, and a partial page is not padded or dropped.
    /// </summary>
    [Fact]
    public void TheLastPageHoldsOnlyTheRowsThatRemain()
    {
        Run("""
            state.taxonomy = Array.from({ length: 250 }, (_, index) => makeTerm(index));

            renderTaxonomy();
            assert.equal(rowCount(), 100);
            assert.equal(byId('pgTaxonomyPagerSummary').textContent, '1–100 of 250');

            byId('pgTaxonomyNext').handlers.click();
            assert.equal(rowCount(), 100);

            byId('pgTaxonomyNext').handlers.click();
            assert.equal(rowCount(), 50, 'the last page holds what is left');
            assert.equal(byId('pgTaxonomyPagerSummary').textContent, '201–250 of 250');
            assert.equal(byId('pgTaxonomyNext').disabled, true);
            """);
    }

    [Theory]
    [InlineData("50", 50)]
    [InlineData("100", 100)]
    [InlineData("250", 250)]
    public void TheSelectedPageSizeIsWhatReachesTheDocument(string selected, int expected)
    {
        Run($$"""
            state.taxonomy = Array.from({ length: 900 }, (_, index) => makeTerm(index));
            byId('pgTaxonomyPageSize').value = '{{selected}}';

            byId('pgTaxonomyPageSize').handlers.change({ target: byId('pgTaxonomyPageSize') });

            assert.equal(rowCount(), {{expected}});
            assert.equal(
                byId('pgTaxonomyPagerSummary').textContent,
                '1–' + {{expected}} + ' of 900');
            """);
    }

    /// <summary>
    /// Only 50, 100 and 250 are offered. Anything else falls back to the default rather
    /// than silently rendering the entire vocabulary.
    /// </summary>
    [Fact]
    public void AnUnlistedPageSizeFallsBackToTheDefault()
    {
        Run("""
            state.taxonomy = Array.from({ length: 900 }, (_, index) => makeTerm(index));
            byId('pgTaxonomyPageSize').value = '900';

            byId('pgTaxonomyPageSize').handlers.change({ target: byId('pgTaxonomyPageSize') });

            assert.equal(rowCount(), 100);
            """);
    }

    // ------------------------------------------------------------------ reachability

    /// <summary>
    /// Filtering runs over the whole vocabulary, not the current page, so a term that was
    /// originally hundreds of rows down is still found by searching for it. Paging first
    /// would make search silently miss it.
    /// </summary>
    /// <summary>
    /// Kapuka is an African style. Searching its name or alias must find it from
    /// Africa and from Global. Global search spans the full vocabulary.
    /// </summary>
    [Fact]
    public void SearchingKapukaUnderAfricaFindsIt()
    {
        Run("""
            state.region = state.continent = 'africa';
            state.taxonomy = [
                ...Array.from({ length: 250 }, (_, i) => makeTerm(i, { regions: ['africa'], kind: 'style' })),
                makeTerm(900, {
                    id: 'kapuka',
                    name: 'Kapuka',
                    displayName: 'Kapuka',
                    kind: 'style',
                    regions: ['africa'],
                    aliases: ['Boomba', 'Kapuka rap']
                })
            ];
            byId('pgTaxonomySearch').value = 'Kapuka';
            byId('pgTaxonomySearch').handlers.input();
            assert.equal(rowCount(), 1);
            assert.ok(byId('pgTaxonomyBody').innerHTML.includes('kapuka'));
            byId('pgTaxonomySearch').value = 'Boomba';
            byId('pgTaxonomySearch').handlers.input();
            assert.equal(rowCount(), 1);
            state.region = state.continent = 'global';
            byId('pgTaxonomySearch').value = 'Kapuka';
            byId('pgTaxonomySearch').handlers.input();
            assert.equal(rowCount(), 1, 'search spans every region even from Global');
            assert.ok(byId('pgTaxonomyBody').innerHTML.includes('kapuka'));
            assert.match(byId('pgRegionScopeHint').textContent, /Searching every region/);
            """);
    }

    [Fact]
    public void SearchingAPickedRegionFiltersBeforePaging()
    {
        Run("""
            state.continent = 'asia';
            state.region = 'southeast-asia';
            state.taxonomy = [
                ...Array.from({length: 250}, (_, index) => makeTerm(index, {
                    name: 'Pop term ' + index, browseScopes: ['asia', 'east-asia']
                })),
                makeTerm(900, {id:'thai-pop', name:'Thai Pop', browseScopes:['asia', 'southeast-asia']})
            ];
            byId('pgTaxonomySearch').value = 'pop';
            byId('pgTaxonomySearch').handlers.input();
            assert.equal(rowCount(), 1);
            assert.match(byId('pgTaxonomyBody').innerHTML, /data-pg-taxon="thai-pop"/);
            assert.equal(byId('pgTaxonomyPagerSummary').textContent, '1–1 of 1');
            """);
    }

    [Fact]
    public void SearchFindsATermThatWasOnAnotherPage()
    {
        Run("""
            state.taxonomy = Array.from({ length: 3901 }, (_, index) => makeTerm(index));
            // Named so that it sorts last by name, which is the position a paging bug
            // would strand it in.
            state.taxonomy[3456] = makeTerm(3456, { id: 'zz-needle', name: 'Zz Needle In A Haystack' });

            renderTaxonomy();
            assert.ok(!byId('pgTaxonomyBody').innerHTML.includes('Zz Needle'),
                'it must genuinely be off the first page');
            for (let page = 0; page < 20; page += 1) byId('pgTaxonomyNext').handlers.click();
            assert.ok(!byId('pgTaxonomyBody').innerHTML.includes('Zz Needle'));

            byId('pgTaxonomySearch').value = 'needle in a haystack';
            byId('pgTaxonomySearch').handlers.input();

            assert.equal(rowCount(), 1);
            assert.ok(byId('pgTaxonomyBody').innerHTML.includes('Zz Needle In A Haystack'));
            assert.equal(byId('pgTaxonomyPagerSummary').textContent, '1–1 of 1');
            """);
    }

    [Fact]
    public void SearchAlsoMatchesIdsParentsAndAliases()
    {
        Run("""
            state.taxonomy = Array.from({ length: 500 }, (_, index) => makeTerm(index));
            state.taxonomy[400] = makeTerm(400, {
                id: 'zz-alias-needle',
                name: 'ZZ Alias Needle',
                aliases: ['sharptown'],
                parentIds: ['drum-and-bass']
            });

            for (const [field, value] of [['zz-alias', ''], ['sharptown', ''], ['drum-and-bass', '']]) {
                byId('pgTaxonomySearch').value = field;
                byId('pgTaxonomySearch').handlers.input();
                assert.equal(rowCount(), 1, 'search must find it by ' + field);
            }
            """);
    }

    [Fact]
    public void TheOriginFilterNarrowsTheWholeVocabulary()
    {
        Run("""
            state.taxonomy = [
                ...Array.from({ length: 300 }, (_, i) => makeTerm(i, { origin: 'researched' })),
                ...Array.from({ length: 150 }, (_, i) => makeTerm(1000 + i, { origin: 'core' })),
                ...Array.from({ length: 40 }, (_, i) => makeTerm(2000 + i, { origin: 'custom', editable: true }))
            ];

            for (const [origin, total] of [['built-in', 450], ['custom', 40]]) {
                byId('pgTaxonomyOriginFilter').value = origin;
                byId('pgTaxonomyOriginFilter').handlers.input();

                // Counting is over the whole filtered result, so the page count is the
                // filtered total, not a slice of the 490 on offer.
                assert.equal(
                    byId('pgTaxonomyPagerPosition').textContent,
                    'Page 1 of ' + Math.ceil(total / 100), origin);
                assert.equal(byId('pgTaxonomyPagerSummary').textContent,
                    '1–' + Math.min(100, total) + ' of ' + total, origin);
                assert.equal(rowCount(), Math.min(100, total), origin);
            }
            """);
    }

    [Fact]
    public void TheKindFilterNarrowsTheWholeVocabulary()
    {
        Run("""
            state.taxonomy = [
                ...Array.from({ length: 200 }, (_, i) => makeTerm(i, { kind: 'genre' })),
                ...Array.from({ length: 120 }, (_, i) => makeTerm(500 + i, { kind: 'style' })),
                ...Array.from({ length: 5 }, (_, i) => makeTerm(900 + i, { kind: 'context' }))
            ];

            byId('pgTaxonomyKindFilter').value = 'context';
            byId('pgTaxonomyKindFilter').handlers.input();

            assert.equal(rowCount(), 5);
            assert.equal(byId('pgTaxonomyPagerSummary').textContent, '1–5 of 5');
            """);
    }

    /// <summary>
    /// Changing any filter returns to the first page. Without this the user can be left
    /// on page 40 of a result set that now has one page, staring at an empty table.
    /// </summary>
    [Fact]
    public void AnyFilterChangeReturnsToTheFirstPage()
    {
        Run("""
            // Two kinds and three origins, so every filter leaves a result set of a
            // known size and the page count after filtering is predictable.
            state.taxonomy = Array.from({ length: 3900 }, (_, index) => makeTerm(index, {
                kind: index % 2 ? 'style' : 'genre',
                origin: index % 3 ? 'researched' : 'core'
            }));

            const advance = () => { for (let p = 0; p < 5; p += 1) byId('pgTaxonomyNext').handlers.click(); };

            // Each control is exercised from page 6, where a missing reset would leave
            // the table on the last page or on an empty one, never on page 1.
            for (const [id, value, pages] of [
                ['pgTaxonomySearch', 'term', 39],        // every term
                ['pgTaxonomyKindFilter', 'style', 20],   // 1,950 of them
                ['pgTaxonomyOriginFilter', 'built-in', 39], // all shipped terms
                ['pgTaxonomySort', 'kind', 39]           // reorders only
            ]) {
                byId('pgTaxonomySearch').value = '';
                byId('pgTaxonomyKindFilter').value = '';
                byId('pgTaxonomyOriginFilter').value = '';
                byId('pgTaxonomySort').value = 'name';

                renderTaxonomy();
                assert.equal(byId('pgTaxonomyPagerPosition').textContent, 'Page 1 of 39', 'setup for ' + id);
                advance();
                assert.equal(byId('pgTaxonomyPagerPosition').textContent, 'Page 6 of 39', 'setup for ' + id);

                byId(id).value = value;
                byId(id).handlers.input();

                assert.equal(
                    byId('pgTaxonomyPagerPosition').textContent,
                    'Page 1 of ' + pages, id + ' must return to the first page');
            }
            """);
    }

    /// <summary>
    /// A region change is a filter change, and goes through the same reset.
    /// </summary>
    [Fact]
    public void ChangingThePageSizeReturnsToTheFirstPage()
    {
        Run("""
            state.taxonomy = Array.from({ length: 3901 }, (_, index) => makeTerm(index));
            renderTaxonomy();
            byId('pgTaxonomyNext').handlers.click();
            byId('pgTaxonomyNext').handlers.click();
            assert.equal(byId('pgTaxonomyPagerPosition').textContent, 'Page 3 of 40');

            byId('pgTaxonomyPageSize').value = '250';
            byId('pgTaxonomyPageSize').handlers.change({ target: byId('pgTaxonomyPageSize') });

            assert.equal(byId('pgTaxonomyPagerPosition').textContent, 'Page 1 of 16');
            assert.equal(rowCount(), 250);
            """);
    }

    /// <summary>
    /// The pager cannot walk past either end.
    /// </summary>
    [Fact]
    public void ThePagerIsBoundedAtBothEnds()
    {
        Run("""
            state.taxonomy = Array.from({ length: 3901 }, (_, index) => makeTerm(index));
            renderTaxonomy();

            assert.equal(byId('pgTaxonomyPrev').disabled, true);
            for (let page = 0; page < 60; page += 1) byId('pgTaxonomyNext').handlers.click();

            assert.equal(byId('pgTaxonomyNext').disabled, true);
            assert.equal(byId('pgTaxonomyPagerPosition').textContent, 'Page 40 of 40');
            assert.equal(byId('pgTaxonomyPagerSummary').textContent, '3901–3901 of 3901');
            """);
    }

    // ------------------------------------------------------------------ sorting

    /// <summary>
    /// Sorting orders the whole filtered set, so the first page is the true top of the
    /// ordering rather than a slice of it.
    /// </summary>
    [Fact]
    public void SortingAppliesToTheWholeSetNotJustTheCurrentPage()
    {
        Run("""
            // Names are the reverse of their position, so a whole-set sort and a
            // sort-of-the-current-page produce visibly different first pages.
            state.taxonomy = Array.from({ length: 300 }, (_, index) =>
                makeTerm(index, { name: 'Term ' + (300 - index) }));

            renderTaxonomy();
            let html = byId('pgTaxonomyBody').innerHTML;

            assert.ok(!html.includes('Term 300'),
                'sorting only the current page would put Term 300, the raw first row, on page one');
            assert.ok(html.includes('Term 1<'), 'page one begins at the top of the name ordering');
            assert.ok(html.includes('Term 101'), 'page one holds the first 100 of the ordering');

            // Moving through the ordering must arrive at the largest name, not at the
            // end of the raw array.
            for (let page = 0; page < 2; page += 1) byId('pgTaxonomyNext').handlers.click();
            html = byId('pgTaxonomyBody').innerHTML;
            assert.ok(html.includes('Term 300'), 'the largest names are on the final page');
            assert.equal(rowCount(), 100);

            // Sorting by kind over the same set stays bounded and stays a whole-set sort.
            byId('pgTaxonomySort').value = 'kind';
            byId('pgTaxonomySort').handlers.input();
            assert.equal(rowCount(), 100);
            """);
    }

    // ------------------------------------------------------------------ provenance

    [Theory]
    [InlineData("core", "In-built", "built-in")]
    [InlineData("researched", "In-built", "built-in")]
    [InlineData("custom", "Custom", "custom")]
    public void EachOriginIsBadgedWithItsOwnLabel(string origin, string label, string modifier)
    {
        Run($$"""
            state.taxonomy = [makeTerm(0, { origin: '{{origin}}', editable: {{(origin == "custom").ToString().ToLowerInvariant()}} })];
            renderTaxonomy();

            const html = byId('pgTaxonomyBody').innerHTML;
            assert.ok(html.includes('genre-intelligence-badge-{{modifier}}'), 'badge modifier for ' + '{{origin}}');
            assert.ok(html.includes('>{{label}}<'), 'badge label for ' + '{{origin}}');
            """);
    }

    /// <summary>
    /// Every term can update its Original name and aliases. Only a custom term
    /// can be deleted; protected built-in identities remain in place.
    /// </summary>
    [Theory]
    [InlineData("core", false)]
    [InlineData("researched", false)]
    [InlineData("custom", true)]
    public void EveryTermCanBeUpdatedButOnlyCustomTermsCanBeDeleted(string origin, bool canDelete)
    {
        Run($$"""
            state.taxonomy = [makeTerm(0, { origin: '{{origin}}', editable: {{(canDelete ? "true" : "false")}} })];
            renderTaxonomy();

            const html = byId('pgTaxonomyBody').innerHTML;
            assert.ok(html.includes('data-pg-edit-taxon'), '{{origin}} Update');
            assert.equal(html.includes('data-pg-delete-taxon'), {{(canDelete ? "true" : "false")}}, '{{origin}} Delete');
            """);
    }

    /// <summary>
    /// An empty result says so rather than rendering a header-only table.
    /// </summary>
    [Fact]
    public void AnEmptyResultIsReportedAsSuch()
    {
        Run("""
            state.taxonomy = Array.from({ length: 300 }, (_, index) => makeTerm(index));
            byId('pgTaxonomySearch').value = 'nothing matches this';
            byId('pgTaxonomySearch').handlers.input();

            assert.equal(rowCount(), 1, 'a single explanatory row, not zero rows');
            assert.ok(byId('pgTaxonomyBody').innerHTML.includes('No terms match these filters'));
            assert.ok(byId('pgTaxonomyBody').innerHTML.includes('data-pg-table-action="clear-filters"'));
            assert.equal(byId('pgTaxonomyPagerSummary').textContent, '0 terms');
            """);
    }

    [Fact]
    public void EmptyGeographicScopeNamesItselfAndClearFiltersResetsIt()
    {
        Run("""
            state.region = 'oceania';
            state.continent = 'oceania';
            state.taxonomy = [makeTerm(0)];
            renderTaxonomy();

            assert.match(byId('pgTaxonomyBody').innerHTML, /Nothing filed under oceania/);
            assert.match(byId('pgTaxonomyBody').innerHTML, /Clear the geographic filter/);

            clearTaxonomyFilters();
            assert.equal(state.region, 'global');
            assert.equal(state.continent, 'global');
            assert.equal(state.country, '');
            assert.match(byId('pgTaxonomyBody').innerHTML, /data-pg-taxon="term-0"/);
            """);
    }

    // ------------------------------------------------------------------ style construction

    /// <summary>
    /// A target is only required for "Use as target term". The other three
    /// decisions are complete without one and must still be saved.
    /// </summary>
    [Fact]
    public void DecisionFormRequiresATargetOnlyForTheMapAction()
    {
        RunDecision("""
            const posts = () => calls.filter(call => call.options.method === 'POST');
            byId('pgDecisionValue').value = 'Sunday Worship';
            byId('pgDecisionEnabled').checked = true;
            byId('pgDecisionAction').value = '2'; // Ignore
            await byId('pgDecisionForm').handlers.submit({preventDefault(){}});
            assert.equal(posts().length, 1, 'Ignore is complete without a target');
            const ignored = JSON.parse(posts()[0].options.body);
            assert.equal(ignored.sourceValue, 'Sunday Worship');
            assert.equal(ignored.targetTaxonId, null);
            assert.equal(ignored.action, 2);
            assert.equal(ignored.origin, 'mapping');
            assert.equal(ignored.priority, 100, 'a new decision defaults to priority 100');
            assert.equal(ignored.enabled, true);

            byId('pgDecisionAction').value = '0'; // Use as target term
            byId('pgDecisionTarget').value = '';
            await byId('pgDecisionForm').handlers.submit({preventDefault(){}});
            assert.equal(posts().length, 1, 'Map without a target is rejected');
            assert.match(status, /Choose a target term/);

            byId('pgDecisionTarget').value = 'hip-hop';
            await byId('pgDecisionForm').handlers.submit({preventDefault(){}});
            assert.equal(posts().length, 2);
            assert.ok(posts()[1].url.endsWith('/decisions'));
            const mapped = JSON.parse(posts()[1].options.body);
            assert.equal(mapped.sourceValue, 'Sunday Worship');
            assert.equal(mapped.targetTaxonId, 'hip-hop');
            assert.equal(mapped.action, 0);
            """);
    }

    /// <summary>
    /// The table shows all four decision words, keeps a migrated user rule's
    /// priority of 1000 and does not pretend a non-map decision has a target.
    /// </summary>
    [Fact]
    public void DecisionTableReportsActionsPrioritiesAndEscapesValues()
    {
        RunDecision("""
            state.decisions = [
                {id:1, sourceValue:'Raw & value', inputField:'Style', targetTaxonId:'hip-hop',
                 action:0, origin:'mapping', priority:100, enabled:true},
                {id:2, sourceValue:'Migrated <rule>', inputField:null, targetTaxonId:null,
                 action:2, origin:'rule', priority:1000, enabled:false}
            ];
            renderDecisions();
            const html = byId('pgDecisionsBody').innerHTML;
            assert.ok(html.includes('Raw &amp; value'));
            assert.ok(html.includes('Migrated &lt;rule&gt;'));
            assert.ok(html.includes('Use as target term'));
            assert.ok(html.includes('Ignore'));
            assert.ok(html.includes('Hip-Hop'));
            assert.ok(html.includes('Not used'));
            assert.ok(html.includes('1000'), 'a migrated User Rule keeps its higher priority');
            assert.ok(html.includes('Override'), 'a migrated User Rule stays an override');
            assert.ok(html.includes('data-pg-edit-decision="2"'));
            assert.ok(html.includes('data-pg-delete-decision="2"'));
            """);
    }

    /// <summary>
    /// Editing a migrated rule loads its stored priority rather than resetting it
    /// to the new-decision default, and relaxes the target requirement with it.
    /// </summary>
    [Fact]
    public void EditingAMigratedRuleKeepsItsPriorityAndOptionalTarget()
    {
        RunDecision("""
            fillDecisionForm({id:9, sourceValue:'Old rule', inputField:null, targetTaxonId:null,
                              action:2, origin:'rule', priority:1000, enabled:true});
            assert.equal(byId('pgDecisionPriority').value, 1000);
            assert.equal(byId('pgDecisionOrigin').value, 'rule');
            assert.equal(byId('pgDecisionTarget').required, false);
            assert.equal(byId('pgDecisionAction').value, '2');
            resetDecisionForm();
            assert.equal(byId('pgDecisionPriority').value, 100);
            assert.equal(byId('pgDecisionOrigin').value, 'mapping');
            assert.equal(byId('pgDecisionTarget').required, true);
            """);
    }
}
