using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Regressions for the Watchlist tab frontend audit wave. Each test either runs the real
/// library-watchlists.js (or the real auto-playlists.js menu block) under Node with a fake DOM,
/// or pins the wiring that makes the tested helper reachable from the shipped handlers.
/// </summary>
public sealed class WatchlistFrontendAuditRegressionTest
{
    // H1: .watchlist-action-dropdown sets display:flex, which beats the UA [hidden] rule, so a
    // "hidden" dropdown stayed visible while aria-expanded said it was closed.
    [Fact]
    public async Task H1_HiddenActionDropdownActuallyHidesAndAriaExpandedTracksIt()
    {
        var css = ReadSource("DeezSpoTag.Web", "wwwroot", "css", "library.css");
        var ruleStart = css.IndexOf(".watchlist-action-dropdown[hidden]", StringComparison.Ordinal);
        Assert.True(ruleStart >= 0, "The dropdown needs an explicit [hidden] rule; display:flex otherwise overrides it.");
        var rule = css[ruleStart..Math.Min(css.Length, ruleStart + 160)];
        Assert.Contains("display: none;", rule, StringComparison.Ordinal);

        // Computed style, not just the rule text: hidden really hides, and opening really shows.
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync();
        await page.SetContentAsync("""
            <div class="watchlist-action-dropdown" id="auditMenu" hidden>
              <button type="button">Action</button>
            </div>
            """);
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = css });
        var displays = await page.EvaluateAsync<string[]>("""
            () => {
                const menu = document.getElementById('auditMenu');
                const closed = getComputedStyle(menu).display;
                menu.hidden = false;
                const opened = getComputedStyle(menu).display;
                return [closed, opened];
            }
            """);
        Assert.Equal("none", displays[0]);
        Assert.Equal("flex", displays[1]);

        var script = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "auto-playlists.js");
        var start = script.IndexOf("const syncMenuStacking = ()", StringComparison.Ordinal);
        var end = script.IndexOf("/// <summary>\n    /// Builds one titled block", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "The playlist menu block must stay liftable for this harness.");
        var menuBlock = script[start..end];

        await RunNodeAsync("""
            const assert = require('node:assert/strict');
            const document = { querySelectorAll: () => [] };
            """ + menuBlock + """
            const makeToggle = () => ({
                attrs: {},
                setAttribute(name, value) { this.attrs[name] = value; }
            });
            const toggleA = makeToggle();
            const toggleB = makeToggle();
            const dropdownA = { hidden: true, parentElement: { querySelector: () => toggleA } };
            const dropdownB = { hidden: true, parentElement: { querySelector: () => toggleB } };

            setMenuOpen({}, dropdownA, toggleA, true);
            assert.equal(dropdownA.hidden, false);
            assert.equal(toggleA.attrs['aria-expanded'], 'true');

            setMenuOpen({}, dropdownB, toggleB, true);
            assert.equal(dropdownA.hidden, true, 'opening one menu closes the other');
            assert.equal(toggleA.attrs['aria-expanded'], 'false', 'the closed menu must not keep claiming it is expanded');
            assert.equal(dropdownB.hidden, false);
            assert.equal(toggleB.attrs['aria-expanded'], 'true');

            setMenuOpen({}, dropdownB, toggleB, false);
            assert.equal(dropdownB.hidden, true);
            assert.equal(toggleB.attrs['aria-expanded'], 'false');
            """);
    }

    // H2: a stored folder/engine that is no longer in the option list made select.value silently
    // fall back to '' and the next save cleared the configured value.
    [Fact]
    public async Task H2_StoredFolderAndEngineValuesStayRepresentedWhenMissingFromOptions()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            document.createElement = tag => ({
                tagName: String(tag).toUpperCase(), value: '', textContent: '', dataset: {}
            });
            class FakeSelect {
                constructor(options) {
                    this._options = options.map(([value, label]) => ({ value: String(value), textContent: label || value, dataset: {} }));
                    this._value = this._options[0]?.value || '';
                }
                get options() { return this._options; }
                get value() { return this._value; }
                set value(next) {
                    const match = this._options.find(option => option.value === String(next));
                    this._value = match ? match.value : '';
                    if (!match) { this._rejectedValue = String(next); }
                }
                appendChild(option) {
                    this._options.push(option);
                    if (this._options.length === 1) { this._value = option.value; }
                }
            }

            const folders = new FakeSelect([['', 'No folder'], ['1', 'One']]);
            assert.equal(ensureSelectValueRepresented(folders, '1', 'Folder'), false);
            assert.equal(folders.options.length, 2, 'an existing option must not be duplicated');

            assert.equal(ensureSelectValueRepresented(folders, '7', 'Folder'), true);
            assert.equal(folders.value, '7', 'the stored value must stay selected');
            const added = folders.options.find(option => option.value === '7');
            assert.ok(added, 'the stored folder must be represented');
            assert.equal(added.dataset.unavailableStoredValue, 'true');
            assert.ok(added.textContent.includes('Folder'), added.textContent);

            assert.equal(ensureSelectValueRepresented(folders, '7', 'Folder'), false);
            assert.equal(folders.options.filter(option => option.value === '7').length, 1);

            assert.equal(ensureSelectValueRepresented(folders, '', 'Folder'), false);
            assert.equal(folders.options.length, 3, 'an empty value is already represented by the empty option');

            const engines = new FakeSelect([['qobuz', 'Qobuz']]);
            assert.equal(ensureSelectValueRepresented(engines, 'Qobuz', 'Download engine'), false);
            assert.equal(engines.value, 'qobuz', 'engine matching is case-insensitive');
            assert.equal(engines.options.length, 1);
            """);

        var script = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js");
        var artistBody = Slice(script, "async function openArtistSettingsPanel", "async function openSharedPlaylistArtworkPickerViaShared");
        Assert.Contains("ensureSelectValueRepresented(folderSelect", artistBody, StringComparison.Ordinal);
        Assert.Contains("ensureSelectValueRepresented(atmosFolderSelect", artistBody, StringComparison.Ordinal);
        Assert.Contains("ensureSelectValueRepresented(engineSelect", artistBody, StringComparison.Ordinal);

        var playlistBody = Slice(script, "async function openPlaylistSettingsPanel", "async function refreshPlaylistSettingsViewsAfterSave");
        Assert.Contains("ensureSelectValueRepresented(folderSel", playlistBody, StringComparison.Ordinal);
        Assert.Contains("ensureSelectValueRepresented(atmosFolderSel", playlistBody, StringComparison.Ordinal);
        Assert.Contains("ensureSelectValueRepresented(engineSel", playlistBody, StringComparison.Ordinal);
    }

    // H3: the preferences list request failed, the panel opened with defaults and Save wrote those
    // defaults over the persisted preferences. The single-preference endpoint is the fallback, and
    // when both fail the panel must refuse to open instead of offering destructive defaults.
    [Fact]
    public async Task H3_FailedPreferenceListUsesSinglePreferenceFallbackOrRefusesDefaults()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            let calls = [];
            globalThis.fetchJsonOptional = (url, options) => globalThis.fetchJson(url, options);
            globalThis.fetchJson = async url => {
                calls.push(url);
                return {
                    source: 'spotify', sourceId: 'p1', destinationFolderId: 7,
                    atmosDestinationFolderId: null, syncTargets: ['plex'], service: 'plex',
                    preferredEngine: 'qobuz', downloadVariantMode: 'standard', syncMode: 'mirror'
                };
            };
            const single = await resolvePlaylistPreferencesForSettings(
                Promise.resolve().then(() => { throw new Error('list down'); }),
                'spotify', 'p1');
            assert.equal(single['spotify:p1'].folderId, '7');
            assert.ok(calls[0].includes('/api/library/playlists/preferences/spotify/p1'), calls[0]);

            calls = [];
            const good = await resolvePlaylistPreferencesForSettings({'spotify:p1': {folderId: '5'}}, 'spotify', 'p1');
            assert.equal(good['spotify:p1'].folderId, '5');
            assert.equal(calls.length, 0, 'a usable list response must not trigger a second request');

            globalThis.fetchJson = async () => { throw new Error('single down'); };
            await assert.rejects(
                resolvePlaylistPreferencesForSettings(
                    Promise.resolve().then(() => { throw new Error('list down'); }),
                    'spotify', 'p1'),
                error => /list down/.test(error.message) && /single down/.test(error.message));
            """);

        var script = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js");
        var resolverBody = Slice(script, "async function resolvePlaylistPreferencesForSettings", "async function hydratePlaylistPreferences");
        Assert.DoesNotContain("const prefKey", resolverBody, StringComparison.Ordinal);
    }

    // H3: the Save handler must pass the map the panel actually resolved. An undeclared
    // binding here only fails when the button is clicked, which a source-text slice cannot catch.
    [Fact]
    public async Task H3_SaveHandlerPassesResolvedServerPreferences()
    {
        var script = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js");
        var panelBody = Slice(script, "async function openPlaylistSettingsPanel", "async function refreshPlaylistSettingsViewsAfterSave");
        var start = panelBody.IndexOf("onClick: () => savePlaylistSettingsFromPanel({", StringComparison.Ordinal);
        Assert.True(start >= 0, "The playlist Save handler must stay findable.");
        var end = panelBody.IndexOf("\n            },", start, StringComparison.Ordinal);
        Assert.True(end > start, "The playlist Save handler must end before the next button.");
        var arrow = panelBody[(start + "onClick: ".Length)..end];

        var harness = """
            const assert = require('node:assert/strict');
            let captured = null;
            const savePlaylistSettingsFromPanel = options => { captured = options; return true; };
            const panel = { marker: 'panel' };
            const source = 'spotify';
            const sourceId = 'p1';
            const serverPrefs = { 'spotify:p1': { folderId: '5' } };
            const prefKey = 'spotify:p1';
            const rulesList = { marker: 'rules' };
            const blockRulesList = { marker: 'blocks' };
            const handler = __HANDLER__;
            assert.equal(handler(), true);
            assert.equal(captured.playlistPrefs, serverPrefs, 'Save must pass the resolved server map');
            assert.equal(captured.prefKey, prefKey);
            assert.equal(captured.rulesList, rulesList);
            assert.equal(captured.blockRulesList, blockRulesList);
            """.Replace("__HANDLER__", arrow);
        await RunNodeAsync(harness);
    }

    // M1: localStorage is a cache, not the source of truth. A stale local value must not be shown
    // (and then saved back) over the server's preference.
    [Fact]
    public async Task M1_ServerPlaylistPreferencesWinOverStaleLocalStorage()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const merged = mergePlaylistPreferenceSources(
                { folderId: '5', preferredEngine: '' },
                { folderId: '9', preferredEngine: 'qobuz' });
            assert.equal(merged.folderId, '5', 'server folder must win');
            assert.equal(merged.preferredEngine, '', 'an explicit server "follow global" must win too');
            assert.equal(merged.syncMode, undefined);

            const fallback = mergePlaylistPreferenceSources(undefined, { folderId: '9' });
            assert.equal(fallback.folderId, '9', 'local cache is still a fallback when the server has no row');
            """);

        var script = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js");
        Assert.Contains(
            "mergePlaylistPreferenceSources(serverPrefs[prefKey], localPlaylistPrefs[prefKey])",
            script,
            StringComparison.Ordinal);
    }

    // M2: the blocklist request was caught into an empty array, so a failure rendered as
    // "No blocked items configured yet." and looked like a healthy empty state.
    [Fact]
    public async Task M2_BlockedTabFetchFailureRendersAnErrorNotEmptyState()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const blockedContainer = { dataset: {}, innerHTML: '', querySelectorAll: () => [] };
            const pane = { classList: { contains: () => true } };
            document.getElementById = id => id === 'blockedWatchlistContainer' ? blockedContainer
                : id === 'watchlist-content' || id === 'watchlist-blocked-content' ? pane : null;

            globalThis.escapeHtml = text => String(text ?? '');
            globalThis.fetchJson = async url => {
                if (url === '/api/library/blocklist') throw new Error('service down');
                throw new Error('Unexpected request ' + url);
            };
            await loadPlaylistBlockedRules();
            assert.equal(blockedContainer.dataset.loadState, 'error');
            assert.ok(blockedContainer.innerHTML.includes('Failed to load blocked items'), blockedContainer.innerHTML);
            assert.ok(!blockedContainer.innerHTML.includes('No blocked items configured'), blockedContainer.innerHTML);

            // A failing ignore-details read is also an explicit failure, never an empty list.
            globalThis.fetchJson = async url => {
                if (url === '/api/library/playlists/blocked-track-details') throw new Error('details down');
                return [];
            };
            await loadPlaylistBlockedRules();
            assert.equal(blockedContainer.dataset.loadState, 'error');
            assert.ok(blockedContainer.innerHTML.includes('details down'), blockedContainer.innerHTML);
            """);
    }

    // M3: the rejected catalog promise was cached forever, so every later settings panel failed
    // even after the endpoint recovered.
    [Fact]
    public async Task M3_RejectedDownloadSourceCatalogIsNotCachedForever()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            let calls = 0;
            globalThis.fetchJson = async url => {
                if (url !== '/api/download-sources') throw new Error('Unexpected request ' + url);
                calls++;
                if (calls === 1) throw new Error('catalog down');
                return { watchlist: [{ value: 'qobuz', label: 'Qobuz' }], defaultDownloadEngineOrder: [] };
            };
            await assert.rejects(getWatchlistDownloadSourceCatalog(), /catalog down/);
            const catalog = await getWatchlistDownloadSourceCatalog();
            assert.equal(calls, 2, 'the rejection must not stay cached');
            assert.deepEqual(catalog.options.map(option => option.value), ['qobuz']);

            watchlistDownloadSourceCatalogPromise = null;
            calls = 0;
            globalThis.fetchJson = async () => {
                calls++;
                return calls === 1
                    ? { watchlist: [], defaultDownloadEngineOrder: [] }
                    : { watchlist: [{ value: 'deezer', label: 'Deezer' }], defaultDownloadEngineOrder: [] };
            };
            await assert.rejects(getWatchlistDownloadSourceCatalog(), /unavailable/);
            const recovered = await getWatchlistDownloadSourceCatalog();
            assert.equal(calls, 2, 'an empty catalog rejection must not stay cached either');
            assert.deepEqual(recovered.options.map(option => option.value), ['deezer']);
            """);
    }

    // M5: saving settings left the cards, source filter and badges showing the pre-save state.
    [Fact]
    public async Task M5_SettingsSaveRefreshesCardsFilterAndBadges()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            let playlistRefreshes = 0;
            let blockedRefreshes = 0;
            loadPlaylistWatchlist = async () => { playlistRefreshes++; };
            loadPlaylistBlockedRules = async () => { blockedRefreshes++; };
            let blockedVisible = false;
            document.getElementById = id => id === 'watchlist-blocked-content'
                ? { classList: { contains: () => blockedVisible } }
                : null;

            await refreshPlaylistSettingsViewsAfterSave();
            assert.equal(playlistRefreshes, 1, 'the playlist cards/filter/badges must be rebuilt after save');
            assert.equal(blockedRefreshes, 0);

            blockedVisible = true;
            await refreshPlaylistSettingsViewsAfterSave();
            assert.equal(playlistRefreshes, 2);
            assert.equal(blockedRefreshes, 1);

            // A failed refresh is reported separately and never rejects the save completion.
            loadPlaylistWatchlist = async () => { throw new Error('reload down'); };
            const originalWarn = console.warn;
            console.warn = () => {};
            await refreshPlaylistSettingsViewsAfterSave();
            console.warn = originalWarn;
            assert.equal(blockedRefreshes, 2, 'a playlist refresh failure must not skip the blocked refresh');
            """);
    }

    // M9: Sync now / Refresh artwork could be clicked repeatedly while their request was running.
    [Fact]
    public async Task M9_InFlightButtonsAreDisabledUntilTheRequestSettles()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const button = { disabled: false };
            let release;
            const pending = new Promise(resolve => { release = resolve; });
            let runs = 0;
            const first = runButtonAction(button, async () => { runs++; await pending; return 'done'; });
            assert.equal(button.disabled, true);
            const second = runButtonAction(button, async () => { runs++; });
            assert.equal(runs, 1, 'a second click while in flight must be ignored');
            release();
            assert.equal(await first, 'done');
            assert.equal(button.disabled, false);
            await second;
            assert.equal(runs, 1);

            const failing = { disabled: false };
            await assert.rejects(runButtonAction(failing, async () => { throw new Error('boom'); }), /boom/);
            assert.equal(failing.disabled, false, 'a failed request must re-enable the button');
            """);

        var script = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js");
        var syncHandler = Slice(script, "[data-playlist-action=\"sync\"]", "[data-playlist-action=\"refresh-artwork\"]");
        Assert.Contains("runButtonAction(button", syncHandler, StringComparison.Ordinal);
        var artworkHandler = Slice(script, "[data-playlist-action=\"refresh-artwork\"]", "[data-playlist-action=\"choose-artwork\"]");
        Assert.Contains("runButtonAction(button", artworkHandler, StringComparison.Ordinal);

        // Reset Runtime owns a custom in-flight sequence: the button must stay disabled through
        // the post-success refresh, not be re-enabled by a finally before it starts.
        var resetStart = script.IndexOf("resetRuntimeButton.onclick = async (event) => {", StringComparison.Ordinal);
        Assert.True(resetStart >= 0, "The Reset Runtime handler must stay findable.");
        var resetEnd = script.IndexOf("\n        }", resetStart, StringComparison.Ordinal);
        Assert.True(resetEnd > resetStart, "The Reset Runtime handler must be closed by its enclosing if.");
        var resetArrow = script[(resetStart + "resetRuntimeButton.onclick = ".Length)..resetEnd]
            .TrimEnd()
            .TrimEnd(';');

        var resetHarness = """
            const assert = require('node:assert/strict');
            (async () => {
                let disabledDuringRefresh = null;
                const resetRuntimeButton = { disabled: false };
                const confirmWithAppUi = async () => true;
                const fetchJson = async () => ({ playlistsReset: 2 });
                const showToast = () => {};
                const refreshAfterSuccessfulAction = async () => {
                    disabledDuringRefresh = resetRuntimeButton.disabled;
                };
                const handler = __HANDLER__;
                await handler({ preventDefault() {}, stopPropagation() {} });
                assert.equal(disabledDuringRefresh, true, 'the button must stay disabled through the refresh');
                assert.equal(resetRuntimeButton.disabled, false, 'the button re-enables after the whole sequence');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """.Replace("__HANDLER__", resetArrow);
        await RunNodeAsync(resetHarness);
    }

    // M10: validation happened after showModal resolved, so the modal was already gone and the
    // user's input was lost. Save must validate while the panel is still open.
    [Fact]
    public async Task M10_SettingsValidationRunsBeforeTheModalCloses()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const boxes = new Map();
            document.createElement = tag => ({ tagName: String(tag).toUpperCase(), value: '', textContent: '', dataset: {}, checked: false });
            const panel = {
                querySelector(selector) {
                    const id = String(selector).replace(/^#/, '');
                    if (!boxes.has(id)) boxes.set(id, { checked: false });
                    return boxes.get(id);
                }
            };
            let selection = collectArtistWatchSelection(panel);
            assert.deepEqual(selection.watchedArtistAlbumGroup, []);
            assert.equal(selection.watchArtistTopSongsEnabled, false);
            assert.match(validateArtistWatchSelection(selection), /at least one artist watch option/i);

            boxes.set('artist-watch-top-songs', { checked: true });
            assert.equal(validateArtistWatchSelection(collectArtistWatchSelection(panel)), null);

            boxes.set('artist-watch-top-songs', { checked: false });
            boxes.set('artist-watch-discography', { checked: true });
            selection = collectArtistWatchSelection(panel);
            assert.equal(selection.downloadDiscographyEnabled, true);
            assert.deepEqual(selection.watchedArtistAlbumGroup, ['album', 'single', 'compilation', 'appears_on']);
            assert.equal(validateArtistWatchSelection(selection), null);

            const ruleRow = value => ({
                querySelector(selector) {
                    if (selector === '.rr-field') return { value: 'artist' };
                    if (selector === '.rr-value-choice') return { value };
                    if (selector === '.rr-folder') return { value: '3' };
                    return null;
                }
            });
            const routing = { querySelectorAll: () => [ruleRow('')] };
            const blocks = { querySelectorAll: () => [] };
            assert.match(validatePlaylistSettingsPanel(routing, blocks), /value/i);
            routing.querySelectorAll = () => [ruleRow('Artist')];
            assert.equal(validatePlaylistSettingsPanel(routing, blocks), null);
            routing.querySelectorAll = () => [{ querySelector(selector) {
                if (selector === '.rr-field') return { value: 'artist' };
                if (selector === '.rr-value-choice') return { value: 'Artist' };
                if (selector === '.rr-folder') return { value: '' };
                return null;
            } }];
            assert.match(validatePlaylistSettingsPanel(routing, blocks), /folder/i);
            """);

        var script = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js");
        var artistBody = Slice(script, "async function openArtistSettingsPanel", "async function openSharedPlaylistArtworkPickerViaShared");
        Assert.Contains("onClick:", artistBody, StringComparison.Ordinal);
        Assert.Contains("validateArtistWatchSelection", artistBody, StringComparison.Ordinal);
        var saveBody = Slice(script, "async function savePlaylistSettingsFromPanel", "function collectPlaylistSettingsValues");
        Assert.Contains("validatePlaylistSettingsPanel", saveBody, StringComparison.Ordinal);
        Assert.True(
            saveBody.IndexOf("validatePlaylistSettingsPanel", StringComparison.Ordinal)
            < saveBody.IndexOf("fetchJson", StringComparison.Ordinal),
            "Validation must run before the save request.");

        // The artist Save handler must validate rule rows too, and it must run while the modal
        // is open: evaluate the real arrow instead of only matching its source text.
        Assert.DoesNotContain(
            "throw new Error('Select at least one artist watch option.')",
            artistBody,
            StringComparison.Ordinal);
        var handlerStart = artistBody.IndexOf("onClick: () => {", StringComparison.Ordinal);
        Assert.True(handlerStart >= 0, "The artist Save handler must stay findable.");
        var handlerEnd = artistBody.IndexOf("\n            },\n            { label: 'Cancel'", handlerStart, StringComparison.Ordinal);
        Assert.True(handlerEnd > handlerStart, "The artist Save handler must end before Cancel.");
        var handlerArrow = artistBody[(handlerStart + "onClick: ".Length)..handlerEnd];

        var artistHandlerHarness = """
            const assert = require('node:assert/strict');
            const messages = [];
            const showToast = (message, isError) => messages.push({ message, isError });
            const panel = {};
            const rulesList = {};
            const blockRulesList = {};
            let selection = { watchedArtistAlbumGroup: [], watchArtistTopSongsEnabled: false };
            let rulesError = null;
            const collectArtistWatchSelection = () => selection;
            const validateArtistWatchSelection = value =>
                value.watchedArtistAlbumGroup.length === 0 && !value.watchArtistTopSongsEnabled
                    ? 'Select at least one artist watch option.'
                    : null;
            const validatePlaylistSettingsPanel = (rules, blocks) => {
                assert.equal(rules, rulesList);
                assert.equal(blocks, blockRulesList);
                return rulesError;
            };
            const handler = __HANDLER__;
            assert.equal(handler(), false, 'invalid artist options must keep the modal open');
            assert.match(messages.at(-1).message, /artist watch option/);
            selection = { watchedArtistAlbumGroup: ['album'], watchArtistTopSongsEnabled: false };
            rulesError = 'Every rule needs a value before saving.';
            assert.equal(handler(), false, 'incomplete routing/block rows must also keep the modal open');
            assert.match(messages.at(-1).message, /rule needs a value/);
            rulesError = null;
            assert.equal(handler(), true);
            """.Replace("__HANDLER__", handlerArrow);
        await RunNodeAsync(artistHandlerHarness);
    }

    // M11: re-rendering a target's options reset the selected existing playlist, and toggle
    // handlers dropped their fetch rejection as an unhandled promise.
    [Fact]
    public async Task M11_MergeTargetSelectionSurvivesTogglesAndFailuresAreReported()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            class MergeSelect {
                constructor() { this._options = []; this._value = ''; this.hidden = false; this.disabled = false; }
                get options() { return this._options; }
                get value() { return this._value; }
                set value(next) {
                    this._value = this._options.some(option => String(option.value) === String(next)) ? String(next) : '';
                }
                set innerHTML(_) { this._options = []; this._value = ''; }
                appendChild(option) { this._options.push(option); }
            }
            const loader = async (target, select) => {
                select.innerHTML = '';
                [['', 'Select'], ['41', 'A'], ['42', 'B']].forEach(([value, label]) => select.appendChild({ value, textContent: label }));
            };
            const select = new MergeSelect();
            select._options = [{ value: '42' }];
            select._value = '42';
            await refreshMergeTargetSelect('plex', true, select, loader);
            assert.equal(select.value, '42', 'toggling another target must not clear this selection');

            select._value = '99';
            select._options = [{ value: '99' }];
            await refreshMergeTargetSelect('plex', true, select, loader);
            assert.equal(select.value, '', 'a selection the server no longer offers falls back to the default option');

            const mk = () => new MergeSelect();
            const controls = {
                useExistingCheck: { checked: true },
                plexCheck: { checked: true },
                jellyfinCheck: { checked: true },
                navidromeCheck: { checked: true },
                plexExistingSelect: mk(),
                jellyfinExistingSelect: mk(),
                navidromeExistingSelect: mk()
            };
            const partiallyFailingLoader = async (target, targetSelect) => {
                if (target === 'plex') throw new Error('plex down');
                targetSelect.appendChild({ value: target + '-1', textContent: target });
            };
            await assert.rejects(refreshExistingTargetPlaylistControls(controls, partiallyFailingLoader), /plex down/);
            assert.equal(controls.jellyfinExistingSelect.options.length, 1,
                'one target failing must not stop the other target selects from refreshing');

            const checkbox = { listeners: {}, addEventListener(type, handler) { this.listeners[type] = handler; } };
            const messages = [];
            globalThis.showToast = (message, isError) => messages.push({ message, isError });
            let toggleRefreshes = 0;
            bindMergeTargetToggle(checkbox, async () => { toggleRefreshes++; throw new Error('toggle down'); });
            checkbox.listeners.change();
            await new Promise(resolve => setImmediate(resolve));
            await new Promise(resolve => setImmediate(resolve));
            assert.equal(toggleRefreshes, 1);
            assert.equal(messages.length, 1, 'the rejection must be reported, not left unhandled');
            assert.equal(messages[0].isError, true);
            assert.match(messages[0].message, /toggle down/);
            """);

        // The useExisting retry used to be a bare awaited call inside the catch, so a second
        // failure escaped as an unhandled rejection. Run the real listener to prove it does not.
        var script = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js");
        var mergeBody = Slice(script, "async function openPlaylistMergePanel", "async function ensurePlaylistSettingsFoldersLoaded");
        var listenerStart = mergeBody.IndexOf("useExistingCheck.addEventListener('change', async () => {", StringComparison.Ordinal);
        Assert.True(listenerStart >= 0, "The useExisting listener must stay findable.");
        var listenerEnd = mergeBody.IndexOf("\n\n    bindMergeTargetToggle(plexCheck", listenerStart, StringComparison.Ordinal);
        Assert.True(listenerEnd > listenerStart, "The useExisting listener must end before the target toggles.");
        var listener = mergeBody[listenerStart..listenerEnd];

        var retryHarness = """
            const assert = require('node:assert/strict');
            (async () => {
                const messages = [];
                const showToast = (message, isError) => messages.push({ message, isError });
                const useExistingCheck = {
                    checked: true,
                    addEventListener(type, handler) { this.handler = handler; }
                };
                const mergeControls = {};
                const loadTargetPlaylistOptions = () => {};
                let calls = 0;
                const refreshExistingTargetPlaylistControls = async () => {
                    calls++;
                    throw new Error('target down ' + calls);
                };
                __LISTENER__
                await useExistingCheck.handler();
                assert.equal(calls, 2, 'the retry must actually run');
                assert.equal(messages.length, 2, 'both failures must be reported, not left unhandled');
                assert.equal(useExistingCheck.checked, false);
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """.Replace("__LISTENER__", listener);
        await RunNodeAsync(retryHarness);
    }

    // M12: the artwork upload was only validated inside the merge-into-existing branch.
    [Fact]
    public async Task M12_ArtworkUploadIsValidatedWithoutMergingIntoExisting()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const messages = [];
            globalThis.showToast = (message, isError) => messages.push({ message, isError });
            const controls = {
                useExistingCheck: { checked: false },
                plexCheck: { checked: true, disabled: false },
                jellyfinCheck: { checked: false, disabled: false },
                navidromeCheck: { checked: false, disabled: false },
                plexExistingSelect: { value: '' },
                jellyfinExistingSelect: { value: '' },
                navidromeExistingSelect: { value: '' }
            };
            const selected = [{ source: 'spotify', sourceId: '1' }, { source: 'spotify', sourceId: '2' }];
            assert.equal(validateMergeSelection(selected, controls, { selectedMode: 'upload', uploadDataUrl: null }), false);
            assert.match(messages.at(-1).message, /artwork/i);
            assert.equal(validateMergeSelection(selected, controls, { selectedMode: 'upload', uploadDataUrl: 'data:image/png;base64,AA' }), true);
            assert.equal(validateMergeSelection(selected, controls, { selectedMode: 'source', uploadDataUrl: null }), true);
            """);

        // The Merge & Sync button must validate before the modal closes so a half-filled
        // target/artwork selection is not thrown away.
        var script = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js");
        var mergeBody = Slice(script, "async function openPlaylistMergePanel", "async function ensurePlaylistSettingsFoldersLoaded");
        var mergeStart = mergeBody.IndexOf("onClick: () => validateMergeSelection(", StringComparison.Ordinal);
        Assert.True(mergeStart >= 0, "Merge & Sync must validate while the modal is still open.");
        var mergeEnd = mergeBody.IndexOf("\n            },", mergeStart, StringComparison.Ordinal);
        Assert.True(mergeEnd > mergeStart, "The merge handler must end before the next button.");
        var mergeArrow = mergeBody[(mergeStart + "onClick: ".Length)..mergeEnd];

        var mergeHarness = """
            const assert = require('node:assert/strict');
            const sourceList = { marker: 'source' };
            const mergeControls = { marker: 'controls' };
            const artworkState = { marker: 'artwork' };
            const selected = [{ source: 'spotify', sourceId: '1' }];
            let captured = null;
            const collectSelectedMergePlaylists = list => {
                assert.equal(list, sourceList);
                return selected;
            };
            const validateMergeSelection = (playlists, controls, artwork) => {
                captured = { playlists, controls, artwork };
                return false;
            };
            const handler = __HANDLER__;
            assert.equal(handler(), false, 'a failed validation must keep the merge modal open');
            assert.equal(captured.playlists, selected);
            assert.equal(captured.controls, mergeControls);
            assert.equal(captured.artwork, artworkState);
            """.Replace("__HANDLER__", mergeArrow);
        await RunNodeAsync(mergeHarness);
    }

    // M13: both the runtime payload and its fallback list were caught into [], which rendered as
    // "No monitored playlists yet." even though nothing had been read successfully.
    [Fact]
    public async Task M13_PlaylistFetchFailureShowsAnErrorInsteadOfTheEmptyState()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const container = { dataset: {}, innerHTML: '', querySelectorAll: () => [] };
            document.getElementById = id => id === 'playlistWatchlistContainer' ? container : null;
            globalThis.libraryState = { folders: [{ id: 1 }] };
            globalThis.setInterval = () => 1;
            globalThis.clearInterval = () => {};

            globalThis.fetchJson = async url => {
                if (url === '/api/library/playlists/watch-runtime') throw new Error('runtime down');
                if (url === '/api/library/playlists') throw new Error('fallback down');
                if (url === '/api/library/playlists/manual-unavailable/summary') return { count: 0 };
                throw new Error('Unexpected request ' + url);
            };
            await loadPlaylistWatchlist();
            assert.equal(container.dataset.loadState, 'error', container.innerHTML);
            assert.ok(container.innerHTML.includes('Failed to load playlists'), container.innerHTML);
            assert.ok(!container.innerHTML.includes('No monitored playlists'), container.innerHTML);

            globalThis.fetchJson = async url => {
                if (url === '/api/library/playlists/watch-runtime') throw new Error('runtime down');
                if (url === '/api/library/playlists') return [];
                if (url === '/api/library/playlists/manual-unavailable/summary') return { count: 0 };
                throw new Error('Unexpected request ' + url);
            };
            await loadPlaylistWatchlist();
            assert.equal(container.dataset.loadState, 'ready', container.innerHTML);
            assert.ok(container.innerHTML.includes('No monitored playlists'), container.innerHTML);
            """);
    }

    // M14: a failed reload after a successful mutation was caught by the mutation's catch and
    // reported as "failed" even though the server had already applied the change.
    [Fact]
    public async Task M14_PostSuccessRefreshFailureIsNotReportedAsMutationFailure()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const warnings = [];
            const originalWarn = console.warn;
            console.warn = (...args) => warnings.push(args);
            let refreshed = 0;
            await refreshAfterSuccessfulAction(async () => { refreshed++; }, 'test refresh');
            assert.equal(refreshed, 1);
            await refreshAfterSuccessfulAction(async () => { throw new Error('refresh down'); }, 'test refresh');
            assert.equal(warnings.length, 1, 'a refresh failure is logged, not rethrown as an action failure');
            console.warn = originalWarn;
            """);

        var script = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js");
        var artworkHandler = Slice(script, "[data-playlist-action=\"refresh-artwork\"]", "[data-playlist-action=\"choose-artwork\"]");
        Assert.Contains("refreshAfterSuccessfulAction(() => loadPlaylistWatchlist()", artworkHandler, StringComparison.Ordinal);
        Assert.Contains("refreshAfterSuccessfulAction(() => loadPlaylistBlockedRules()", artworkHandler, StringComparison.Ordinal);
        Assert.True(
            artworkHandler.IndexOf("showToast('Playlist artwork refreshed.')", StringComparison.Ordinal)
            < artworkHandler.IndexOf("refreshAfterSuccessfulAction(() => loadPlaylistWatchlist()", StringComparison.Ordinal),
            "The success message must be shown before any refresh runs.");
        var runtimeAction = Slice(script, "const bindPlaylistRuntimeAction = ({", "bindPlaylistRuntimeAction({");
        Assert.Contains("refreshAfterSuccessfulAction(() => loadPlaylistWatchlist()", runtimeAction, StringComparison.Ordinal);
        var removeAction = Slice(script, "[data-playlist-action=\"remove\"]", "[data-playlist-action=\"sync\"]");
        Assert.Contains("refreshAfterSuccessfulAction(() => loadPlaylistBlockedRules()", removeAction, StringComparison.Ordinal);
    }

    // M6: connected-target chips are rendered into the cards, so a changed connected set must
    // re-render them instead of only updating the runtime numbers.
    [Fact]
    public async Task M6_ConnectedTargetChangeRerendersCards()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const grid = { outerHTML: '' };
            const container = { dataset: {}, innerHTML: '', querySelector: selector => selector === '.watchlist-summary-grid' ? grid : null };
            const activePane = { classList: { contains: () => true } };
            document.getElementById = id => id === 'playlistWatchlistContainer' ? container
                : id === 'watchlist-content' || id === 'watchlist-playlists-content' ? activePane : null;
            document.hidden = false;
            playlistWatchlistConnectedTargets = new Set(['jellyfin']);
            let reloads = 0;
            loadPlaylistWatchlist = async () => { reloads++; };
            let runtime = { connectedTargets: ['plex'], runtime: {}, claims: {}, targetSyncJobs: {}, scheduler: {} };
            globalThis.fetchJson = async url => {
                if (url === '/api/library/playlists/watch-runtime') return runtime;
                throw new Error('Unexpected request ' + url);
            };
            await refreshPlaylistWatchlistRuntimeCards();
            assert.equal(reloads, 1, 'a changed connected-target set must re-render the cards');
            runtime = { connectedTargets: ['plex'], runtime: {}, claims: {}, targetSyncJobs: {}, scheduler: {} };
            await refreshPlaylistWatchlistRuntimeCards();
            assert.equal(reloads, 1, 'an unchanged connected-target set must not reload');
            assert.ok(grid.outerHTML.includes('Target sync requests'), grid.outerHTML);
            """);
    }

    // M7: disabled cards render no priority badge, so they must not consume a number; a removal
    // must also rebuild the source pills and re-apply the active filter.
    [Fact]
    public async Task M7_RemovalRenumbersRenderedBadgesAndReappliesFilters()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const badge = () => ({ textContent: '', title: '' });
            const first = badge();
            const third = badge();
            refreshPlaylistWatchlistPriorityBadges({
                querySelectorAll: () => [
                    { querySelector: () => first },
                    { querySelector: () => null },
                    { querySelector: () => third }
                ]
            });
            assert.equal(first.textContent, '1');
            assert.equal(third.textContent, '2', 'a card without a badge must not consume a priority number');

            let renumbered = 0;
            let applied = 0;
            let filterItems = null;
            refreshPlaylistWatchlistPriorityBadges = () => { renumbered++; };
            refreshPlaylistWatchlistSourceFilter = items => { filterItems = items; };
            applyPlaylistWatchlistFilters = () => { applied++; };
            const remaining = refreshPlaylistWatchlistAfterRemoval({
                querySelectorAll: () => [
                    { dataset: { playlistSource: 'spotify', watchlistSource: 'spotify' } },
                    { dataset: { playlistSource: 'apple', watchlistSource: 'apple' } }
                ]
            });
            assert.equal(renumbered, 1);
            assert.equal(applied, 1);
            assert.deepEqual(filterItems.map(item => item.source), ['spotify', 'apple']);
            assert.equal(remaining.length, 2);
            """);
    }

    // M8: a filtered list must refuse drag reordering (hidden cards would move), while the
    // keyboard/touch move actions still reorder an unfiltered list.
    [Fact]
    public async Task M8_FilteredListRefusesReorderAndMoveActionReorders()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const messages = [];
            globalThis.showToast = (message, isError) => messages.push({ message, isError });
            const badge = () => ({ textContent: '', title: '' });
            const makeCard = (source, id) => ({
                dataset: { playlistSource: source, playlistId: id },
                draggable: true,
                style: {},
                querySelector: () => badge(),
                hasAttribute: () => false,
                getAttribute: () => '',
                closest() { return this; }
            });
            const cards = [makeCard('spotify', 'a'), makeCard('spotify', 'b'), makeCard('spotify', 'c')];
            const container = {
                dataset: {},
                querySelectorAll: () => cards,
                insertBefore(node, reference) {
                    const from = cards.indexOf(node);
                    cards.splice(from, 1);
                    cards.splice(cards.indexOf(reference), 0, node);
                }
            };
            let saved = 0;
            savePlaylistWatchlistPriorityOrder = async () => { saved++; };
            assert.equal(await movePlaylistWatchlistCard(container, { closest: () => cards[1] }, 'up'), true);
            assert.deepEqual(cards.map(card => card.dataset.playlistId), ['b', 'a', 'c']);
            assert.equal(saved, 1);
            container.dataset.reorderDisabled = 'true';
            assert.equal(await movePlaylistWatchlistCard(container, { closest: () => cards[1] }, 'down'), false);
            assert.deepEqual(cards.map(card => card.dataset.playlistId), ['b', 'a', 'c']);
            assert.equal(messages.at(-1).isError, true);

            const search = { value: 'x' };
            document.getElementById = id => id === 'playlistWatchlistContainer' ? container
                : id === 'playlistWatchlistSearchInput' ? search : null;
            document.querySelector = () => null;
            applyPlaylistWatchlistFilters();
            assert.equal(container.dataset.reorderDisabled, 'true', 'search must disable drag');
            assert.equal(cards.every(card => card.draggable === false), true);
            search.value = '';
            document.querySelector = selector => selector.includes('SourcePills')
                ? { dataset: { watchlistSourceFilter: 'spotify' } }
                : null;
            applyPlaylistWatchlistFilters();
            assert.equal(container.dataset.reorderDisabled, 'true', 'a source filter must disable drag');
            document.querySelector = () => null;
            applyPlaylistWatchlistFilters();
            assert.equal(container.dataset.reorderDisabled, 'false');
            assert.equal(cards.every(card => card.draggable === true), true);
            """);
    }

    // M15/L10: one artist load at a time with a queued refresh, recovery from an error without
    // a page reload, and lazy tab/stale wiring.
    [Fact]
    public async Task M15_ArtistWatchlistLoadsLazilyCoalescesAndRecovers()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const container = { dataset: {}, innerHTML: '', childElementCount: 1, textContent: '', querySelectorAll: () => [], querySelector: () => null };
            const activePane = { classList: { contains: () => true } };
            document.getElementById = id => id === 'watchlistContainer' ? container
                : id === 'watchlist-content' || id === 'watchlist-artists-content' ? activePane : null;
            globalThis.libraryState = { folders: [{ id: 1 }] };
            globalThis.setInterval = () => 1;
            globalThis.clearInterval = () => {};
            let release;
            const gate = new Promise(resolve => { release = resolve; });
            let itemCalls = 0;
            globalThis.fetchJson = async url => {
                if (url === '/api/library/watchlist') { itemCalls++; await gate; return []; }
                if (url.startsWith('/api/history/watchlist')) return { entries: [], total: 0 };
                throw new Error('Unexpected request ' + url);
            };
            const first = loadWatchlist();
            const second = loadWatchlist();
            assert.equal(first, second, 'concurrent artist loads must share one promise');
            release();
            await Promise.all([first, second]);
            await new Promise(resolve => setImmediate(resolve));
            assert.equal(itemCalls, 2, 'a refresh requested while loading queues exactly one follow-up');
            assert.equal(container.dataset.loadState, 'ready');

            globalThis.fetchJson = async url => {
                if (url === '/api/library/watchlist') throw new Error('down');
                if (url.startsWith('/api/history/watchlist')) return { entries: [], total: 0 };
                throw new Error('Unexpected request ' + url);
            };
            await loadWatchlist();
            assert.equal(container.dataset.loadState, 'error', container.innerHTML);
            globalThis.fetchJson = async url => {
                if (url === '/api/library/watchlist') return [];
                if (url.startsWith('/api/history/watchlist')) return { entries: [], total: 0 };
                throw new Error('Unexpected request ' + url);
            };
            await loadWatchlist();
            assert.equal(container.dataset.loadState, 'ready');
            assert.ok(container.innerHTML.includes('No monitored artists'), container.innerHTML);

            // pagehide aborts an in-flight artist load instead of surfacing an error.
            globalThis.fetchJson = (url, options) => new Promise((resolve, reject) => {
                if (url === '/api/library/watchlist') {
                    options.signal.addEventListener('abort', () => reject(new Error('aborted')), { once: true });
                    return;
                }
                if (url.startsWith('/api/history/watchlist')) {
                    resolve({ entries: [], total: 0 });
                    return;
                }
                reject(new Error('Unexpected request ' + url));
            });
            const pending = loadWatchlist();
            globalThis.__pagehideHandlers.forEach(handler => handler());
            await pending;
            assert.notEqual(container.dataset.loadState, 'error', 'an aborted load must not render an error');
            """);

        var script = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js");
        var hydration = Slice(script, "function bindPlaylistWatchlistTabHydration", "document.addEventListener('DOMContentLoaded'");
        Assert.Contains("watchlist-artists-tab", hydration, StringComparison.Ordinal);
        Assert.Contains("watchlist-artists-content", hydration, StringComparison.Ordinal);
        Assert.Contains("hidden.bs.tab", hydration, StringComparison.Ordinal);
        Assert.Contains("isArtistWatchlistPaneActiveForRefresh", script, StringComparison.Ordinal);
        var libraryScript = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library.js");
        Assert.Contains("targets.shouldLoadWatchlist && isMediaManagementArtistWatchlistActive()", libraryScript, StringComparison.Ordinal);
    }

    // M16: nested tablists, kebab/menu semantics, and a touch reachable kebab.
    [Fact]
    public async Task M16_WatchlistTabsMenusAndKebabsExposeSemantics()
    {
        var view = ReadSource("DeezSpoTag.Web", "Views", "MediaManagement", "Index.cshtml");
        Assert.Contains("id=\"mediaManagementTabs\" role=\"tablist\"", view, StringComparison.Ordinal);
        Assert.Contains("id=\"watchlistSubTabs\" role=\"tablist\"", view, StringComparison.Ordinal);
        Assert.Contains("aria-controls=\"watchlist-playlists-content\"", view, StringComparison.Ordinal);
        Assert.Contains("aria-controls=\"watchlist-artists-content\"", view, StringComparison.Ordinal);
        Assert.Contains("aria-controls=\"watchlist-blocked-content\"", view, StringComparison.Ordinal);

        var css = ReadSource("DeezSpoTag.Web", "wwwroot", "css", "library.css");
        var touchStart = css.IndexOf("@media (hover: none)", StringComparison.Ordinal);
        Assert.True(touchStart >= 0, "A touch device never fires hover, so the kebab needs a no-hover rule.");
        var touchBlock = css[touchStart..Math.Min(css.Length, touchStart + 400)];
        Assert.Contains(".watchlist-kebab-btn", touchBlock, StringComparison.Ordinal);
        Assert.Contains("pointer-events: auto;", touchBlock, StringComparison.Ordinal);

        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            globalThis.formatRelativeTime = () => '';
            const container = { dataset: {}, innerHTML: '', querySelector: () => null, querySelectorAll: () => [] };
            document.getElementById = id => id === 'watchlistContainer' ? container : null;
            globalThis.libraryState = { folders: [{ id: 1 }] };
            globalThis.fetchJson = async url => {
                if (url === '/api/library/watchlist') return [{ artistId: 5, artistName: 'A "Quote"', deezerId: 'd1' }];
                if (url.startsWith('/api/history/watchlist')) return { entries: [], total: 0 };
                throw new Error('Unexpected request ' + url);
            };
            await loadWatchlist();
            assert.ok(container.innerHTML.includes('aria-haspopup="menu"'), container.innerHTML);
            assert.ok(container.innerHTML.includes('aria-controls="artist-watchlist-menu-0"'), container.innerHTML);
            assert.ok(container.innerHTML.includes('aria-label="Actions for A &quot;Quote&quot;"'), container.innerHTML);
            assert.ok(container.innerHTML.includes('role="menu"'), container.innerHTML);
            assert.ok(container.innerHTML.includes('role="menuitem"'), container.innerHTML);
            """);
    }

    // M17: the Blocked tab is the global blocklist. It must render the three sections,
    // real artwork when available (initials fallback otherwise), no status wording
    // or type pills, and an unblock action for every entry.
    [Fact]
    public async Task M17_BlockedTabRendersTheGlobalBlocklistWithArtworkAndThreeSections()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            globalThis.escapeHtml = text => String(text ?? '')
                .replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;')
                .replaceAll('"','&quot;').replaceAll("'",'&#39;');

            const entries = normalizeBlocklistEntries([
                { id: 3, field: 'album', value: 'Album One', enabled: true },
                { id: 1, field: 'track', value: 'Song One', enabled: true, artworkUrl: 'https://img.example/song-one.jpg' },
                { id: 2, field: 'artist', value: 'Artist One', enabled: true },
                { id: 4, field: 'track', value: '  song   ONE ', enabled: true },
                { id: 5, field: 'genre', value: 'Rock', enabled: true },
                { id: 6, field: 'track', value: 'Disabled Song', enabled: false }
            ]);
            assert.deepEqual(entries.map(entry => entry.id).sort((a, b) => a - b), [1, 2, 3]);

            const html = renderBlockedWatchlist(entries);
            for (const field of ['track', 'artist', 'album']) {
                assert.ok(html.includes(`data-blocked-section="${field}"`), field);
            }
            assert.ok(!html.includes('Global block'), 'no global-block pill anywhere in the Blocked tab');
            assert.ok(!html.includes('Blocked track'), 'no status wording on blocked cards');
            assert.ok(html.includes('<img'), 'entries with artwork render a real image');
            assert.ok(html.includes('https://img.example/song-one.jpg'), html);
            assert.ok(!html.includes('blocked-card-id'), 'platform/internal id chips are not rendered on blocked cards');
            assert.ok(html.includes('data-blocked-unblock="1"'), html);
            assert.ok(html.includes('blocked-card-art'), html);
            assert.ok(html.includes('>SO<'), 'track artwork uses value initials');
            assert.ok(!html.includes('Disabled Song'), html);

            const filtered = renderBlockedWatchlist(entries, { filter: 'artist', query: '' });
            assert.ok(filtered.includes('Artist One'), filtered);
            assert.ok(!filtered.includes('Song One'), filtered);
            assert.ok(filtered.includes('No matches'), 'empty filtered sections explain the filter');

            const container = { dataset: {}, innerHTML: '', querySelectorAll: () => [] };
            const pane = { classList: { contains: () => true } };
            document.getElementById = id => id === 'blockedWatchlistContainer' ? container
                : id === 'watchlist-content' || id === 'watchlist-blocked-content' ? pane : null;
            const calls = [];
            globalThis.fetchJson = async url => {
                calls.push(url);
                if (url === '/api/library/playlists/blocked-track-details') return [];
                return [
                    { id: 11, field: 'artist', value: 'Blocked Artist', enabled: true },
                    { id: 12, field: 'track', value: 'Blocked Song', enabled: true }
                ];
            };
            await loadPlaylistBlockedRules();
            assert.deepEqual(calls.sort(), ['/api/library/blocklist', '/api/library/playlists/blocked-track-details'],
                'the tab reads the global blocklist and the saved ignore records');
            assert.equal(container.dataset.loadState, 'ready');
            assert.ok(container.innerHTML.includes('Blocked Artist'), container.innerHTML);
            assert.ok(container.innerHTML.includes('Blocked Song'), container.innerHTML);
            assert.ok(container.innerHTML.includes('data-blocked-unblock="12"'), container.innerHTML);

            // Saved ignores render even when the global blocklist is empty, and each
            // card keeps its playlist scope so Unblock targets the exact record.
            globalThis.fetchJson = async url => {
                if (url === '/api/library/playlists/blocked-track-details') {
                    return [{
                        source: 'deezer', sourceId: 'pl1', playlistName: 'Chill Mix',
                        trackSourceId: 'tr9', title: 'Ignored Song', artist: 'Ignored Artist', album: '',
                        artworkUrl: 'https://img.example/ignored.jpg', isrc: ''
                    }];
                }
                return [];
            };
            await loadPlaylistBlockedRules();
            assert.equal(container.dataset.loadState, 'ready');
            assert.ok(container.innerHTML.includes('Ignored Song'), container.innerHTML);
            assert.ok(container.innerHTML.includes('Chill Mix'), container.innerHTML);
            assert.ok(!container.innerHTML.includes('Playlist ignore'), container.innerHTML);
            assert.ok(!container.innerHTML.includes('Ignored ·'), container.innerHTML);
            assert.ok(container.innerHTML.includes('https://img.example/ignored.jpg'), container.innerHTML);
            assert.ok(!container.innerHTML.includes('blocked-card-id'), 'platform chip is not rendered on blocked cards');
            assert.ok(
                container.innerHTML.indexOf('data-blocked-ignore-unblock') > container.innerHTML.indexOf('Ignored Song'),
                'unblock sits after the title/content, at the card bottom');
            assert.ok(container.innerHTML.includes('data-blocked-source="deezer"'), container.innerHTML);
            assert.ok(container.innerHTML.includes('data-blocked-source-id="pl1"'), container.innerHTML);
            assert.ok(container.innerHTML.includes('data-blocked-track-source-id="tr9"'), container.innerHTML);
            const combined = buildBlockedDisplayEntries();
            assert.equal(combined.length, 1);
            assert.equal(combined[0].field, 'track');
            assert.equal(combined[0].value, 'Ignored Song');
            """);
    }

    // M18b: a saved ignore record unblocks through its playlist-scoped ignore endpoint,
    // so only the exact membership is removed and unrelated playlists keep theirs.
    [Fact]
    public async Task M18b_UnblockingAnIgnoreRecordDeletesThePlaylistScopedIgnore()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            globalThis.escapeHtml = text => String(text ?? '');
            const toasts = [];
            globalThis.showToast = (message, isError) => toasts.push({ message, isError: Boolean(isError) });
            blockedWatchlistEntries = [];
            blockedIgnoredEntries = [{
                kind: 'ignore', source: 'deezer', sourceId: 'pl1', playlistName: 'Chill Mix',
                trackSourceId: 'tr9', title: 'Ignored Song', artist: '', album: '', isrc: ''
            }];
            const container = { dataset: {}, innerHTML: '', querySelectorAll: () => [] };
            globalThis.document = { getElementById: id => id === 'blockedWatchlistContainer' ? container : null };

            let request = null;
            globalThis.fetchJson = async (url, options) => {
                request = { url, method: options?.method };
                return { removed: true };
            };
            const button = { disabled: false, dataset: {
                blockedSource: 'deezer', blockedSourceId: 'pl1', blockedTrackSourceId: 'tr9'
            } };
            await unblockIgnoredWatchlistEntry(button);
            assert.deepEqual(request, { url: '/api/library/playlists/deezer/pl1/ignore/tr9', method: 'DELETE' });
            assert.deepEqual(blockedIgnoredEntries, []);
            assert.equal(toasts.length, 1);
            assert.equal(toasts[0].isError, false);

            globalThis.fetchJson = async () => ({ removed: false });
            blockedIgnoredEntries = [{
                kind: 'ignore', source: 'deezer', sourceId: 'pl1', playlistName: 'Chill Mix',
                trackSourceId: 'tr9', title: 'Ignored Song', artist: '', album: '', isrc: ''
            }];
            const failingButton = { disabled: false, dataset: {
                blockedSource: 'deezer', blockedSourceId: 'pl1', blockedTrackSourceId: 'tr9'
            } };
            await unblockIgnoredWatchlistEntry(failingButton);
            assert.equal(blockedIgnoredEntries.length, 1);
            assert.equal(failingButton.disabled, false, 'a failed delete re-enables the button');
            assert.equal(toasts[1].isError, true);
            """);
    }

    // M18: unblocking removes the global entry through the blocklist API and re-renders.
    // A refused delete must keep the entry and re-enable its button.
    [Fact]
    public async Task M18_UnblockingDeletesTheGlobalEntryAndRendersTheRemoval()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            globalThis.escapeHtml = text => String(text ?? '');
            const toasts = [];
            globalThis.showToast = (message, isError) => toasts.push({ message, isError: Boolean(isError) });
            blockedWatchlistEntries = normalizeBlocklistEntries([
                { id: 7, field: 'track', value: 'Blocked Song', enabled: true },
                { id: 8, field: 'artist', value: 'Blocked Artist', enabled: true }
            ]);
            const container = { dataset: {}, innerHTML: '', querySelectorAll: () => [] };
            globalThis.document = { getElementById: id => id === 'blockedWatchlistContainer' ? container : null };

            let request = null;
            globalThis.fetchJson = async (url, options) => {
                request = { url, method: options?.method };
                return { removed: true };
            };
            const button = { disabled: false, dataset: { blockedUnblock: '7' } };
            await unblockBlockedWatchlistEntry(button);
            assert.deepEqual(request, { url: '/api/library/blocklist/7', method: 'DELETE' });
            assert.deepEqual(blockedWatchlistEntries.map(entry => entry.id), [8]);
            assert.ok(container.innerHTML.includes('Blocked Artist'), container.innerHTML);
            assert.ok(!container.innerHTML.includes('Blocked Song'), container.innerHTML);
            assert.equal(toasts.length, 1);
            assert.equal(toasts[0].isError, false);

            globalThis.fetchJson = async () => ({ removed: false });
            const failingButton = { disabled: false, dataset: { blockedUnblock: '8' } };
            await unblockBlockedWatchlistEntry(failingButton);
            assert.deepEqual(blockedWatchlistEntries.map(entry => entry.id), [8]);
            assert.equal(failingButton.disabled, false, 'a failed delete re-enables the button');
            assert.equal(toasts[1].isError, true);
            """);
    }

    // M19: the priority number shared the top row with the per-target counters, so three
    // connected servers could not fit. It moves to the bottom-right of the Watchlist artwork;
    // Meloday's "M" badge shares the base class and must stay at the top-left.
    [Fact]
    public async Task M19_PriorityBadgeMovesToBottomRightWithoutMovingTheMelodayBadge()
    {
        var css = ReadSource("DeezSpoTag.Web", "wwwroot", "css", "library.css");
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync();
        await page.SetContentAsync("""
            <div class="watchlist-playlist-card-v2">
              <button class="watchlist-card-art" style="width:220px;height:120px;">
                <div class="playlist-watchlist-priority-badge" id="priority">1</div>
                <div class="playlist-watchlist-target-badges" id="targets">
                  <span class="playlist-watchlist-target-badge">139/139</span>
                  <span class="playlist-watchlist-target-badge">139/139</span>
                  <span class="playlist-watchlist-target-badge">139/139</span>
                  <span class="playlist-watchlist-target-badge">139/139</span>
                </div>
              </button>
            </div>
            <div class="watchlist-playlist-card-v2 meloday-playlist-card">
              <button class="watchlist-card-art" style="width:220px;height:120px;">
                <div class="playlist-watchlist-priority-badge meloday-playlist-badge" id="meloday">M</div>
              </button>
            </div>
            """);
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = css });
        var result = await page.EvaluateAsync<float[]>("""
            () => {
                const art = document.querySelector('.watchlist-playlist-card-v2 .watchlist-card-art').getBoundingClientRect();
                const priority = document.getElementById('priority').getBoundingClientRect();
                const melodayArt = document.getElementById('meloday').closest('.watchlist-card-art').getBoundingClientRect();
                const meloday = document.getElementById('meloday').getBoundingClientRect();
                return [
                    art.right - priority.right,
                    art.bottom - priority.bottom,
                    meloday.left - melodayArt.left,
                    meloday.top - melodayArt.top,
                    document.getElementById('targets').getBoundingClientRect().width
                ];
            }
            """);
        Assert.Equal(6f, result[0], 1);
        Assert.Equal(6f, result[1], 1);
        Assert.Equal(6f, result[2], 1);
        Assert.Equal(6f, result[3], 1);
        Assert.True(result[4] >= 200f, $"target counters must get the row width back, got row width {result[4]}px");
    }

    // M20: three server counters cannot fit the top row, so the row slides instead of being
    // hidden or clipped. The slide distance is the real overflow; fitting rows stay static.
    [Fact]
    public async Task M20_TargetCounterRowSlidesOnlyWhenItOverflows()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            globalThis.escapeHtml = text => String(text ?? '');

            playlistWatchlistConnectedTargets = new Set(['plex', 'jellyfin', 'navidrome']);
            const html = renderPlaylistWatchlistTargetBadges({
                targetSyncCounts: [
                    { targetService: 'plex', syncedTrackCount: 500 },
                    { targetService: 'jellyfin', syncedTrackCount: 500 },
                    { targetService: 'navidrome', syncedTrackCount: 500 }
                ]
            }, 500);
            assert.ok(html.includes('playlist-watchlist-target-track'), html);
            assert.equal((html.match(/playlist-watchlist-target-badge"/g) || []).length, 3, html);

            const makeRow = (clientWidth, scrollWidth) => {
                const classes = new Set();
                const style = new Map();
                return {
                    clientWidth,
                    classList: {
                        add: name => classes.add(name),
                        remove: name => classes.delete(name),
                        contains: name => classes.has(name)
                    },
                    style: {
                        setProperty: (name, value) => style.set(name, value),
                        getPropertyValue: name => style.get(name) || '',
                        removeProperty: name => style.delete(name)
                    },
                    querySelector: selector => selector === '.playlist-watchlist-target-track'
                        ? { scrollWidth }
                        : null
                };
            };
            const overflowing = makeRow(184, 222);
            const fitting = makeRow(240, 222);
            const container = {
                querySelectorAll: selector => selector === '.playlist-watchlist-target-badges'
                    ? [overflowing, fitting]
                    : []
            };
            applyPlaylistWatchlistTargetBadgeOverflow(container);
            assert.equal(overflowing.classList.contains('is-overflowing'), true);
            assert.equal(overflowing.style.getPropertyValue('--target-slide-distance'), '-38px');
            assert.equal(fitting.classList.contains('is-overflowing'), false);
            assert.equal(fitting.style.getPropertyValue('--target-slide-distance'), '');
            """);
    }

    // M21: sliding is a CSS animation gated on the overflow class, pauses on hover and
    // respects reduced motion.
    [Fact]
    public async Task M21_OverflowingCounterTrackAnimatesPausesOnHoverAndRespectsReducedMotion()
    {
        var css = ReadSource("DeezSpoTag.Web", "wwwroot", "css", "library.css");
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = "/usr/bin/google-chrome",
            Headless = true,
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
        });
        await using var page = await browser.NewPageAsync();
        await page.SetContentAsync("""
            <div class="playlist-watchlist-target-badges" id="row" style="position:relative;width:184px;">
              <div class="playlist-watchlist-target-track" id="track">
                <span class="playlist-watchlist-target-badge">500/500</span>
                <span class="playlist-watchlist-target-badge">500/500</span>
                <span class="playlist-watchlist-target-badge">500/500</span>
              </div>
            </div>
            """);
        await page.AddStyleTagAsync(new PageAddStyleTagOptions { Content = css });
        Assert.Equal("none", await page.EvaluateAsync<string>("getComputedStyle(document.getElementById('track')).animationName"));
        // Newer Chrome serializes flex-end as the logical flow-end; both name the same alignment here.
        var justifyEnd = await page.EvaluateAsync<string>("getComputedStyle(document.getElementById('row')).justifyContent");
        Assert.Equal("flex-end", justifyEnd == "flow-end" ? "flex-end" : justifyEnd);
        await page.EvaluateAsync("""
            () => {
                const row = document.getElementById('row');
                row.classList.add('is-overflowing');
                row.style.setProperty('--target-slide-distance', '-38px');
            }
            """);
        Assert.Equal("playlistTargetSlide", await page.EvaluateAsync<string>("getComputedStyle(document.getElementById('track')).animationName"));
        var justifyStart = await page.EvaluateAsync<string>("getComputedStyle(document.getElementById('row')).justifyContent");
        Assert.Equal("flex-start", justifyStart == "flow-start" ? "flex-start" : justifyStart);
        await page.HoverAsync("#row");
        Assert.Equal("paused", await page.EvaluateAsync<string>("getComputedStyle(document.getElementById('track')).animationPlayState"));
        await page.EmulateMediaAsync(new PageEmulateMediaOptions { ReducedMotion = ReducedMotion.Reduce });
        Assert.Equal("none", await page.EvaluateAsync<string>("getComputedStyle(document.getElementById('track')).animationName"));
    }

    // L1: dynamic runtime values are escaped at construction, exactly once.
    [Fact]
    public async Task L1_RuntimeSummaryEscapesDynamicValues()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const parts = buildWatchlistRuntimeHealthSummary({
                runtime: {
                    workerState: 'failed',
                    workerFailureStage: '<stage>',
                    workerLastError: '<img src=x onerror=alert(1)>'
                },
                platforms: [{ label: '<b>Bad</b>', summary: '<script>alert(1)</script>' }],
                targetSyncJobs: { lastError: '<svg onload=alert(1)>' },
                presentation: { blocked: 1 }
            });
            const joined = parts.join(' • ');
            assert.ok(!joined.includes('<img') && !joined.includes('<script') && !joined.includes('<svg'), joined);
            assert.ok(joined.includes('&lt;img'), joined);
            assert.ok(joined.includes('&lt;b&gt;Bad&lt;/b&gt;'), joined);
            """);
    }

    // L2: the checkbox row is built with DOM APIs, so a label can never become markup.
    [Fact]
    public async Task L2_ArtistWatchOptionUsesDomApis()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            document.createElement = tag => ({
                tagName: String(tag).toUpperCase(),
                children: [],
                appendChild(child) { this.children.push(child); }
            });
            const row = createArtistWatchOption('artist-watch-<x>', '<b>Bold</b>', true);
            const input = row.children.find(child => child.tagName === 'INPUT');
            const text = row.children.find(child => child.tagName === 'SPAN');
            assert.equal(input.type, 'checkbox');
            assert.equal(input.id, 'artist-watch-<x>');
            assert.equal(input.checked, true);
            assert.equal(text.textContent, '<b>Bold</b>');
            assert.equal(row.innerHTML, undefined, 'no HTML string is built');
            """);
    }

    // L5: the runtime poll belongs to the Watchlist tab and stops when its panes are left.
    [Fact]
    public async Task L5_LeavingWatchlistStopsRuntimeRefresh()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            let active = true;
            let started = 0;
            let cleared = null;
            globalThis.setInterval = () => { started++; return 9; };
            globalThis.clearInterval = id => { cleared = id; };
            const pane = { classList: { contains: () => active } };
            const parent = { classList: { contains: () => true } };
            document.getElementById = id => id === 'watchlist-playlists-content' ? pane
                : id === 'watchlist-content' ? parent : null;
            document.hidden = false;
            syncPlaylistWatchlistRuntimeRefreshState();
            assert.equal(started, 1);
            active = false;
            syncPlaylistWatchlistRuntimeRefreshState();
            assert.equal(cleared, 9, 'leaving the tab must clear the 10s interval');
            """);
    }

    // L6: an empty playlist watchlist must reset the filter UI and the stale flag.
    [Fact]
    public async Task L6_EmptyPlaylistWatchlistResetsFilterUiAndStale()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const container = { dataset: { stale: 'true' }, innerHTML: '', querySelectorAll: () => [] };
            const pills = { innerHTML: 'old pills', querySelector: () => null };
            const count = { textContent: 'old count' };
            const search = { value: '' };
            document.getElementById = id => id === 'playlistWatchlistContainer' ? container
                : id === 'playlistWatchlistSourcePills' ? pills
                : id === 'playlistWatchlistFilterCount' ? count
                : id === 'playlistWatchlistSearchInput' ? search : null;
            document.querySelector = () => null;
            globalThis.libraryState = { folders: [{ id: 1 }] };
            globalThis.setInterval = () => 1;
            globalThis.clearInterval = () => {};
            globalThis.fetchJson = async url => {
                if (url === '/api/library/playlists/watch-runtime') return { playlists: [], queueStatusAvailable: true, runtime: {}, claims: {}, targetSyncJobs: {}, scheduler: {} };
                if (url === '/api/library/playlists/manual-unavailable/summary') return { count: 0 };
                throw new Error('Unexpected request ' + url);
            };
            await loadPlaylistWatchlist();
            assert.equal(container.dataset.stale, 'false');
            assert.ok(pills.innerHTML.includes('All sources'), pills.innerHTML);
            assert.equal(count.textContent, '');
            """);
    }

    // L9: both Unmonitor actions must ask before deleting.
    [Fact]
    public async Task L9_RemovalsAskForConfirmation()
    {
        var script = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js");
        var artistStart = script.IndexOf("container.querySelectorAll('[data-watchlist-remove]')", StringComparison.Ordinal);
        var artistEnd = script.IndexOf("\n        container.querySelectorAll('[data-watchlist-open]')", artistStart, StringComparison.Ordinal);
        Assert.True(artistStart >= 0 && artistEnd > artistStart);
        var artistHandler = script[artistStart..artistEnd];

        var artistHarness = """
            const assert = require('node:assert/strict');
            (async () => {
                let deleted = null;
                let confirmed = false;
                const card = { style: {}, remove() { this.removed = true; } };
                const button = {
                    dataset: { watchlistRemove: '5' },
                    disabled: false,
                    closest: () => card,
                    addEventListener(type, handler) { this.handler = handler; }
                };
                const container = {
                    querySelectorAll: selector => selector === '[data-watchlist-remove]' ? [button] : [],
                    querySelector: () => null
                };
                const fetchJson = async url => { deleted = url; };
                const confirmWithAppUi = async () => confirmed;
                const showToast = () => {};
                const emitActivitiesLiveUpdate = () => {};
                __HANDLER__
                await button.handler();
                assert.equal(deleted, null, 'a cancelled confirmation must not delete');
                confirmed = true;
                await button.handler();
                assert.ok(deleted.includes('/api/library/watchlist/5'), deleted);
                assert.equal(card.removed, true);
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """.Replace("__HANDLER__", artistHandler);
        await RunNodeAsync(artistHarness);

        var playlistStart = script.IndexOf("container.querySelectorAll('[data-playlist-action=\"remove\"]')", StringComparison.Ordinal);
        var playlistEnd = script.IndexOf("\n        container.querySelectorAll('[data-playlist-action=\"sync\"]')", playlistStart, StringComparison.Ordinal);
        Assert.True(playlistStart >= 0 && playlistEnd > playlistStart);
        var playlistHandler = script[playlistStart..playlistEnd];

        var playlistHarness = """
            const assert = require('node:assert/strict');
            (async () => {
                let deleted = null;
                let confirmed = false;
                const card = { style: {}, remove() { this.removed = true; } };
                const button = {
                    dataset: { playlistSource: 'spotify', playlistId: 'p1', playlistName: 'My List' },
                    disabled: false,
                    closest: () => card,
                    addEventListener(type, handler) { this.handler = handler; }
                };
                const container = {
                    dataset: {},
                    querySelectorAll: selector => selector === '[data-playlist-action="remove"]' ? [button] : []
                };
                const mergeButton = { disabled: false };
                const fetchJson = async url => { deleted = url; };
                const confirmWithAppUi = async () => confirmed;
                const showToast = () => {};
                const refreshPlaylistWatchlistAfterRemoval = () => [{ source: 'spotify' }];
                const refreshAfterSuccessfulAction = async () => {};
                const loadPlaylistBlockedRules = async () => {};
                let monitoredPlaylistPreferenceKeys = new Set(['spotify:p1']);
                const pruneStoredPlaylistPreferences = () => {};
                __HANDLER__
                await button.handler();
                assert.equal(deleted, null, 'a cancelled confirmation must not delete');
                confirmed = true;
                await button.handler();
                assert.ok(deleted.includes('/api/library/playlists/spotify/p1'), deleted);
                assert.equal(card.removed, true);
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """.Replace("__HANDLER__", playlistHandler);
        await RunNodeAsync(playlistHarness);
    }

    // L11: provider ids are escaped before they are interpolated into a selector.
    [Fact]
    public async Task L11_ProviderIdsAreEscapedInSelectors()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            globalThis.CSS = { escape: value => 'escaped(' + value + ')' };
            assert.equal(escapeSelectorValue('a"b'), 'escaped(a"b)');
            delete globalThis.CSS;
            assert.equal(escapeSelectorValue('a"b]'), 'a\\"b\\]');
            """);

        var script = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js");
        Assert.Contains("[data-artist-menu=\"${escapeSelectorValue(artistId)}\"]", script, StringComparison.Ordinal);
        Assert.Contains("[data-playlist-menu=\"${escapeSelectorValue(source)}\"][data-playlist-id=\"${escapeSelectorValue(sourceId)}\"]", script, StringComparison.Ordinal);
    }

    // L4: one global escapeHtml declaration, and the preference function with no callers is gone.
    [Fact]
    public void L4_GlobalEscapeHtmlAndDeadPreferenceFunctionAreConsolidated()
    {
        var script = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js");
        var library = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library.js");
        Assert.Contains("function escapeHtml(text)", library, StringComparison.Ordinal);
        Assert.DoesNotContain("function escapeHtml(text)", script, StringComparison.Ordinal);
        Assert.Contains("if (typeof globalThis.escapeHtml !== 'function')", script, StringComparison.Ordinal);
        Assert.DoesNotContain("persistPlaylistPreference", script, StringComparison.Ordinal);
    }

    // L3: the history API caps a page at 200 rows, so the detected count must page and must count
    // only real detections (queued), not failures or skips.
    [Fact]
    public async Task L3_DetectionCountPagesHistoryAndCountsOnlyQueuedEntries()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const page = (size, status = 'queued') => Array.from({ length: size }, () => ({ watchType: 'artist', itemKey: 'artist:1', status }));
            const offsets = [];
            globalThis.fetchJson = async url => {
                const offset = Number(new URL('http://local' + url).searchParams.get('offset'));
                offsets.push(offset);
                return offset === 0
                    ? { entries: page(200), total: 250 }
                    : { entries: page(50), total: 250 };
            };
            const history = await loadWatchlistDetectionHistory();
            assert.deepEqual(offsets, [0, 200]);
            assert.equal(history.entries.length, 250);
            assert.equal(history.truncated, false);

            const counts = countDetectedByItemKey([
                { watchType: 'artist', itemKey: 'artist:1', status: 'queued' },
                { watchType: 'artist', itemKey: 'artist:1', status: 'failed' },
                { watchType: 'artist', itemKey: 'artist:2', status: 'Queued' },
                { watchType: 'playlist', itemKey: 'artist:1', status: 'queued' }
            ]);
            assert.deepEqual(counts, { 'artist:1': 1, 'artist:2': 1 });
            """);
    }

    // L8: the fallback id is the internal library artist id, so it must not be sent as a Deezer id.
    [Fact]
    public async Task L8_FallbackArtistOpenUsesLibraryRoute()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            globalThis.formatRelativeTime = () => '';
            globalThis.location = { href: '' };
            const openButton = {
                dataset: { watchlistOpen: '123', watchlistDeezer: '', watchlistSpotify: '' },
                addEventListener(type, handler) { this.handler = handler; }
            };
            const container = {
                dataset: {},
                innerHTML: '',
                querySelector: () => null,
                querySelectorAll: selector => selector === '[data-watchlist-open]' ? [openButton] : []
            };
            document.getElementById = id => id === 'watchlistContainer' ? container : null;
            globalThis.libraryState = { folders: [{ id: 1 }] };
            globalThis.fetchJson = async url => {
                if (url === '/api/library/watchlist') return [{ artistId: 123, artistName: 'Artist' }];
                if (url.startsWith('/api/history/watchlist')) return { entries: [], total: 0 };
                throw new Error('Unexpected request ' + url);
            };
            await loadWatchlist();
            openButton.handler();
            assert.equal(globalThis.location.href, '/Library/Artist/123');
            """);
    }

    // The aggregate preference save is all-or-nothing on the server, so one cached entry for
    // a removed playlist must not be posted (and must be pruned locally).
    [Fact]
    public async Task L4_AggregatePreferenceSaveSkipsStaleEntries()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const storage = new Map();
            globalThis.localStorage = {
                getItem: key => storage.has(key) ? storage.get(key) : null,
                setItem: (key, value) => storage.set(key, String(value)),
                removeItem: key => storage.delete(key)
            };
            const messages = [];
            globalThis.showToast = (message, isError) => messages.push({ message, isError });

            storage.set('playlistWatchlist', JSON.stringify({
                'spotify:keep': { folderId: '7', preferredEngine: 'qobuz' },
                'spotify:gone': { folderId: '9' }
            }));
            setMonitoredPlaylistPreferenceKeys([{ source: 'spotify', sourceId: 'keep' }]);
            const prunedCache = JSON.parse(storage.get('playlistWatchlist'));
            assert.deepEqual(Object.keys(prunedCache), ['spotify:keep']);
            assert.equal(prunedCache['spotify:keep'].folderId, '7', 'an edited monitored entry must survive');

            // Re-seed the stale entry: the save path itself must filter it even without a load.
            storage.set('playlistWatchlist', JSON.stringify({
                'spotify:keep': { folderId: '7', preferredEngine: 'qobuz' },
                'spotify:gone': { folderId: '9' }
            }));
            let posted = null;
            globalThis.fetchJson = async (url, options) => {
                posted = { url, body: JSON.parse(options.body) };
                return {};
            };
            await savePlaylistPreferencesToServer(JSON.parse(storage.get('playlistWatchlist')));
            assert.equal(posted.url, '/api/library/playlists/preferences');
            assert.deepEqual(posted.body.map(item => `${item.source}:${item.sourceId}`), ['spotify:keep']);
            assert.equal(posted.body[0].folderId, 7);
            assert.equal(posted.body[0].preferredEngine, 'qobuz');
            const afterSave = JSON.parse(storage.get('playlistWatchlist'));
            assert.equal('spotify:gone' in afterSave, false, 'the stale entry must be pruned after save');
            assert.equal(afterSave['spotify:keep'].preferredEngine, 'qobuz');

            // With no loaded list yet, the save resolves it before posting.
            monitoredPlaylistPreferenceKeys = null;
            let listCalls = 0;
            globalThis.fetchJson = async (url, options) => {
                if (url === '/api/library/playlists') {
                    listCalls++;
                    return [{ source: 'spotify', sourceId: 'keep' }];
                }
                if (url === '/api/library/playlists/preferences') {
                    posted = { url, body: JSON.parse(options.body) };
                    return {};
                }
                throw new Error('Unexpected request ' + url);
            };
            await savePlaylistPreferencesToServer({ 'spotify:keep': { folderId: '3' }, 'spotify:gone': {} });
            assert.equal(listCalls, 1);
            assert.deepEqual(posted.body.map(item => `${item.source}:${item.sourceId}`), ['spotify:keep']);
            """);
    }

    // Loading the monitored list is the other allowed pruning point.
    [Fact]
    public async Task L4_MonitoredListLoadPrunesStaleCachedPreferences()
    {
        await RunWatchlistHarnessAsync("""
            const assert = require('node:assert/strict');
            const storage = new Map();
            globalThis.localStorage = {
                getItem: key => storage.has(key) ? storage.get(key) : null,
                setItem: (key, value) => storage.set(key, String(value)),
                removeItem: key => storage.delete(key)
            };
            storage.set('playlistWatchlist', JSON.stringify({
                'spotify:keep': { folderId: '7' },
                'spotify:gone': { folderId: '9' }
            }));
            const container = { dataset: {}, innerHTML: '', querySelectorAll: () => [], querySelector: () => null };
            const activePane = { classList: { contains: () => true } };
            document.getElementById = id => id === 'playlistWatchlistContainer' ? container
                : id === 'watchlist-content' || id === 'watchlist-playlists-content' ? activePane : null;
            globalThis.libraryState = { folders: [{ id: 1 }] };
            globalThis.setInterval = () => 1;
            globalThis.clearInterval = () => {};
            globalThis.fetchJson = async url => {
                if (url === '/api/library/playlists/watch-runtime') {
                    return {
                        playlists: [{ source: 'spotify', sourceId: 'keep', name: 'Keep', trackCount: 2, destinationFolderId: 1 }],
                        queueStatusAvailable: true, runtime: {}, claims: {}, targetSyncJobs: {}, scheduler: {}
                    };
                }
                if (url === '/api/library/playlists/preferences') return [];
                if (url === '/api/library/playlists/manual-unavailable/summary') return { count: 0 };
                throw new Error('Unexpected request ' + url);
            };
            await loadPlaylistWatchlist();
            const cached = JSON.parse(storage.get('playlistWatchlist'));
            assert.deepEqual(Object.keys(cached), ['spotify:keep']);
            assert.equal(cached['spotify:keep'].folderId, '7');
            """);
    }

    private static string Slice(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        var end = start < 0 ? -1 : source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, $"Could not slice {startMarker} .. {endMarker}");
        return source[start..end];
    }

    private static string ReadSource(params string[] parts)
        => File.ReadAllText(Path.Join(new[] { FindRepoRoot() }.Concat(parts).ToArray()));

    private static Task RunWatchlistHarnessAsync(string assertions)
    {
        var source = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "library-watchlists.js");
        const string bootstrap =
            "globalThis.document = { addEventListener:()=>{} };\n" +
            "globalThis.__pagehideHandlers = [];\n" +
            "globalThis.addEventListener = (type, handler) => { if (type === 'pagehide') globalThis.__pagehideHandlers.push(handler); };\n";
        // Wrapped so require() stays unambiguous next to assertions that use await.
        return RunNodeAsync(bootstrap + source + "\n(async () => {\n" + assertions
            + "\n})().catch(error => { console.error(error); process.exitCode = 1; });\n");
    }

    private static async Task RunNodeAsync(string script)
    {
        var info = new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        using var process = Process.Start(info)!;
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Join(directory.FullName, "DeezSpoTag.Web"))
                && Directory.Exists(Path.Join(directory.FullName, "DeezSpoTag.Tests")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}
